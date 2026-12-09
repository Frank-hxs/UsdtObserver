using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Observer.Desktop;

internal sealed record CatFeeAccountBalance(long TrxSun, long? UsdtSun);

internal sealed class CatFeeApi(HttpClient http, TimeProvider? clock = null)
{
    internal static readonly CatFeeApi Live = new(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 128 * 1024
    });

    internal async Task<(long TrxSun, long UsdtSun)> BalanceAsync(CatFeeCredentials credentials, CancellationToken ct)
    {
        var balance = await ReadAccountBalanceAsync(credentials, ct).ConfigureAwait(false);
        return (balance.TrxSun, balance.UsdtSun.GetValueOrDefault());
    }

    internal async Task<CatFeeAccountBalance> ReadAccountBalanceAsync(CatFeeCredentials credentials, CancellationToken ct)
    {
        var data = await SendAsync(HttpMethod.Get, "/v1/account", "", credentials, ct).ConfigureAwait(false);
        if (Number(data, "balance") is not { } balance)
            throw new RentalIssue("CatFee 未返回有效的平台 TRX 余额。");
        return new(balance, Number(data, "balance_usdt"));
    }

    internal async Task<long> ReadNodeHeightAsync(CatFeeNodeSettings settings, CancellationToken ct)
    {
        var node = CatFeeNodeSettings.Review(settings.Url, settings.Key);
        if (node.Url.Length == 0) throw new RentalIssue("请先填写无感节点域名。");
        using var request = new HttpRequestMessage(HttpMethod.Post, node.Url + "/wallet/getblock")
        { Content = JsonContent.Create(new { detail = false }) };
        if (node.Key.Length > 0) request.Headers.Add("CF-NODE-KEY", node.Key);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var detail = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "请核对节点密钥和鉴权设置。",
                HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => "请核对域名以及该节点是否开放区块查询。",
                HttpStatusCode.TooManyRequests => "节点限流，请稍后重试。",
                _ => "节点未完成只读查询。"
            };
            throw new RentalIssue($"HTTP {(int)response.StatusCode}。{detail}");
        }
        var root = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct).ConfigureAwait(false);
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("Error", out _) || root.TryGetProperty("error", out _) ||
            root.TryGetProperty("success", out var success) && success.ValueKind != JsonValueKind.True ||
            root.TryGetProperty("statusCode", out var status) && status.ValueKind == JsonValueKind.Number &&
                status.TryGetInt32(out var statusCode) && statusCode >= 400 ||
            !root.TryGetProperty("blockID", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
            !root.TryGetProperty("block_header", out var header) || header.ValueKind != JsonValueKind.Object ||
            !header.TryGetProperty("raw_data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("number", out var number) || number.ValueKind != JsonValueKind.Number ||
            !number.TryGetInt64(out var height) || height <= 0)
            throw new RentalIssue("节点已响应，但没有返回有效区块头，无法确认只读连接。");
        return height;
    }

    /// <summary>报价查询：瞬时失败（111/113/超时/网络）自动重试一次；鉴权、限流、IP 类错误直接抛出，不做无意义重试。</summary>
    // 鉴权/限流/IP/参数类错误不重试：重试也不会有不同结果，还会触发平台限流。
    private static bool IsFatalRejection(string message) =>
        message.Contains("101", StringComparison.Ordinal) || message.Contains("106", StringComparison.Ordinal) ||
        message.Contains("107", StringComparison.Ordinal) || message.Contains("201", StringComparison.Ordinal) ||
        message.Contains("签名", StringComparison.Ordinal) || message.Contains("IP", StringComparison.Ordinal);

    internal async Task<long> EstimateWithRetryAsync(int energy, CatFeeCredentials credentials, CancellationToken ct)
    {
        try
        {
            return await EstimateAsync(energy, credentials, ct).ConfigureAwait(false);
        }
        catch (Exception first) when (first is not OperationCanceledException && !IsFatalRejection(first.Message))
        {
            await Task.Delay(800, ct).ConfigureAwait(false);
            return await EstimateAsync(energy, credentials, ct).ConfigureAwait(false);
        }
    }

    internal async Task<long> EstimateAsync(int energy, CatFeeCredentials credentials, CancellationToken ct)
    {
        var data = await SendAsync(HttpMethod.Get, "/v1/estimate", ResourceQuery(energy), credentials, ct).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Number || !data.TryGetInt64(out var sun) || sun <= 0)
            throw new RentalIssue("CatFee 未返回有效的租赁报价。");
        return sun;
    }

    internal Task<CatFeeOrder> CreateAsync(string owner, int energy, Guid attempt, CatFeeCredentials credentials,
        CancellationToken ct, bool activate = false)
        => ReadOrderAsync(HttpMethod.Post,
            ResourceQuery(energy) + "&receiver=" + Uri.EscapeDataString(owner) +
            "&activate=" + (activate ? "true" : "false") + "&client_order_id=" + attempt.ToString("N"), credentials, ct);

    internal Task<CatFeeOrder> LookupAsync(Guid attempt, CatFeeCredentials credentials, CancellationToken ct)
        => ReadOrderAsync(HttpMethod.Get, "client_order_id=" + attempt.ToString("N"), credentials, ct);

    private async Task<CatFeeOrder> ReadOrderAsync(HttpMethod method, string query, CatFeeCredentials credentials, CancellationToken ct)
    {
        var data = await SendAsync(method, "/v1/order", query, credentials, ct).ConfigureAwait(false);
        var id = Code(data, "id");
        var client = Code(data, "client_order_id");
        var owner = Code(data, "receiver");
        var type = Code(data, "resource_type");
        if (id.Length == 0 || client.Length != 32 || owner.Length != 34 || type is not ("" or "ENERGY") ||
            Number(data, "quantity") is not { } energy || energy <= 0)
            throw new RentalIssue("CatFee 返回的订单资料不完整，需核对后继续。");
        return new(id, client, owner, energy, Code(data, "status"), Code(data, "confirm_status"),
            Number(data, "pay_amount_sun"), Number(data, "activate_amount_sun") ?? 0);
    }

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, string query, CatFeeCredentials credentials, CancellationToken ct)
    {
        var timestamp = (clock ?? TimeProvider.System).GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(method, "https://api.catfee.io" + path + (query.Length > 0 ? "?" + query : ""));
        if (method == HttpMethod.Post) request.Content = JsonContent.Create(new { });
        request.Headers.Add("CF-ACCESS-KEY", credentials.Key);
        request.Headers.Add("CF-ACCESS-TIMESTAMP", timestamp);
        // 文档要求签名串包含完整 requestPath（含查询参数）：只签 path 会让带参数的请求返回 101。
        var signedPath = query.Length > 0 ? path + "?" + query : path;
        request.Headers.Add("CF-ACCESS-SIGN", Signature(credentials.Secret, timestamp, method.Method, signedPath));
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var hint = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "请检查密钥、IP 白名单和账户权限。",
                HttpStatusCode.TooManyRequests => "请求受到平台限流。",
                _ => "可到 CatFee 核对订单状态。"
            };
            var message = $"CatFee 返回 HTTP {(int)response.StatusCode}。{hint}";
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest or
                HttpStatusCode.UnprocessableEntity) throw new CatFeeRejected(message);
            throw new RentalIssue(message);
        }
        var root = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct).ConfigureAwait(false);
        long? code = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
        if (code is not 0)
        {
            var subCode = Code(root, "sub_code");
            var result = subCode.Length > 0 ? subCode : code?.ToString(CultureInfo.InvariantCulture) ?? "响应无效";
            var message = $"CatFee 请求未确认成功（{result}）。";
            if (CatFeeOrder.DefiniteRejection(subCode)) throw new CatFeeRejected(message);
            throw new RentalIssue(message);
        }
        if (!root.TryGetProperty("data", out var data)) throw new RentalIssue("CatFee 未返回报价或订单数据。");
        return data;
    }

    internal static string Signature(string secret, string timestamp, string method, string path)
    {
        var key = Encoding.UTF8.GetBytes(secret);
        try { return Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(timestamp + method + path))); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static string ResourceQuery(int energy) => "quantity=" + energy.ToString(CultureInfo.InvariantCulture) + "&duration=1h";

    private static long? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var number) && number >= 0 ? number : null;

    private static string Code(JsonElement element, string name)
    {
        var candidate = element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return candidate is { Length: > 0 and <= 128 } && candidate.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? candidate : "";
    }
}

internal sealed class CatFeeRejected(string message) : Exception(message);

internal sealed record CatFeeOrder(string Id, string ClientOrderId, string Owner, long Energy, string Status, string Confirmation,
    long? PaidSun, long ActivationSun)
{
    internal static bool DefiniteRejection(string status) => status is "PAYMENT_FAIL" or "INSUFFICIENT_BALANCE" or "ADDRESS_NOT_ACTIVATED"
        or "INVALID_ADDRESS" or "QUANTITY_TOO_HIGH" or "QUANTITY_TOO_LOW";
    internal bool Failed => DefiniteRejection(Status) || Status == "REFUND_SUCCESS" || Confirmation == "DELEGATION_CONFIRMED_FAIL";
    internal bool ClearedWithoutCharge => Status == "REFUND_SUCCESS" ||
        (DefiniteRejection(Status) && PaidSun is null or 0);
    internal bool Confirmed => Status == "DELEGATE_SUCCESS" && Confirmation == "DELEGATION_CONFIRMED";
}
