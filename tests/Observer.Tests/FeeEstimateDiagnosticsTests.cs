using System.Net;
using System.Text;
using System.Text.Json;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class FeeEstimateDiagnosticsTests
{
    private static readonly DirectPayment Payment = DirectPayment.Review(TronAddress.FromHex("41" + new string('1', 40)),
        TronAddress.FromHex("41" + new string('2', 40)), "0.1", "30");
    private const string Simulation = """{"result":{"result":true},"energy_used":1234}""";
    private const string Prices = """{"chainParameter":[{"key":"getEnergyFee","value":100},{"key":"getTransactionFee","value":1000}]}""";
    private const string Resources = """{"EnergyLimit":0,"freeNetLimit":600}""";

    [Theory]
    [InlineData("""{"result":{"result":false}}""", "节点未提供具体原因")]
    [InlineData("""{"result":{"result":false,"code":"CONTRACT_VALIDATE_ERROR"}}""", "节点未附原因文本")]
    [InlineData("""{"result":{"result":true,"code":-32602},"energy_used":1234}""", "节点错误码 -32602")]
    [InlineData("""{"result":{"result":false},"transaction":{"ret":[{"contractRet":"OUT_OF_ENERGY"}]}}""", "OUT_OF_ENERGY")]
    [InlineData("""{"result":{"result":true}}""", "节点未返回能量值")]
    [InlineData("""{"result":{"result":true},"energy_used":0}""", "节点未返回有效的能量数值")]
    [InlineData("""{"result":{"result":true},"energy_used":"1234"}""", "节点未返回有效的能量数值")]
    [InlineData("""{"result":{"result":true},"energy_used":1234,"transaction":{"ret":[{"contractRet":"REVERT"}]}}""", "REVERT")]
    [InlineData("""{"result":{"result":true},"energy_used":1234,"constant_result":["0000000000000000000000000000000000000000000000000000000000000000"]}""", "合约模拟返回 false")]
    public void UnusableSimulationHasAnExplicitReasonAndNoFee(string json, string expected)
    {
        var fees = Calculate(json);
        Assert.Null(fees.EnergyUsed);
        Assert.Null(fees.TotalTrx);
        Assert.Contains(expected, fees.Notice);
        Assert.Contains(expected, fees.ReadIssue);
    }

    [Fact]
    public void ConstantResultFalseWithTransferLogIsTreatedAsSuccess()
    {
        // Tether TRON 版 USDT 等合约：模拟成功转账时 constant_result 仍可能为 false，但日志有完整 Transfer 事件。
        var sim = JsonSerializer.Serialize(new
        {
            result = new { result = true },
            constant_result = new[] { new string('0', 64) },
            energy_used = 130_285L,
            logs = new[]
            {
                new
                {
                    address = TronAddress.ToHex(MainWalletAsset.TronUsdt)[2..],
                    topics = new[]
                    {
                        "ddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef",
                        TronAddress.ToHex(Payment.Owner)[2..].PadLeft(64, '0'),
                        TronAddress.ToHex(Payment.Recipient)[2..].PadLeft(64, '0')
                    },
                    data = Payment.AmountSun.ToString("x64")
                }
            }
        });
        var fees = Calculate(sim);
        Assert.Equal(130_285L, fees.EnergyUsed);
        Assert.DoesNotContain("返回 false", fees.Notice);
    }

    [Fact]
    public void ConstantResultFalseWithoutMatchingTransferLogStillBlocksEstimation()
    {
        // 日志缺失或对不上（金额/地址不符）：constant_result 的 false 依旧采信。
        var sim = JsonSerializer.Serialize(new
        {
            result = new { result = true },
            constant_result = new[] { new string('0', 64) },
            energy_used = 130_285L,
            logs = new[]
            {
                new
                {
                    address = TronAddress.ToHex(MainWalletAsset.TronUsdt)[2..],
                    topics = new[]
                    {
                        "ddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef",
                        TronAddress.ToHex(Payment.Owner)[2..].PadLeft(64, '0'),
                        TronAddress.ToHex(Payment.Recipient)[2..].PadLeft(64, '0')
                    },
                    data = (Payment.AmountSun - 1).ToString("x64")
                }
            }
        });
        var fees = Calculate(sim);
        Assert.Null(fees.EnergyUsed);
        Assert.Equal(FeeSimulationStatus.Failed, fees.SimulationStatus);
        Assert.Contains("合约模拟返回 false（constant_result），该返回值未说明失败原因", fees.Notice);
    }

    [Fact]
    public void ReserveHoldKeepsTheNodeReasonAndBalancesInTheActivitySummary()
    {
        var reason = Convert.ToHexString(Encoding.UTF8.GetBytes("REVERT opcode executed token=fixture-secret"));
        var fees = Calculate(JsonSerializer.Serialize(new { result = new { result = false, code = "CONTRACT_EXE_ERROR", message = reason } }));
        var hold = DisbursementPaymentService.DescribeFirstReserve(fees, 30m, 0m, 13.571504m);
        var preview = Preview(fees) with { Error = hold, FirstReserveIssue = hold };
        Assert.True(preview.HasError);
        Assert.Contains("实际网络费未知", preview.Error);
        Assert.Contains("第一笔预留 30 TRX", preview.ActivitySummary);
        Assert.Contains("可用 13.571504 TRX", preview.ActivitySummary);
        Assert.Contains("第一笔 · 合约模拟（wallet/triggerconstantcontract）", preview.ActivitySummary);
        Assert.Contains("CONTRACT_EXE_ERROR", preview.First.Notice);
        Assert.Contains("CONTRACT_EXE_ERROR", preview.ActivitySummary);
        Assert.Contains("节点报告合约回退", preview.ActivitySummary);
        Assert.DoesNotContain("fixture-secret", preview.First.Notice);
        Assert.DoesNotContain(reason, preview.ActivitySummary);
        Assert.DoesNotContain("主钱包 TRX 不足", preview.ActivitySummary);
    }

    [Fact]
    public void KnownFeesAndReservesArePresentedSeparately()
    {
        var fees = Calculate(Simulation);
        Assert.Empty(Preview(fees).ActivitySummary);
        var hold = DisbursementPaymentService.DescribeFirstReserve(fees, 0.1851m, 0.25m, 0.3m);
        Assert.Contains("网络费为 0.1234 TRX", hold);
        Assert.Contains("预留 0.1851 TRX", hold);
        Assert.Contains("费用补充 0.25 TRX", hold);
        Assert.DoesNotContain("未知", hold);
    }

    [Theory]
    [InlineData(true, 400, """{"error":{"code":-32602,"message":"invalid address private=fixture-secret"}}""", "HTTP 400", "节点错误码 -32602")]
    [InlineData(false, 400, """{"error":{"code":-32602,"message":"invalid address private=fixture-secret"}}""", "HTTP 400", "节点错误码 -32602")]
    [InlineData(true, 200, """{"Error":"this node does not support constant fixture-secret"}""", "节点返回了错误响应", "只读合约模拟不可用")]
    [InlineData(false, 200, """{"error":{"code":"CONTRACT_VALIDATE_ERROR","message":"no contract fixture-secret"}}""", "CONTRACT_VALIDATE_ERROR", "找不到有效合约")]
    [InlineData(true, 200, """{"statusCode":429,"success":false,"error":"too many requests fixture-secret"}""", "HTTP 200", "429")]
    [InlineData(true, 429, """{"error":"daily quota exceeded fixture-secret"}""", "HTTP 429", "额度已耗尽")]
    [InlineData(true, 200, "{", "合约模拟", "有效的 JSON")]
    public async Task FeeReadsPreserveStatusAndSafeDetailsThroughBothTransports(bool shared, int httpStatus,
        string reply, string firstDetail, string secondDetail)
    {
        var handler = new FeeHandler("triggerconstantcontract", (HttpStatusCode)httpStatus, reply);
        using var service = CreateService(handler, shared);
        var fees = await service.EstimateFeesAsync(Payment, default);
        Assert.Null(fees.EnergyUsed);
        var preview = Preview(fees);
        Assert.Contains(firstDetail, preview.First.Notice);
        Assert.Contains(secondDetail, preview.ActivitySummary);
        Assert.DoesNotContain("fixture-secret", preview.ActivitySummary);
        Assert.Equal(1, handler.TargetCalls);
    }

    [Fact]
    public async Task ResourceFailureDoesNotGetReportedAsAFailedEnergySimulation()
    {
        var handler = new FeeHandler("getaccountresource", HttpStatusCode.Forbidden, "{}");
        using var service = CreateService(handler, false);
        var fees = await service.EstimateFeesAsync(Payment, default);
        Assert.Equal(1234L, fees.EnergyUsed);
        Assert.Null(fees.TotalTrx);
        Assert.Contains("钱包资源查询", Preview(fees).ActivitySummary);
        Assert.Contains("已估算能量", Preview(fees).First.Summary);
        Assert.Contains("HTTP 403", fees.Notice);
        Assert.DoesNotContain("合约模拟", fees.ReadIssue);
        Assert.Equal(1, handler.TargetCalls);
    }

    [Fact]
    public async Task CachedQuotaDoesNotImplyAnotherNodeReplyOrInventAnHttpStatus()
    {
        var handler = new FeeHandler("triggerconstantcontract", HttpStatusCode.OK, """{"error":"daily quota exceeded"}""");
        using var service = CreateService(handler, true);
        var first = await service.EstimateFeesAsync(Payment, default);
        var second = await service.EstimateFeesAsync(Payment, default);
        Assert.Contains("HTTP 200", first.ReadIssue);
        Assert.Contains("本次请求未发送", second.ReadIssue);
        Assert.Contains("HTTP 200", second.ReadIssue);
        Assert.DoesNotContain("429", first.ReadIssue);
        Assert.DoesNotContain("429", second.ReadIssue);
        Assert.Equal(1, handler.TargetCalls);
    }

    [Fact]
    public async Task CallerCancellationDoesNotBecomeAFeeWarning()
    {
        var handler = new FeeHandler("triggerconstantcontract", HttpStatusCode.OK, Simulation);
        using var service = CreateService(handler, true);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.EstimateFeesAsync(Payment, canceled.Token));
        Assert.Equal(0, handler.TargetCalls);
    }

    private static DirectPaymentFees Calculate(string simulation)
    {
        using var sim = JsonDocument.Parse(simulation);
        using var chain = JsonDocument.Parse(Prices);
        using var wallet = JsonDocument.Parse(Resources);
        return DirectPaymentService.CalculateFees(Payment, sim.RootElement, chain.RootElement, wallet.RootElement);
    }

    private static DisbursementPreflight Preview(DirectPaymentFees fees) => new("main", "other", "recipient", 0.1m, 19m, 13.571504m, 0m,
        DisbursementHopPreview.FromFees(fees), DisbursementHopPreview.FromFees(null), 0m, "",
        DisbursementHopEnergyPlan.From(null), DisbursementHopEnergyPlan.From(null));

    private static DirectPaymentService CreateService(HttpMessageHandler handler, bool shared)
    {
        var http = new HttpClient(handler);
        return new(null!, null!, () => new(Chain.Tron, "https://node.invalid", "fixture-secret", RequestsPerSecond: 100),
            null!, shared ? new ReadOnlyRequestDispatcher(http) : null, http);
    }

    private sealed class FeeHandler(string target, HttpStatusCode status, string reply) : HttpMessageHandler
    {
        private int _targetCalls;
        public int TargetCalls => _targetCalls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var endpoint = request.RequestUri!.Segments[^1];
            var body = endpoint switch
            {
                "triggerconstantcontract" => Simulation,
                "getchainparameters" => Prices,
                "getaccountresource" => Resources,
                _ => throw new InvalidOperationException("Unexpected request")
            };
            if (endpoint == target) Interlocked.Increment(ref _targetCalls);
            return Task.FromResult(new HttpResponseMessage(endpoint == target ? status : HttpStatusCode.OK)
                { Content = new StringContent(endpoint == target ? reply : body, Encoding.UTF8, "application/json") });
        }
    }
}
