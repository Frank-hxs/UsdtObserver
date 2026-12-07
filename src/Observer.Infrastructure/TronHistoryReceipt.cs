using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>Public evidence from a solidified transaction and its matching receipt. Money fields are in sun.</summary>
public sealed record TronHistoryReceipt(string Hash, string Owner, string Recipient, string Asset, long AmountSun,
    bool Transferred, string Result, long? FeeSun, long? EnergyFeeSun, long? BandwidthFeeSun,
    long? BandwidthPoints, long? EnergyUsed);

public sealed class TronHistoryReceiptReader(Func<NodeConnection?> connection, ReadOnlyRequestDispatcher requests)
{
    public static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    public async Task<TronHistoryReceipt?> ReadAsync(string hash, CancellationToken token)
    {
        if (!IsHash(hash)) throw new InvalidDataException("台账中的交易哈希格式无效。");
        var node = await Task.Run(connection, token).ConfigureAwait(false);
        if (node?.Chain != Chain.Tron || !Uri.TryCreate(node.Endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http"))
            throw new InvalidOperationException("请在节点设置中配置 TRON 查询节点。");

        async Task<JsonElement> QueryAsync(string route)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(uri.AbsoluteUri.TrimEnd('/') + "/"), route))
                { Content = JsonContent.Create(new { value = hash }) };
            if (!string.IsNullOrEmpty(node.ApiKey)) request.Headers.Add("TRON-PRO-API-KEY", node.ApiKey);
            return await requests.SendAsync(request, token, TimeSpan.FromSeconds(2), node.RequestsPerSecond,
                dailyWarningBudget: node.EffectiveDailyWarningBudget).ConfigureAwait(false);
        }

        var info = await QueryAsync("walletsolidity/gettransactioninfobyid").ConfigureAwait(false);
        if (info.ValueKind == JsonValueKind.Object && !info.EnumerateObject().Any()) return null;
        if (!SameHash(info, "id", hash) || Number(info, "blockNumber") is not > 0)
            throw new InvalidDataException("节点未返回与台账哈希一致的固化回执。");
        var transaction = await QueryAsync("walletsolidity/gettransactionbyid").ConfigureAwait(false);
        return Parse(hash, transaction, info);
    }

    internal static TronHistoryReceipt Parse(string hash, JsonElement transaction, JsonElement info)
    {
        if (!IsHash(hash) || !SameHash(transaction, "txID", hash) || !SameHash(info, "id", hash)
            || Number(info, "blockNumber") is not > 0 || !info.TryGetProperty("receipt", out var receipt)
            || receipt.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("原交易与固化回执无法核对。");
        if (!transaction.TryGetProperty("raw_data", out var raw) || raw.ValueKind != JsonValueKind.Object
            || !raw.TryGetProperty("contract", out var contracts) || contracts.ValueKind != JsonValueKind.Array
            || contracts.GetArrayLength() != 1)
            throw new InvalidDataException("原交易缺少可核对的转账指令。");
        var contract = contracts[0];
        var value = contract.GetProperty("parameter").GetProperty("value");
        var owner = Address(Text(value, "owner_address"));
        string recipient, asset;
        long amount;
        switch (Text(contract, "type"))
        {
            case "TransferContract":
                asset = "TRX";
                recipient = Address(Text(value, "to_address"));
                amount = Number(value, "amount") ?? throw new InvalidDataException("原交易未列出 TRX 金额。");
                break;
            case "TriggerSmartContract" when Address(Text(value, "contract_address")) == MainWalletAsset.TronUsdt:
                asset = "USDT";
                var data = Text(value, "data");
                if (data.Length != 136 || !data.StartsWith("a9059cbb", StringComparison.OrdinalIgnoreCase)
                    || data.Substring(8, 24) != new string('0', 24) || !data.All(Uri.IsHexDigit)
                    || !long.TryParse(data.AsSpan(72), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out amount)
                    || amount < 0)
                    throw new InvalidDataException("原交易不是可核对金额的 USDT 转账。");
                recipient = Address("41" + data.Substring(32, 40));
                break;
            default:
                throw new InvalidDataException("原交易不是本账单支持的 TRX 或 USDT 转账。");
        }

        var vm = Text(receipt, "result");
        var ret = transaction.TryGetProperty("ret", out var results) && results.ValueKind == JsonValueKind.Array
            && results.GetArrayLength() == 1 ? Text(results[0], "contractRet") : "";
        bool failed = Text(info, "result") == "FAILED" || vm is not ("" or "SUCCESS") || ret is not ("" or "SUCCESS");
        bool transferred = !failed && ret == "SUCCESS";
        if (asset == "USDT" && !failed)
        {
            var record = new DirectPaymentRecord(0, "", 0, owner, recipient, amount, 0, hash, DirectPaymentState.AwaitingResult, "");
            transferred = DirectPaymentService.InterpretReceipt(info, record).Item1 == DirectPaymentState.Confirmed;
        }
        var failureCode = vm is not ("" or "SUCCESS") ? vm : ret is not ("" or "SUCCESS") ? ret : "FAILED";
        var result = failed ? $"链上失败（{failureCode}）" : transferred ? "已确认转出" : "固化回执未证实转出";
        return new(hash.ToLowerInvariant(), owner, recipient, asset, amount, transferred, result, Number(info, "fee"),
            Number(receipt, "energy_fee"), Number(receipt, "net_fee"), Number(receipt, "net_usage"),
            Number(receipt, "energy_usage_total"));
    }

    private static bool SameHash(JsonElement root, string name, string hash) =>
        string.Equals(Text(root, name), hash, StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()! : "";

    private static string Address(string hex)
    {
        if (hex.Length != 42 || !hex.StartsWith("41", StringComparison.Ordinal) || !hex.All(Uri.IsHexDigit))
            throw new InvalidDataException("原交易中的 TRON 地址格式无效。");
        return TronAddress.FromHex(hex);
    }

    private static long? Number(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var field)) return null;
        if (long.TryParse(field.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return n;
        throw new InvalidDataException("节点返回的账单数值无效。");
    }
}
