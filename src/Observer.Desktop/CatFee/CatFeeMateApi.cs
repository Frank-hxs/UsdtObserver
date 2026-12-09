using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace Observer.Desktop;

/// <summary>CatFee 波场伴侣（TRON Mate）基础版：查询地址托管状态并开启「带宽保护」。
/// 文档：GET /v1/mate/open/basic/{address}、PATCH /v1/mate/open/basic/{address}/bandwidth-guarantee?value=true</summary>
internal sealed class CatFeeMateApi(HttpClient http)
{
    internal static readonly CatFeeMateApi Live = new(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 128 * 1024
    });

    private readonly HttpClient _http = http;

    internal sealed record MateStatus(bool? BandwidthGuarantee, string Status, string Message);

    internal async Task<MateStatus> EnsureBandwidthGuaranteeAsync(string address, CatFeeCredentials credentials, CancellationToken ct)
    {
        var queryPath = "/v1/mate/open/basic/" + Uri.EscapeDataString(address);
        var (code, data, message) = await SendAsync(HttpMethod.Get, "/v1/mate/open/basic/" + Uri.EscapeDataString(address), "", credentials, ct).ConfigureAwait(false);
        if (code == 112)
            return new(null, "", "主钱包还没有加入 CatFee 波场伴侣基础版：请到 CatFee 用户中心添加该地址（并确认订阅已生效），程序随后会自动开启带宽保护。");
        if (code != 0)
            return new(null, "", $"CatFee 波场伴侣查询失败（{message}）。");
        var guarantee = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("bandwidth_guarantee", out var g) && g.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? g.GetBoolean() : (bool?)null;
        var status = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String
            ? s.GetString() ?? "" : "";
        if (guarantee == true) return new(true, status, "");
        var (patchCode, _, patchMessage) = await SendAsync(HttpMethod.Patch,
            queryPath + "/bandwidth-guarantee", "value=true", credentials, ct).ConfigureAwait(false);
        if (patchCode != 0)
            return new(guarantee, status, $"CatFee 带宽保护开启失败（{patchMessage}）。");
        return new(true, status, "");
    }

    private async Task<(long Code, JsonElement Data, string Message)> SendAsync(HttpMethod method, string path, string query,
        CatFeeCredentials credentials, CancellationToken ct)
    {
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var signedPath = query.Length > 0 ? path + "?" + query : path;
        using var request = new HttpRequestMessage(method, "https://api.catfee.io" + signedPath);
        if (method != HttpMethod.Get) request.Content = JsonContent.Create(new { });
        request.Headers.Add("CF-ACCESS-KEY", credentials.Key);
        request.Headers.Add("CF-ACCESS-TIMESTAMP", timestamp);
        request.Headers.Add("CF-ACCESS-SIGN", CatFeeApi.Signature(credentials.Secret, timestamp, method.Method, signedPath));
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var hint = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "请检查密钥、IP 白名单和账户权限",
                HttpStatusCode.TooManyRequests => "请求受到平台限流",
                _ => "可到 CatFee 用户中心核对"
            };
            return ((long)response.StatusCode, default, "HTTP " + (int)response.StatusCode + " · " + hint);
        }
        var root = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct).ConfigureAwait(false);
        var code = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var c) && c.TryGetInt64(out var n) ? n : -1;
        var msg = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("msg", out var m) && m.ValueKind == JsonValueKind.String
            ? m.GetString() ?? "" : "";
        var data = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) ? d : default;
        return (code, data, msg.Length > 0 ? msg : "code=" + code.ToString(CultureInfo.InvariantCulture));
    }
}
