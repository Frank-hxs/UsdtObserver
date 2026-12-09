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

    /// <summary>CatFee 无感能量节点：只替换广播域名，免费带宽不足时由平台自动准备带宽/能量。
    /// 未配置时保持原节点行为；免费带宽读取失败一律回落到原节点（保守）。</summary>
    private static readonly object SeamlessSync = new();
    private static (string? Endpoint, string? Key) _seamlessNode;
    public static string? SeamlessEndpoint
    {
        get { lock (SeamlessSync) return _seamlessNode.Endpoint; }
        set { lock (SeamlessSync) _seamlessNode.Endpoint = value; }
    }
    public static string? SeamlessKey
    {
        get { lock (SeamlessSync) return _seamlessNode.Key; }
        set { lock (SeamlessSync) _seamlessNode.Key = value; }
    }
    // 同一付款地址的广播串行化：并行任务同时广播时，带宽/资源保护按笔生效，避免两笔竞争带宽导致其中一笔被网络丢弃。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> BroadcastLocks =
        new(StringComparer.Ordinal);
    private static SemaphoreSlim BroadcastLock(string owner) => BroadcastLocks.GetOrAdd(owner, _ => new SemaphoreSlim(1, 1));
    // 同一地址两次广播之间至少间隔 3 秒：节点的带宽/资源保护约需 2 秒生效，间隔太近时后一笔可能被节点接受却不上链。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> LastBroadcastTicks = new(StringComparer.Ordinal);

    public static void ConfigureSeamlessNode(string? endpoint, string? key)
    {
        lock (SeamlessSync) _seamlessNode = (endpoint, endpoint == null ? null : key);
    }

    /// <summary>广播一笔已签名交易（单次，绝不重试），并解释节点答复。
    /// 先用主钱包每日免费带宽；读到免费带宽不足 400 字节且配置了无感节点时改走无感节点。</summary>
    internal async Task<(DirectPaymentState State, string Detail)> BroadcastAsync(NodeConnection node, SignedDirectPayment signed, CancellationToken token,
        string stage = "交易广播", string owner = "", long bandwidthBytes = 345)
    {
        var gate = owner.Length > 0 ? BroadcastLock(owner) : null;
        if (gate != null) await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
        DirectPaymentState state;
        string detail;
        var seamless = false;
        var routeReason = "";
        try
        {
            (string? Endpoint, string? Key) settings;
            lock (SeamlessSync) settings = _seamlessNode;
            (seamless, routeReason) = string.IsNullOrEmpty(settings.Endpoint) ? (false, "未配置无感节点")
                : await ChooseBroadcastAsync(node, owner, token, bandwidthBytes).ConfigureAwait(false);
            LogPaymentState(signed.Hash, DirectPaymentState.AwaitingResult, "节点：" + (seamless ? "CatFee 无感" : "原节点") + "（" + routeReason + "）· 正在广播", stage);
            using var request = seamless
                ? RequestAt(settings.Endpoint!, "wallet/broadcasttransaction", SeamlessBody(signed), settings.Key)
                : Request(node, "wallet/broadcasthex", new { transaction = signed.TransactionHex });
            var reply = await SendOnceAsync(request, token).ConfigureAwait(false);
            (state, detail) = InterpretBroadcast(reply, signed.Hash);
        }
        catch (HttpRequestException ex) when (seamless && ex.StatusCode == HttpStatusCode.PaymentRequired)
        {
            // 只有 CatFee 的 402 表示平台余额不足、交易未转发；原节点的 402 不按拒绝处理。
            state = DirectPaymentState.NodeRejected;
            detail = "CatFee 账户余额不足（HTTP 402），交易未转发；请给 CatFee 充值后重新确认。";
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound
            or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            // HTTP 4xx 表示节点明确拒绝、交易未转发：可安全标记拒绝，由用户处理后再确认。
            state = DirectPaymentState.NodeRejected;
            detail = (seamless ? "CatFee 无感节点拒绝交易（HTTP " : "节点拒绝交易（HTTP ") + (int)(ex.StatusCode ?? 0) + "），交易未转发。";
        }
        catch (Exception ex)
        {
            state = DirectPaymentState.AwaitingResult;
            var rateLimited = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests };
            detail = seamless
                ? (rateLimited ? "CatFee 无感节点限流（HTTP 429），请按交易哈希核对后再重试。"
                    : "CatFee 无感节点没有返回有效结果，请按交易哈希核对（平台可能已处理，勿重复提交）。")
                : rateLimited ? "节点限流或额度不足，请按交易哈希查回执。" : "没有收到有效的节点答复，请按交易哈希查回执。";
        }
        LogPaymentState(signed.Hash, state, $"节点：{(seamless ? "CatFee 无感" : "原节点")}（{routeReason}）· {detail}", stage);
        if (seamless && state == DirectPaymentState.NodeRejected && (detail.Contains("BANDWITH", StringComparison.OrdinalIgnoreCase) || detail.Contains("resource insufficient", StringComparison.OrdinalIgnoreCase) || detail.Contains("账户带宽", StringComparison.Ordinal)))
            detail = "CatFee 无感节点只代付能量、不代付带宽（官方 FAQ），本笔带宽需主钱包自备（约 0.345 TRX）或开通 CatFee 波场伴侣的带宽保护。" + detail;
        return (state, detail);
        }
        finally { gate?.Release(); }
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

    public async Task<DirectPaymentOutcome> SubmitReviewedAsync(DirectPayment payment, CancellationToken token, DirectPaymentLimits? limits = null, string note = "")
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

        // 普通转账同样走统一广播路由：先免费/质押带宽，其次钱包 TRX，都没有才用 CatFee 无感节点。
        var bytes = DirectPaymentTransaction.EstimateBandwidth(payment, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var (state, detail) = await BroadcastAsync(node, signed, token, "普通转账", payment.Owner, bytes).ConfigureAwait(false);
        // 租赁凭据（平台实付）随记录一起入库，关闭弹窗后历史里仍能对账。
        var stored = note.Length > 0 ? (detail.Length > 0 ? detail + "；" + note : note) : detail;
        var message = state == DirectPaymentState.Submitted ? "节点已接收，等待链上确认。" : stored;
        try { await _ledger.UpdateDirectAsync(signed.Hash, state, stored, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { message += " 提交记录已保存，状态更新暂未写入数据库。"; }
        // 广播结果已由 BroadcastAsync 记录（节点、原因、结果），这里不再重复记一条通用结果。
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

    /// <summary>广播路由：与费用预估同一套资源规则——免费带宽 + 质押/委托带宽合起来够 400 字节就走原节点；
    /// 带宽不够但钱包 TRX 够烧带宽也走原节点；两者都没有且配置了无感节点才走 CatFee。
    /// 读不到资源余额时保持原节点，并在日志中标明「未读取」。</summary>
    /// <summary>广播路由判断（与费用预估同一套规则：单个带宽来源必须覆盖整笔交易，免费与质押不能相加；
    /// 带宽单价使用节点当前的链上费率，而不是固定 1000 SUN）。资源、余额、费率任一未知就保持原节点，
    /// 绝不据此认定需要平台代付。</summary>
    public static (bool Seamless, string Reason) DecideRoute(long? freeBytes, long? stakedBytes, long? trxSun,
        long bytes, decimal? bandwidthPriceTrx)
    {
        if (freeBytes is null || stakedBytes is null) return (false, "资源余额未知（节点未返回带宽字段），保持原节点");
        if (freeBytes >= bytes || stakedBytes >= bytes)
            return (false, $"带宽足够（免费 {freeBytes:N0} / 质押 {stakedBytes:N0} 字节，单源需 ≥{bytes}）");
        if (trxSun is null) return (false, "钱包余额未知，保持原节点");
        // 费率读不到时按链上默认 1000 SUN/字节兜底：宁可多走一次无感节点，也不能让钱包因带宽不足被节点拒绝。
        if (bandwidthPriceTrx is not { } price) price = 0.001m;
        var cost = bytes * price;
        var have = trxSun.Value / 1_000_000m;
        if (have >= cost) return (false, $"带宽不足但钱包 TRX {have:0.######} 可付带宽费 {cost:0.######} TRX");
        return (true, $"带宽不足且钱包 TRX {have:0.######} 不足以付带宽费 {cost:0.######} TRX，改走无感节点");
    }

    private async Task<(bool Seamless, string Reason)> ChooseBroadcastAsync(NodeConnection node, string owner, CancellationToken token, long bandwidthBytes)
    {
        if (owner.Length == 0) return (false, "未提供付款地址，无法判断带宽");
        try
        {
            var hex = TronAddress.ToHex(owner);
            using var resourceRequest = Request(node, "wallet/getaccountresource", new { address = hex, visible = false });
            using var accountRequest = Request(node, "wallet/getaccount", new { address = hex, visible = false });
            using var paramsRequest = Request(node, "wallet/getchainparameters", new { });
            var resource = await SendOnceAsync(resourceRequest, token).ConfigureAwait(false);
            var account = await SendOnceAsync(accountRequest, token).ConfigureAwait(false);
            var chainParams = await SendOnceAsync(paramsRequest, token).ConfigureAwait(false);
            long Long(JsonElement e, string name, long fallback = 0) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : fallback;
            // 与预检同一套有效响应校验：正文不是对象、带 error/Error、success=false、statusCode、
            // 空对象、地址缺失/null/不一致，一律视为「未知」（保持原节点）。
            // 只有通过校验的响应里被省略的零值字段才补零。
            static bool Failed(JsonElement e)
            {
                if (e.ValueKind != JsonValueKind.Object) return true;
                foreach (var property in e.EnumerateObject())
                    if (property.Name.Equals("error", StringComparison.OrdinalIgnoreCase)) return true;
                if (e.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False) return true;
                return e.TryGetProperty("statusCode", out _);
            }
            static bool AddressOk(JsonElement e, string hex) =>
                e.TryGetProperty("address", out var a) && a.ValueKind == JsonValueKind.String &&
                string.Equals(a.GetString(), hex, StringComparison.OrdinalIgnoreCase);
            if (Failed(resource) || !resource.EnumerateObject().Any())
                return (false, "钱包资源未知（节点返回错误或空响应），保持原节点");
            if (Failed(account) || !AddressOk(account, hex))
                return (false, "钱包余额未知（节点返回错误或地址缺失/不符），保持原节点");
            if (Failed(chainParams))
                return (false, "链上费率未知（节点返回错误），保持原节点");
            long Free(string name, string used) => Long(resource, name) - Long(resource, used);
            return DecideRoute(Free("freeNetLimit", "freeNetUsed"), Free("NetLimit", "NetUsed"),
                Long(account, "balance"), bandwidthBytes, BandwidthPrice(chainParams));
        }
        catch (Exception) { return (false, "资源余额读取失败，保持原节点"); }
    }

    /// <summary>节点当前带宽费率（TRX/字节）；读不到返回 null，路由保持原节点，不按默认价猜。</summary>
    private static decimal? BandwidthPrice(JsonElement chainParams)
    {
        if (chainParams.ValueKind != JsonValueKind.Object ||
            !chainParams.TryGetProperty("chainParameter", out var list) || list.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("key", out var key) &&
                key.ValueKind == JsonValueKind.String && key.GetString() == "getTransactionFee" &&
                item.TryGetProperty("value", out var value) && value.TryGetInt64(out var sun) && sun > 0)
                return sun / 1_000_000m;
        }
        return null;
    }
    /// <summary>CatFee 无感节点按 JSON 交易格式广播（raw_data_hex + signature），与文档示例一致。</summary>
    private static object SeamlessBody(SignedDirectPayment signed)
    {
        var (raw, signatures) = DirectPaymentTransaction.SplitSigned(signed.TransactionHex);
        return new { raw_data_hex = raw, signature = signatures };
    }

    private static HttpRequestMessage RequestAt(string baseUrl, string route, object body, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUrl.TrimEnd('/') + "/" + route))
        { Content = JsonContent.Create(body) };
        if (key is { Length: > 0 }) request.Headers.Add("CF-NODE-KEY", key);
        return request;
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

    /// <summary>CatFee 无感节点业务错误码的中文解释（与转账中断相关的部分）。</summary>
    private static string CatFeeNodeReason(int code) => code switch
    {
        106 => "平台限流（code 106），请降低频率后重试",
        201 => "CatFee 平台账户余额不足（code 201），请充值平台余额",
        1101 => "该地址已绑定其他托管服务（code 1101）",
        1102 => "托管地址尚未在 TRON 激活（code 1102）",
        1201 => "无感能量入口已禁用（code 1201），请在 CatFee 用户中心启用",
        1202 => "交易 owner 地址尚未绑定到入口（code 1202），请绑定该地址或改用无认证入口",
        1203 => "绑定地址已禁用（code 1203）",
        1204 => "绑定地址已过期（code 1204）",
        1205 => "绑定地址配额不足（code 1205），请补充配额",
        1206 => "配额模式或配置发生变化（code 1206），请刷新配置后重试",
        1207 => "当前配额模式不支持该交易类型（code 1207）",
        1208 => "单笔能量需求超过配额上限（code 1208），增加总配额不能解除单笔限制",
        1209 => "能量估算或购买数量超出允许范围（code 1209）",
        _ => "CatFee 无感节点拒绝（code " + code.ToString(System.Globalization.CultureInfo.InvariantCulture) + "）"
    };
    internal static (DirectPaymentState, string) InterpretBroadcast(JsonElement reply, string hash)
    {
        const string uncertain = "节点答复不完整，请按交易哈希查回执。";
        var code = Field(reply,"code");
        // CatFee 无感节点的业务错误码（数值）：入口禁用、地址未绑定、配额不足、单笔超限、平台余额不足等。
        if (reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("code", out var numericCode) &&
            numericCode.ValueKind == JsonValueKind.Number && numericCode.TryGetInt32(out var catfeeCode) && catfeeCode > 0)
            return (DirectPaymentState.NodeRejected, CatFeeNodeReason(catfeeCode) + " · " + OperationDiagnostics.NodeReason(Field(reply, "message")));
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
