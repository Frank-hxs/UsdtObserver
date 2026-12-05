using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Observer.Desktop;

internal sealed record EnergyOffer(long Unit, decimal Price, long Stock);
internal sealed record PlatformAccount(string Tag, decimal BalanceTrx);
internal sealed record PlatformOrder(string Id, string Owner, long Energy, decimal Price, DateTimeOffset Created,
    DateTimeOffset Expires, RentalStatus Status, string TxId);

internal sealed class Tron4uApi(HttpClient http)
{
    private static readonly Uri Origin = new("https://www.tron4u.com/api/");
    internal static readonly Tron4uApi Live = new(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 512 * 1024 });

    private static RentalIssue BadData() => new("TRON4U 返回的数据无法核对，请刷新订单或报价。");
    private static string Str(JsonElement j, string name) =>
        j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : throw BadData();
    private static long Units(JsonElement j, string name) =>
        j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : throw BadData();
    private static decimal Trx(JsonElement j, string name)
    {
        if (!j.TryGetProperty(name, out var v)) throw BadData();
        var s = v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
        return decimal.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : throw BadData();
    }
    internal static bool ValidOrderId(string id) => id.Length is > 0 and <= 128 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private async Task<JsonElement> ReadAsync(string path, string? key, CancellationToken ct, object? post = null)
    {
        using var request = new HttpRequestMessage(post == null ? HttpMethod.Get : HttpMethod.Post, new Uri(Origin, path));
        if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (post != null) request.Content = JsonContent.Create(post);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new RentalRejected("TRON4U 拒绝访问，请检查 API Key 和接口权限。");
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.PaymentRequired)
            throw new RentalRejected("TRON4U 拒绝本次请求，请检查平台余额、地址和最新报价。");
        if (!response.IsSuccessStatusCode)
            throw new RentalIssue($"TRON4U 返回 HTTP {(int)response.StatusCode}。");
        using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        if (data.RootElement.ValueKind != JsonValueKind.Object) throw BadData();
        return data.RootElement.Clone();
    }

    internal async Task<PlatformAccount> AccountAsync(string key, CancellationToken ct)
    {
        var user = await ReadAsync("user", key, ct).ConfigureAwait(false);
        var email = Str(user, "email").Trim().ToUpperInvariant();
        if (email.Length == 0) throw BadData();
        return new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email))), Trx(user, "balance"));
    }

    internal async Task<EnergyOffer> OfferAsync(CancellationToken ct)
    {
        var j = await ReadAsync("public/info", null, ct).ConfigureAwait(false);
        if (!j.TryGetProperty("price", out var prices)) throw BadData();
        var unit = Units(j, "unit_energy");
        var price = Trx(prices, "hour");
        return unit > 0 && price > 0 ? new(unit, price, Units(j, "energy")) : throw BadData();
    }

    internal async Task<long> AvailableAsync(string payer, CancellationToken ct)
    {
        var j = await ReadAsync("tools/account_resource?address=" + Uri.EscapeDataString(payer), null, ct).ConfigureAwait(false);
        if (Str(j, "address") != payer) throw BadData();
        if (j.GetProperty("activated").ValueKind == JsonValueKind.False) throw new RentalIssue("TRON4U 显示付款主钱包尚未激活。");
        if (j.GetProperty("activated").ValueKind != JsonValueKind.True) throw BadData();
        return Units(j, "energy");
    }

    internal async Task<(string Id, decimal Price, long Energy)> BuyAsync(string payer, long lots, decimal price, string key, CancellationToken ct)
    {
        var j = await ReadAsync("energy", key, ct, new { num = lots, price, address = payer }).ConfigureAwait(false);
        var id = Str(j, "order_id");
        return ValidOrderId(id) ? (id, Trx(j, "price"), Units(j, "energy")) : throw BadData();
    }

    private static PlatformOrder ParseOrder(JsonElement j)
    {
        var status = Str(j, "status") switch
        {
            "pending" => RentalStatus.Pending,
            "active" => j.GetProperty("is_delegated").GetBoolean() ? RentalStatus.Delegated : RentalStatus.Pending,
            "completed" => RentalStatus.Completed,
            "failed" => RentalStatus.Failed,
            _ => throw BadData()
        };
        var id = Str(j, "order_id");
        if (!ValidOrderId(id) || Str(j,"source") != "api") throw BadData();
        var txId = j.GetProperty("delegate_tx_id").GetString() ?? "";
        return new(id, Str(j, "wallet_address"), Units(j, "energy"), Trx(j, "amount"), j.GetProperty("created_at").GetDateTimeOffset(),
            j.GetProperty("expires_at").GetDateTimeOffset(), status, txId);
    }

    internal async Task<PlatformOrder> OrderAsync(string id, string key, CancellationToken ct)
    {
        if (!ValidOrderId(id)) throw new RentalIssue("请填写 TRON4U 的完整订单号。");
        return ParseOrder(await ReadAsync("energy/" + id, key, ct).ConfigureAwait(false));
    }

    internal async Task<(List<PlatformOrder> Orders,bool Complete)> RecentAsync(string owner, string key, CancellationToken ct)
    {
        var orders = new Dictionary<string,PlatformOrder>(StringComparer.Ordinal);
        for (var page = 1; page <= 10; page++)
        {
            var path = $"energy?page={page}&page_size=100&source=api&wallet_address=" + Uri.EscapeDataString(owner);
            var j = await ReadAsync(path, key, ct).ConfigureAwait(false);
            var data = j.GetProperty("data");
            foreach (var entry in data.EnumerateArray())
            {
                var order = ParseOrder(entry);
                if (order.Owner != owner) throw BadData();
                orders[order.Id] = order;
            }
            if (orders.Count == Units(j, "total")) return (orders.Values.ToList(), true);
            if (data.GetArrayLength() < 100) break;
        }
        return (orders.Values.ToList(), false);
    }
}
