using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record DirectPaymentOutcome(string Hash, string Message);

public sealed partial class DirectPaymentService : IDisposable
{
    private readonly MySqlMainWalletStore _wallets;
    private readonly WalletHistoryStore _ledger;
    private readonly Func<NodeConnection?> _node;
    private readonly IChainReader _chain;
    private readonly HttpClient _http;
    private readonly ReadOnlyRequestDispatcher? _reads;
    public Action<string>? ActivityLog { get; init; }

    public DirectPaymentService(MySqlMainWalletStore wallets, WalletHistoryStore ledger, Func<NodeConnection?> node,
        IChainReader chain, ReadOnlyRequestDispatcher? reads)
        : this(wallets, ledger, node, chain, reads, new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 1024 * 1024 }) { }

    internal DirectPaymentService(MySqlMainWalletStore wallets, WalletHistoryStore ledger, Func<NodeConnection?> node,
        IChainReader chain, ReadOnlyRequestDispatcher? reads, HttpClient http)
    {
        _wallets = wallets; _ledger = ledger; _node = node; _chain = chain; _reads = reads; _http = http;
    }

    public Task<OutgoingWalletPreference> CurrentWalletAsync(CancellationToken token) => _wallets.OutgoingPreferenceAsync(token);

    /// <summary>当前 TRON 节点连接（已校验）；静默代付的两跳执行与回执轮询复用同一节点配置。</summary>
    internal Task<NodeConnection> CurrentNodeAsync(CancellationToken token) => GetNodeAsync(token);

    /// <summary>本地签名一笔直付交易（不广播、不写直付库）。供两跳执行器对中转地址复用同一签名实现。</summary>
    internal async Task<SignedDirectPayment> SignAsync(DirectPayment payment, byte[] privateKey, CancellationToken token)
    {
        var node = await GetNodeAsync(token).ConfigureAwait(false);
        var config = new MonitorConfig("disbursement-hop", "", Chain.Tron, node.Endpoint, MainWalletAsset.TronUsdt,
            payment.Owner, 6, 0, ApiKey: node.ApiKey);
        var height = await _chain.GetHeadAsync(config, token).ConfigureAwait(false);
        var block = await _chain.ReadHeaderAsync(config, height, token).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            return DirectPaymentTransaction.Sign(payment, block, now, privateKey);
        }
        catch (InvalidDataException) { throw new MainWalletException("ReferenceBlockInvalid"); }
        catch (ArgumentException) { throw new MainWalletException("InvalidPrivateKey"); }
    }

    /// <summary>广播一笔已签名交易（单次，绝不重试），并解释节点答复。</summary>
    internal async Task<(DirectPaymentState State, string Detail)> BroadcastAsync(NodeConnection node, SignedDirectPayment signed, CancellationToken token,
        string stage = "交易广播")
    {
        DirectPaymentState state;
        string detail;
        try
        {
            using var request = Request(node, "wallet/broadcasthex", new { transaction = signed.TransactionHex });
            var reply = await SendOnceAsync(request, token).ConfigureAwait(false);
            (state, detail) = InterpretBroadcast(reply, signed.Hash);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
            or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            // HTTP 4xx 表示节点明确拒绝了本次请求（未处理），交易不可能已上链，可安全标记拒绝。
            state = DirectPaymentState.NodeRejected;
            detail = "节点拒绝交易（HTTP " + (int)(ex.StatusCode ?? 0) + "）";
        }
        catch (Exception ex)
        {
            state = DirectPaymentState.AwaitingResult;
            detail = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                ? "节点限流或额度不足，请按交易哈希查回执。" : "没有收到有效的节点答复，请按交易哈希查回执。";
        }
        LogPaymentState(signed.Hash, state, detail, stage);
        return (state, detail);
    }

    /// <summary>读取并核验一笔交易在 solidified 节点的回执；无回执或未证实时返回 null（不写直付库）。</summary>
    internal async Task<long?> ReadConfirmedBlockAsync(NodeConnection node, string hash, string owner, string recipient, long amountSun, CancellationToken token)
    {
        using var request = Request(node, "walletsolidity/gettransactioninfobyid", new { value = hash });
        var receipt = _reads == null ? await SendOnceAsync(request, token).ConfigureAwait(false) :
            await _reads.SendAsync(request, token, TimeSpan.FromSeconds(3), node.RequestsPerSecond,
                dailyWarningBudget: node.EffectiveDailyWarningBudget).ConfigureAwait(false);
        var record = new DirectPaymentRecord(0, Guid.Empty.ToString("N"), 0, owner, recipient, amountSun, 0, hash, DirectPaymentState.AwaitingResult, "");
        var (state, _) = InterpretReceipt(receipt, record);
        return state == DirectPaymentState.Confirmed ? ReadBlock(receipt) : null;
    }

    private static long? ReadBlock(JsonElement root) =>
        root.TryGetProperty("blockNumber", out var block) && block.ValueKind == JsonValueKind.Number && block.TryGetInt64(out var height)
            && height > 0 ? height : null;

    public async Task<DirectPaymentOutcome> SubmitReviewedAsync(DirectPayment payment, CancellationToken token, DirectPaymentLimits? limits = null)
    {
        var requestId = payment.RequestId.ToString("N");
        var known = await _ledger.FindDirectAsync(requestId, token).ConfigureAwait(false);
        if (known != null) return new(known.Hash, known.StatusText + "。本次没有再次提交。");
        limits?.Validate(payment);
        var node = await GetNodeAsync(token).ConfigureAwait(false);
        var config = new MonitorConfig("manual-payment", "", Chain.Tron, node.Endpoint, MainWalletAsset.TronUsdt,
            payment.Owner, 6, 0, ApiKey: node.ApiKey);
        var height = await _chain.GetHeadAsync(config, token).ConfigureAwait(false);
        var block = await _chain.ReadHeaderAsync(config, height, token).ConfigureAwait(false);
        SignedDirectPayment signed;
        try { signed = await _wallets.ReserveDirectAsync(payment, block, token, limits).ConfigureAwait(false); }
        catch (MainWalletException e) when (e.Code == "AlreadySubmitted")
        {
            var previous = await _ledger.FindDirectAsync(requestId, token).ConfigureAwait(false);
            if (previous == null) throw;
            return new(previous.Hash, previous.StatusText + "。本次没有再次提交。");
        }

        DirectPaymentState state;
        string detail;
        try
        {
            using var request = Request(node, "wallet/broadcasthex", new { transaction = signed.TransactionHex });
            var reply = await SendOnceAsync(request, token).ConfigureAwait(false);
            (state, detail) = InterpretBroadcast(reply, signed.Hash);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
            or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            // HTTP 4xx 表示节点明确拒绝了本次请求（未处理），交易不可能已上链，可安全标记拒绝。
            state = DirectPaymentState.NodeRejected;
            detail = "节点拒绝交易（HTTP " + (int)(ex.StatusCode ?? 0) + "）";
        }
        catch (Exception ex)
        {
            state = DirectPaymentState.AwaitingResult;
            detail = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                ? "节点限流或额度不足，请按交易哈希查回执。" : "没有收到有效的节点答复，请按交易哈希查回执。";
        }
        var message = state == DirectPaymentState.Submitted ? "节点已接收，等待链上确认。" : detail;
        try { await _ledger.UpdateDirectAsync(signed.Hash, state, detail, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { message += " 提交记录已保存，状态更新暂未写入数据库。"; }
        LogPaymentState(signed.Hash, state, message);
        return new(signed.Hash, message);
    }

    private async Task<NodeConnection> GetNodeAsync(CancellationToken token)
    {
        var node = await Task.Run(_node, token).ConfigureAwait(false);
        if (node?.Chain != Chain.Tron || !Uri.TryCreate(node.Endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && uri.Scheme != "http"))
            throw new InvalidOperationException("请在节点设置中配置 TRON 主网");
        return node;
    }

    private static HttpRequestMessage Request(NodeConnection node, string route, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(node.Endpoint.TrimEnd('/') + "/"), route))
            { Content = JsonContent.Create(body) };
        if (node.ApiKey.Length > 0) request.Headers.Add("TRON-PRO-API-KEY", node.ApiKey);
        return request;
    }

    private async Task<JsonElement> SendOnceAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: token).ConfigureAwait(false);
    }

    private static string Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    internal static (DirectPaymentState, string) InterpretBroadcast(JsonElement reply, string hash)
    {
        const string uncertain = "节点答复不完整，请按交易哈希查回执。";
        var code = Field(reply,"code");
        if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("result", out var result) ||
            reply.TryGetProperty("Error", out _) || !string.Equals(Field(reply,"txid"), hash, StringComparison.OrdinalIgnoreCase))
        {
            var notice = code is "CONTRACT_VALIDATE_ERROR" or "SIGERROR" or "BANDWITH_ERROR" or "BANDWIDTH_ERROR"
                or "TAPOS_ERROR" or "TRANSACTION_EXPIRATION_ERROR"
                ? $" 节点附带 {code}，{OperationDiagnostics.NodeReason(Field(reply, "message"))}。"
                : "";
            return (DirectPaymentState.AwaitingResult, uncertain + notice);
        }
        if (result.ValueKind == JsonValueKind.True && code is "" or "SUCCESS")
            return (DirectPaymentState.Submitted, "");
        if (result.ValueKind != JsonValueKind.False) return (DirectPaymentState.AwaitingResult, uncertain);
        (DirectPaymentState state, string detail) = code switch
        {
            "CONTRACT_VALIDATE_ERROR" => (DirectPaymentState.NodeRejected, "节点未通过交易校验（CONTRACT_VALIDATE_ERROR）"),
            "SIGERROR" => (DirectPaymentState.NodeRejected, "节点拒绝签名，请检查账户权限（SIGERROR）"),
            "BANDWITH_ERROR" or "BANDWIDTH_ERROR" => (DirectPaymentState.NodeRejected, "账户带宽或 TRX 不足（" + code + "）"),
            "TAPOS_ERROR" or "TRANSACTION_EXPIRATION_ERROR" => (DirectPaymentState.NodeRejected, "节点拒绝交易，参考区块或有效期不符（" + code + "）"),
            "DUP_TRANSACTION_ERROR" => (DirectPaymentState.AwaitingResult, "节点已见过该交易，请按交易哈希查回执。"),
            _ => (DirectPaymentState.AwaitingResult, uncertain)
        };
        return state == DirectPaymentState.NodeRejected
            ? (state, detail + " · " + OperationDiagnostics.NodeReason(Field(reply, "message"))) : (state, detail);
    }

    public async Task<string> CheckReceiptAsync(DirectPaymentRecord record, CancellationToken token)
    {
        var node = await GetNodeAsync(token).ConfigureAwait(false);
        using var request = Request(node, "walletsolidity/gettransactioninfobyid", new { value = record.Hash });
        var receipt = _reads == null ? await SendOnceAsync(request, token).ConfigureAwait(false) :
            await _reads.SendAsync(request, token, TimeSpan.FromSeconds(3), node.RequestsPerSecond,
                dailyWarningBudget: node.EffectiveDailyWarningBudget).ConfigureAwait(false);
        var (state, message) = InterpretReceipt(receipt, record);
        if (state.HasValue)
        {
            var costs = receipt.GetProperty("receipt");
            var hasFees = NonNegative(receipt, "fee").HasValue || NonNegative(costs, "energy_fee").HasValue || NonNegative(costs, "net_fee").HasValue;
            await _ledger.UpdateDirectAsync(record.Hash, state.Value, message, token, hasFees).ConfigureAwait(false);
            if (state != record.State) LogPaymentState(record.Hash, state.Value, message);
        }
        return message;
    }

    private void LogPaymentState(string hash, DirectPaymentState state, string detail, string stage = "交易")
    {
        if (ActivityLog == null) return;
        var status = state switch
        {
            DirectPaymentState.Submitted => "节点已受理，等待链上确认",
            DirectPaymentState.NodeRejected => "节点拒绝",
            DirectPaymentState.Confirmed => "链上已确认",
            DirectPaymentState.ExecutionFailed => "链上执行失败",
            _ => "结果待核实"
        };
        var id = hash.Length == 64 && hash.All(Uri.IsHexDigit) ? hash : "哈希未核实";
        ActivityLog($"{stage} {id} · {status}" + (detail.Length > 0 ? " · " + detail : ""));
    }

    internal static (DirectPaymentState?, string) InterpretReceipt(JsonElement root, DirectPaymentRecord record)
    {
        if (!string.Equals(Field(root,"id"), record.Hash, StringComparison.OrdinalIgnoreCase) ||
            !root.TryGetProperty("blockNumber", out var block) || block.ValueKind != JsonValueKind.Number ||
            !block.TryGetInt64(out var height) || height <= 0 || !root.TryGetProperty("receipt", out var receipt))
            return (null, "还没有这笔交易的已固化回执，可稍后再查。");
        var result = Field(receipt, "result");
        if (Field(root, "result") == "FAILED" || result is "REVERT" or "OUT_OF_ENERGY" or "OUT_OF_TIME" or "FAILED" or "ILLEGAL_OPERATION")
        {
            var reason = result switch { "OUT_OF_ENERGY" => "能量不足", "REVERT" => "合约回退", "OUT_OF_TIME" => "执行超时", _ => "合约执行失败" };
            var code = result is "REVERT" or "OUT_OF_ENERGY" or "OUT_OF_TIME" or "ILLEGAL_OPERATION" ? result : "FAILED";
            var extra = Field(root, "resMessage");
            return (DirectPaymentState.ExecutionFailed, $"链上执行失败 · {reason}（{code}）" +
                (extra.Length > 0 ? " · " + OperationDiagnostics.NodeReason(extra) : "") + ReceiptCost(root, receipt));
        }
        var transferTopicSeen = false;
        if (result == "SUCCESS" && root.TryGetProperty("log", out var logs) && logs.ValueKind == JsonValueKind.Array)
        {
            var contract = TronAddress.ToHex(MainWalletAsset.TronUsdt)[2..];
            string topicFrom = TronAddress.ToHex(record.Owner)[2..].PadLeft(64, '0');
            string topicTo = TronAddress.ToHex(record.Recipient)[2..].PadLeft(64, '0');
            string amount = record.AmountSun.ToString("x64", CultureInfo.InvariantCulture);
            const string transfer = "ddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
            foreach (var log in logs.EnumerateArray())
            {
                if (!log.TryGetProperty("topics", out var topics) || topics.ValueKind != JsonValueKind.Array || topics.GetArrayLength() != 3)
                    continue;
                var topic0 = topics[0].ValueKind == JsonValueKind.String ? topics[0].GetString() : "";
                if (string.Equals(topic0, transfer, StringComparison.OrdinalIgnoreCase)) transferTopicSeen = true;
                if (!string.Equals(Field(log,"address"), contract, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Field(log,"data"), amount, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(topic0, transfer, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (topics.EnumerateArray().All(t => t.ValueKind == JsonValueKind.String) &&
                    topics.EnumerateArray().Select(t => t.GetString()).SequenceEqual([transfer,topicFrom,topicTo], StringComparer.OrdinalIgnoreCase))
                    return (DirectPaymentState.Confirmed, "链上已确认" + ReceiptCost(root, receipt));
            }
        }
        // 交易固化成功、日志里连一条 Transfer 事件都没有 = 合约拒绝了本次转账（返回 false：收款地址被冻结/黑名单等）。
        // 这是确定结果而不是「回执未到」：立即报出真实原因，绝不按超时反复重查。
        if (result == "SUCCESS" && !transferTopicSeen)
            return (DirectPaymentState.ExecutionFailed,
                "交易已在链上执行成功，但没有产生 USDT 转账事件（合约拒绝了本次转账，收款地址可能被冻结或列入黑名单），USDT 未转出" +
                ReceiptCost(root, receipt));
        return (null, "回执尚未证实这笔 USDT 到账，请稍后再查。");
    }

    private static string ReceiptCost(JsonElement root, JsonElement receipt)
    {
        var total = NonNegative(root, "fee");
        var energy = NonNegative(receipt, "energy_fee");
        var bandwidth = NonNegative(receipt, "net_fee");
        var parts = new List<string>(3);
        if (total.HasValue) parts.Add("实付网络费 " + UsdtAmount.SunText(total.Value) + " TRX");
        if (energy.HasValue) parts.Add("能量费 " + UsdtAmount.SunText(energy.Value) + " TRX");
        if (bandwidth.HasValue) parts.Add("带宽费 " + UsdtAmount.SunText(bandwidth.Value) + " TRX");
        return parts.Count > 0 ? " · " + string.Join("，", parts) : "";
    }

    public void Dispose() => _http.Dispose();
}
