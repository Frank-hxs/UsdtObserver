using System.Text;
using System.Text.Json;

namespace Observer.Infrastructure;

internal static class ProviderUsage
{
    internal static readonly string[] Categories = ["地址交易页", "交易回执", "余额", "区块", "其他只读"];
    private static readonly string[] ErrorFields = ["Error", "error", "message", "code"];
    internal static bool Exhausted(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        var text = message.ToLowerInvariant().Replace('_',' ').Replace('-',' ');
        bool daily = text.Contains("daily") || text.Contains("per day") || text.Contains("day limit");
        if (!daily && (text.Contains("per second") || text.Contains("per minute") || text.Contains("frequency") || text.Contains("qps"))) return false;
        bool quota = daily || text.Contains("quota") || text.Contains("credit") || text.Contains("额度") || text.Contains("配额");
        return quota && (text.Contains("exceed") || text.Contains("exhaust") || text.Contains("used up")
            || text.Contains("limit reached") || text.Contains("limit has been reached") || text.Contains("quota reached") || text.Contains("reached your")
            || daily && text.Contains("reached") && (text.Contains("limit") || text.Contains("allowance"))
            || text.Contains("insufficient credit") || text.Contains("out of credit")
            || text.Contains("用尽") || text.Contains("耗尽") || text.Contains("不足") || text.Contains("已达上限"));
    }

    internal static bool FrequencyLimited(string message)
    {
        var text = message.Replace('_', ' ').Replace('-', ' ');
        return text.Contains("frequency limit", StringComparison.OrdinalIgnoreCase) || text.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || text.Contains("too many requests", StringComparison.OrdinalIgnoreCase);
    }
    internal static string? ErrorText(JsonElement root, bool frequency = false)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var field in ErrorFields)
            if (root.TryGetProperty(field, out var error))
            {
                if (error.ValueKind == JsonValueKind.String && error.GetString() is { } text && (frequency ? FrequencyLimited(text) : Exhausted(text))) return text;
                if (error.ValueKind == JsonValueKind.Object && ErrorText(error, frequency) is { } nested) return nested;
            }
        return null;
    }

    internal static async Task<(bool Exhausted, bool Frequency, string? Detail)> ReadErrorAsync(HttpContent content, CancellationToken token)
    {
        // Providers also return short plain-text errors. Never retain or log the body.
        await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[8192];
        int used = 0, count;
        while (used < buffer.Length && (count = await stream.ReadAsync(buffer.AsMemory(used), token).ConfigureAwait(false)) > 0)
            used += count;
        try
        {
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, used));
            return (ErrorText(doc.RootElement) != null, ErrorText(doc.RootElement, frequency: true) != null,
                OperationDiagnostics.NodeReplyDetail(doc.RootElement));
        }
        catch (JsonException)
        {
            var text = Encoding.UTF8.GetString(buffer, 0, used);
            return (Exhausted(text), FrequencyLimited(text), used > 0 ? OperationDiagnostics.NodeReason(text) : null);
        }
    }

    internal static string Category(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (path.EndsWith("/transactions/trc20", StringComparison.Ordinal)) return "地址交易页";
        if (path.EndsWith("/gettransactioninfobyid", StringComparison.Ordinal) || path.EndsWith("/gettransactioninfobyblocknum", StringComparison.Ordinal)) return "交易回执";
        if (path.EndsWith("/getaccount", StringComparison.Ordinal) || path.EndsWith("/triggerconstantcontract", StringComparison.Ordinal)) return "余额";
        if (path.Contains("/getblock", StringComparison.Ordinal) || path.EndsWith("/getnowblock", StringComparison.Ordinal)) return "区块";
        return "其他只读";
    }
}
