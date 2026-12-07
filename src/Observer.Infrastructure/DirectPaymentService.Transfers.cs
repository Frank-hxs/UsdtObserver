using System.Net.Http.Json;
using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>两跳执行专用的转账原语：TRX 费用补充签名、回执读取（区分已确认/链上失败/尚未固化）。</summary>
public sealed partial class DirectPaymentService
{
    /// <summary>本地签名一笔原生 TRX 转账（费用补充用）。构造与广播分离，失败不会上链。</summary>
    internal async Task<SignedDirectPayment> SignTrxAsync(string from, string to, long amountSun, byte[] privateKey, CancellationToken token)
    {
        var node = await GetNodeAsync(token).ConfigureAwait(false);
        var config = new MonitorConfig("disbursement-funding", "", Chain.Tron, node.Endpoint, MainWalletAsset.TronUsdt,
            from, 6, 0, ApiKey: node.ApiKey);
        var height = await _chain.GetHeadAsync(config, token).ConfigureAwait(false);
        var block = await _chain.ReadHeaderAsync(config, height, token).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            return DirectPaymentTransaction.SignTrx(from, to, amountSun, block, now, privateKey);
        }
        catch (InvalidDataException) { throw new MainWalletException("ReferenceBlockInvalid"); }
        catch (ArgumentException) { throw new MainWalletException("InvalidPrivateKey"); }
    }

    /// <summary>
    /// 轮询一笔原生 TRX 转账的已固化回执。返回 (已确认高度, 链上失败原因)：
    /// 确认 → (高度, null)；回执显示执行失败 → (null, 原因)；超时仍未固化 → (null, null)。
    /// 节点瞬时故障按「尚未固化」继续轮询，不中断执行。
    /// </summary>
    internal async Task<(long? Height, string? Failure)> PollTrxReceiptAsync(NodeConnection node, string hash,
        TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            JsonElement receipt;
            try
            {
                using var request = Request(node, "walletsolidity/gettransactioninfobyid", new { value = hash });
                receipt = _reads == null ? await SendOnceAsync(request, token).ConfigureAwait(false) :
                    await _reads.SendAsync(request, token, TimeSpan.FromSeconds(3), node.RequestsPerSecond,
                        dailyWarningBudget: node.EffectiveDailyWarningBudget).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { receipt = default; }
            catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException) { receipt = default; }
            if (receipt.ValueKind == JsonValueKind.Object && string.Equals(Field(receipt, "id"), hash, StringComparison.OrdinalIgnoreCase) &&
                receipt.TryGetProperty("blockNumber", out var block) &&
                block.ValueKind == JsonValueKind.Number && block.TryGetInt64(out var height) && height > 0)
            {
                var result = ReceiptResult(receipt);
                if (Field(receipt, "result") == "FAILED" || result is not ("" or "SUCCESS"))
                {
                    var code = result is "REVERT" or "OUT_OF_ENERGY" or "OUT_OF_TIME" or "ILLEGAL_OPERATION" ? result : "FAILED";
                    var reason = $"回执结果 {code} · " + OperationDiagnostics.NodeReason(Field(receipt, "resMessage"));
                    LogPaymentState(hash, DirectPaymentState.ExecutionFailed, reason, "TRX 补款回执");
                    return (null, reason);
                }
                LogPaymentState(hash, DirectPaymentState.Confirmed, $"固化区块 {height}", "TRX 补款回执");
                return (height, null);
            }
            if (DateTimeOffset.UtcNow >= deadline) return (null, null);
            await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 读取并核验一笔 USDT 转账在 solidified 节点的回执。
    /// 返回 (已确认高度, 链上失败原因, 实付 sun, 带宽字节)：确认 → (高度, null, 费用, 带宽)；
    /// 回执显示执行失败 → (null, 原因, 费用, 带宽)；尚未固化或未证实 → (null, null, 0, 0)。
    /// 节点瞬时故障按「尚未固化」处理，不中断执行。
    /// </summary>
    internal async Task<(long? Height, string? Failure, long FeeSun, long NetUsage, long EnergySun)> ReadUsdtReceiptAsync(NodeConnection node, string hash,
        string owner, string recipient, long amountSun, CancellationToken token)
    {
        JsonElement receipt;
        try
        {
            using var request = Request(node, "walletsolidity/gettransactioninfobyid", new { value = hash });
            receipt = _reads == null ? await SendOnceAsync(request, token).ConfigureAwait(false) :
                await _reads.SendAsync(request, token, TimeSpan.FromSeconds(3), node.RequestsPerSecond,
                    dailyWarningBudget: node.EffectiveDailyWarningBudget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (null, null, 0, 0, 0); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException) { return (null, null, 0, 0, 0); }
        var record = new DirectPaymentRecord(0, Guid.Empty.ToString("N"), 0, owner, recipient, amountSun, 0, hash, DirectPaymentState.AwaitingResult, "");
        var (state, message) = InterpretReceipt(receipt, record);
        if (state is DirectPaymentState.Confirmed or DirectPaymentState.ExecutionFailed)
            LogPaymentState(hash, state.Value, message);
        var fee = NonNegative(receipt, "fee");
        var net = receipt.TryGetProperty("receipt", out var receiptBody) ? NonNegative(receiptBody, "net_usage") : null;
        var energy = receipt.TryGetProperty("receipt", out var receiptEnergy) ? NonNegative(receiptEnergy, "energy_usage_total") : null;
        if (state == DirectPaymentState.Confirmed) return (ReadBlock(receipt), null, fee ?? 0, net ?? 0, energy ?? 0);
        return state == DirectPaymentState.ExecutionFailed ? (null, message, fee ?? 0, net ?? 0, energy ?? 0) : (null, null, 0, 0, 0);
    }

    private static string ReceiptResult(JsonElement root)
    {
        if (!root.TryGetProperty("receipt", out var receipt) || receipt.ValueKind != JsonValueKind.Object)
            return "";
        return Field(receipt, "result");
    }
}
