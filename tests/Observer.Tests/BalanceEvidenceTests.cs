using System.Net;
using System.Text;
using System.Text.Json;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class BalanceEvidenceTests
{
    private static readonly string Owner = TronAddress.FromHex("41" + new string('1', 40));
    private static readonly string Contract = TronAddress.FromHex("41" + new string('2', 40));
    private static readonly NodeConnection Node = new(Chain.Tron, "https://fixture.invalid", "fixture", RequestsPerSecond: 100);

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"constant_result\":[]}")]
    [InlineData("{\"constant_result\":[null]}")]
    [InlineData("{\"constant_result\":[\"\"]}")]
    [InlineData("{\"constant_result\":[\"0000\"]}")]
    [InlineData("{\"constant_result\":[\"invalid\"]}")]
    [InlineData("{\"result\":{\"result\":false},\"constant_result\":[\"0000000000000000000000000000000000000000000000000000000000000000\"]}")]
    [InlineData("{\"result\":{\"result\":true,\"code\":\"CONTRACT_EXE_ERROR\"},\"constant_result\":[\"0000000000000000000000000000000000000000000000000000000000000000\"]}")]
    public async Task InconclusiveBalanceNeverBecomesZeroInEitherConsumer(string body)
    {
        var stub = new BalanceNode(body);
        using var http = new HttpClient(stub);
        await Assert.ThrowsAsync<InvalidDataException>(() => new ReadOnlyWalletBalances(new(http)).ReadAsync(Node, Contract, Owner, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => new TronTransferClient(http).GetTrc20BalanceAsync(Node, Contract, Owner, default));
        Assert.Equal(2, stub.Calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(121920000)]
    public async Task VerifiedTokenAmountAndNativeAmountAreDistinct(long tokens)
    {
        var body = JsonSerializer.Serialize(new { result = new { result = true, code = "SUCCESS" }, constant_result = new[] { tokens.ToString("x64") } });
        var stub = new BalanceNode(body);
        using var http = new HttpClient(stub);
        Assert.Equal((tokens, 68217383L), await new ReadOnlyWalletBalances(new(http)).ReadAsync(Node, Contract, Owner, default));
        Assert.Equal(tokens, await new TronTransferClient(http).GetTrc20BalanceAsync(Node, Contract, Owner, default));
        Assert.Equal(3, stub.Calls);
    }

    [Theory]
    [InlineData(401, "拒绝访问")]
    [InlineData(403, "拒绝访问")]
    [InlineData(429, "限流")]
    [InlineData(503, "503")]
    public async Task RejectedBalanceReadRetainsHttpStatusWithoutTheResponseBody(int code, string reason)
    {
        using var http = new HttpClient(new BalanceNode("private-response", (HttpStatusCode)code));
        var error = await Assert.ThrowsAsync<IOException>(() => new TronTransferClient(http).GetTrc20BalanceAsync(Node, Contract, Owner, default));
        var detail = OperationDiagnostics.BalanceReadFailure(error);
        Assert.Contains(code.ToString(), detail);
        Assert.Contains(reason, detail);
        Assert.DoesNotContain("private-response", detail);
    }

    [Fact]
    public void MalformedBalanceAndTimeoutRemainDifferentFromAZeroBalance()
    {
        using var reply = JsonDocument.Parse("{}");
        var error = Assert.Throws<InvalidDataException>(() => TronBalanceResponse.ReadTrx(reply.RootElement, Owner));
        Assert.Contains("没有返回账户资料", OperationDiagnostics.BalanceReadFailure(error));
        Assert.Contains("超时", OperationDiagnostics.BalanceReadFailure(new TaskCanceledException()));
        Assert.DoesNotContain("private-response", OperationDiagnostics.BalanceReadFailure(new InvalidDataException("private-response")));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"address\":\"another-wallet\",\"balance\":100}")]
    [InlineData("{\"balance\":-1}")]
    [InlineData("{\"balance\":null}")]
    [InlineData("{\"statusCode\":503,\"balance\":0}")]
    [InlineData("{\"Error\":\"node error\",\"balance\":0}")]
    public void UnidentifiedOrRejectedAccountIsUnknown(string body)
    {
        using var json = JsonDocument.Parse(body);
        Assert.Throws<InvalidDataException>(() => TronBalanceResponse.ReadTrx(json.RootElement, Owner));
    }

    [Fact]
    public void IdentifiedAccountCanOmitProtobufZero()
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { address = TronAddress.ToHex(Owner) }));
        Assert.Equal(0, TronBalanceResponse.ReadTrx(json.RootElement, Owner));
    }

    [Fact]
    public void LedgerLabelsDistinguishMissingEvidenceFromAnActualResult()
    {
        var record = new DisbursementRow(1, 1, "", "", "", 0m, 0.1m, default, DisbursementState.Unmatched,
            "匹配查询未完成：MySqlException", "", "", 0, 0, "", "", 1, 0, 0, 0, 0, 0, 1);
        Assert.Equal("查询失败", record.StateText);
        Assert.Equal("查询未完成", record.MatchResultText);
        Assert.Contains("未取得匹配结果", record.RecordNote);
        var noMatch = record with { Error = "未在自有地址目录中找到" };
        Assert.Equal("未匹配", noMatch.StateText);
        Assert.Equal("未匹配", noMatch.MatchResultText);
        var old = record with { State = DisbursementState.InsufficientFunds, Error = "主钱包 USDT 不足：现有 0，需要 0.1" };
        Assert.Contains("待核实", old.StateText);
        Assert.Contains("无法区分", old.RecordNote);
        Assert.Equal("主钱包 USDT 不足：现有 0，需要 0.1", old.Error);
        var verified = old with { Error = "当次查询的主钱包余额为 0 USDT，任务需要 0.1 USDT" };
        Assert.Equal("余额不足", verified.StateText); Assert.Equal(verified.Error, verified.RecordNote);
    }

    private sealed class BalanceNode(string usdt, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            string json;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/wallet/triggerconstantcontract":
                    json = usdt;
                    break;
                case "/wallet/getaccount":
                    // 真实节点对已激活账户会连同地址返回余额；按请求回显地址，确保余额能被核实归属。
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token)))
                        json = JsonSerializer.Serialize(new { address = body.RootElement.GetProperty("address").GetString(), balance = 68217383L });
                    break;
                default: throw new InvalidOperationException("The fixture accepts only balance queries.");
            }
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
