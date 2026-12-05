using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record WalletBalanceReading(long? Usdt, long? Trx, string UsdtIssue, string TrxIssue, SourceRequestException? Cooldown)
{
    public bool Complete => Usdt.HasValue && Trx.HasValue;
    public bool Partial => Usdt.HasValue != Trx.HasValue;
    public string CooldownReason => Cooldown == null ? "" : ReadOnlyWalletBalances.HttpIssue(Cooldown);
    public string Issue => (UsdtIssue, TrxIssue) switch
    {
        ("", "") => "",
        (_, "") => "USDT：" + UsdtIssue,
        ("", _) => "TRX：" + TrxIssue,
        _ when UsdtIssue == TrxIssue => UsdtIssue,
        _ => $"USDT：{UsdtIssue}；TRX：{TrxIssue}"
    };
}

public sealed class ReadOnlyWalletBalances(ReadOnlyRequestDispatcher requests)
{
    public async Task<(long Usdt, long Trx)> ReadAsync(NodeConnection node, string contract, string address, CancellationToken token)
    {
        var owner = TronAddress.ToHex(address);
        var tokenResult = await BalanceOfAsync(node, TronAddress.ToHex(contract), owner, owner, token).ConfigureAwait(false);
        var amount = TronBalanceResponse.ReadUsdt(tokenResult);
        var account = await AccountAsync(node, owner, token).ConfigureAwait(false);
        return (amount, TronBalanceResponse.ReadTrx(account, address));
    }

    /// <summary>Public portfolio display can show one verified asset even when the other has no usable reply.</summary>
    public async Task<WalletBalanceReading> ReadForDisplayAsync(NodeConnection node, string contract, string address, CancellationToken token)
    {
        var owner = TronAddress.ToHex(address);
        var tokenContract = TronAddress.ToHex(contract);
        SourceRequestException? pause = null;

        async Task<(long? Sun, string Issue)> ReadAssetAsync(Func<CancellationToken, Task<long>> read)
        {
            token.ThrowIfCancellationRequested();
            if (pause != null) return (null, HttpIssue(pause));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            try { return (await read(deadline.Token).ConfigureAwait(false), ""); }
            catch (SourceRequestException e)
            {
                if (e.RetryAfter.HasValue || e.QuotaExhausted) pause = e;
                return (null, HttpIssue(e));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return (null, "节点查询超时"); }
            catch (TimeoutException) { return (null, "节点查询超时"); }
            catch (InvalidDataException e) { return (null, e.Message); }
            catch (JsonException) { return (null, "节点响应不是有效的 JSON"); }
            catch (HttpRequestException e) { return (null, HttpIssue(e)); }
            catch (IOException) { return (null, "节点连接中断或请求排队超时"); }
        }

        var trx = await ReadAssetAsync(async ct =>
        {
            var account = await AccountAsync(node, owner, ct).ConfigureAwait(false);
            if (account.ValueKind == JsonValueKind.Object && !account.EnumerateObject().Any())
                throw new InvalidDataException("节点未查到账户，地址可能尚未激活");
            if (account.ValueKind == JsonValueKind.Object && account.TryGetProperty("balance", out _) &&
                !account.TryGetProperty("address", out _))
                throw new InvalidDataException("节点返回了余额，但缺少对应的钱包地址");
            return TronBalanceResponse.ReadTrx(account, address);
        }).ConfigureAwait(false);
        var usdt = await ReadAssetAsync(async ct =>
        {
            // balanceOf reads its argument. An unactivated address need not be the caller of this read-only simulation.
            var reply = await BalanceOfAsync(node, tokenContract, trx.Sun.HasValue ? owner : tokenContract, owner, ct).ConfigureAwait(false);
            if (reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("transaction", out var tx) && tx.ValueKind == JsonValueKind.Object &&
                tx.TryGetProperty("ret", out var results) && results.ValueKind == JsonValueKind.Array &&
                results.EnumerateArray().Any(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("ret", out var state) &&
                    state.ValueKind == JsonValueKind.String && state.GetString() == "FAILED"))
                throw new InvalidDataException("节点报告余额合约调用失败");
            return TronBalanceResponse.ReadUsdt(reply);
        }).ConfigureAwait(false);
        return new(usdt.Sun, trx.Sun, usdt.Issue, trx.Issue, pause);
    }

    internal static string HttpIssue(HttpRequestException e) => e switch
    {
        SourceRequestException { QuotaExhausted: true } => "节点 API 额度已耗尽",
        SourceRequestException { FrequencyLimited: true } => $"节点限流（HTTP {(int)e.StatusCode!.Value}）",
        { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => $"节点拒绝访问（HTTP {(int)e.StatusCode.Value}），请检查节点 API Key 或权限",
        { StatusCode: HttpStatusCode.TooManyRequests } => "节点限流（HTTP 429）",
        { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout } => $"节点查询超时（HTTP {(int)e.StatusCode.Value}）",
        { StatusCode: { } status } => $"节点返回 HTTP {(int)status}",
        _ => "无法连接节点，请检查节点地址和网络"
    };

    private Task<JsonElement> AccountAsync(NodeConnection node, string owner, CancellationToken token) =>
        PostAsync(node, "wallet/getaccount", new { address = owner, visible = false }, token);

    private Task<JsonElement> BalanceOfAsync(NodeConnection node, string contract, string caller, string owner, CancellationToken token) =>
        PostAsync(node, "wallet/triggerconstantcontract", new
        {
            owner_address = caller, contract_address = contract, function_selector = "balanceOf(address)",
            parameter = owner[2..].PadLeft(64, '0'), visible = false
        }, token);

    private async Task<JsonElement> PostAsync(NodeConnection node, string route, object body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(node.Endpoint.TrimEnd('/') + "/"), route))
        { Content = JsonContent.Create(body) };
        if (node.ApiKey.Length > 0) request.Headers.Add("TRON-PRO-API-KEY", node.ApiKey);
        return await requests.SendAsync(request, token, TimeSpan.FromSeconds(30), node.ApiKey.Length == 0 ? 1 : node.RequestsPerSecond,
            dailyWarningBudget: node.EffectiveDailyWarningBudget).ConfigureAwait(false);
    }
}
