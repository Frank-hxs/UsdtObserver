using System.Globalization;
using System.Net.Http.Json;
using System.Numerics;
using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed class TronAddressHistoryReader(ReadOnlyRequestDispatcher requests, IChainReader chain,
    Func<Chain, NodeConnection?> connections) : IAddressHistoryReader
{
    private const string Signature = "ddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
    public async Task<AddressHistoryPage> ReadPageAsync(AddressWindow window, CancellationToken token)
    {
        var c = window.Config;
        if (c.Chain != Chain.Tron) throw new NotSupportedException("该地址接口只用于 TRON");
        TronAddress.ToHex(c.Address); var contractHex = TronAddress.ToHex(c.Contract)[2..];
        var connection = connections(c.Chain);
        var rate = connection?.RequestsPerSecond ?? 5;
        if (c.ApiKey.Length == 0) rate = Math.Min(rate, 1);
        var query = $"v1/accounts/{Uri.EscapeDataString(c.Address)}/transactions/trc20?only_confirmed=true&limit=50&order_by=block_timestamp,{(window.NewestFirst ? "desc" : "asc")}&contract_address={Uri.EscapeDataString(c.Contract)}&min_timestamp={window.FromUtc}&max_timestamp={window.ToUtc}";
        if (window.OutgoingOnly) query += "&only_from=true";
        if (window.Fingerprint != null) query += "&fingerprint=" + Uri.EscapeDataString(window.Fingerprint);
        using var request = Request(c, HttpMethod.Get, query);
        var root = await requests.SendAsync(request, token, requestsPerSecond: rate, dailyWarningBudget: connection?.EffectiveDailyWarningBudget);
        if (!root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() > 50 || !root.TryGetProperty("meta", out var meta))
            throw new InvalidDataException("地址索引响应不完整，不能推进检查点");
        string? next = meta.TryGetProperty("fingerprint", out var fp) ? fp.GetString() : null;
        if (next is { Length: 0 }) next = null;
        if (next?.Length > 4096 || (data.GetArrayLength() == 0 && next != null)) throw new InvalidDataException("分页游标异常");
        if (meta.TryGetProperty("links", out var links) && links.TryGetProperty("next", out var link) && link.ValueKind == JsonValueKind.String && next == null)
            throw new InvalidDataException("下一页缺少游标，不能视为结束");
        if (data.EnumerateArray().Any(r => r.GetProperty("type").GetString() is not ("Transfer" or "Approval"))) throw new InvalidDataException("未知索引记录类型，不能视为完整转账列表");
        var rows = data.EnumerateArray().Where(r => r.GetProperty("type").GetString() == "Transfer").ToArray();
        List<Transfer> events = [];
        Dictionary<long, BlockHeader> headers = [];
        foreach (var group in rows.GroupBy(r => r.GetProperty("transaction_id").GetString()!))
        {
            token.ThrowIfCancellationRequested();
            if (group.Key.Length != 64 || group.Key.Any(ch => !Uri.IsHexDigit(ch))) throw new InvalidDataException("交易哈希异常");
            foreach (var row in group)
            {
                var info = row.GetProperty("token_info");
                if (info.GetProperty("address").GetString() != c.Contract || info.GetProperty("decimals").GetInt32() != c.Decimals) throw new InvalidDataException("索引合约或精度不匹配");
                if (row.GetProperty("from").GetString() != c.Address && row.GetProperty("to").GetString() != c.Address) throw new InvalidDataException("索引返回了其他地址的记录");
                if (window.OutgoingOnly && row.GetProperty("from").GetString() != c.Address) throw new InvalidDataException("出账查询返回了非发送方记录");
                var time = row.GetProperty("block_timestamp").GetInt64();
                if (time < window.FromUtc || time > window.ToUtc) throw new InvalidDataException("索引记录越出固定查询窗");
            }
            using var receiptRequest = Request(c, HttpMethod.Post, "walletsolidity/gettransactioninfobyid", new { value = group.Key });
            var receipt = await requests.SendAsync(receiptRequest, token, TimeSpan.FromMinutes(2), rate, dailyWarningBudget: connection?.EffectiveDailyWarningBudget);
            if (receipt.GetProperty("id").GetString() != group.Key || !receipt.TryGetProperty("receipt", out var execution) || !execution.TryGetProperty("result", out var result) || result.GetString() != "SUCCESS")
                throw new InvalidDataException("交易尚未取得有效固化执行回执");
            var height = receipt.GetProperty("blockNumber").GetInt64(); var timestamp = receipt.GetProperty("blockTimeStamp").GetInt64();
            if (height < c.StartBlock) continue;
            if (height > window.BoundaryHeight || timestamp < window.FromUtc || timestamp > window.ToUtc) throw new InvalidDataException("回执不在确认观察窗内");
            if (!headers.TryGetValue(height, out var header))
                headers[height] = header = await chain.ReadHeaderAsync(c, height, token);
            if (header.TimeUtc != timestamp) throw new InvalidDataException("回执与区块时间不一致");
            var ordinal = 0; List<Transfer> transactionEvents = [];
            foreach (var log in receipt.GetProperty("log").EnumerateArray())
            {
                var index = ordinal++;
                if (!string.Equals(log.GetProperty("address").GetString(), contractHex, StringComparison.OrdinalIgnoreCase)) continue;
                var topics = log.GetProperty("topics");
                if (topics.GetArrayLength() != 3 || !string.Equals(topics[0].GetString(), Signature, StringComparison.OrdinalIgnoreCase)) continue;
                var encodedAmount = log.GetProperty("data").GetString()!;
                if (encodedAmount.Length != 64 || encodedAmount.Any(ch => !Uri.IsHexDigit(ch)) || topics[1].GetString() is not { Length: 64 } || topics[2].GetString() is not { Length: 64 }) throw new InvalidDataException("Transfer 日志编码长度异常");
                var from = TronAddress.FromHex("41" + topics[1].GetString()![^40..]); var to = TronAddress.FromHex("41" + topics[2].GetString()![^40..]);
                if (from != c.Address && to != c.Address) continue;
                if (window.OutgoingOnly && from != c.Address) continue;
                var raw = new BigInteger(Convert.FromHexString(encodedAmount), true, true).ToString(CultureInfo.InvariantCulture); Amount.Parse(raw);
                transactionEvents.Add(new($"{c.Id}:{group.Key}:{index}", c.Id, height, header.Hash, group.Key, index, from, to, raw, timestamp));
            }
            foreach (var row in group)
                if (!transactionEvents.Any(e => e.From == row.GetProperty("from").GetString() && e.To == row.GetProperty("to").GetString() && e.RawAmount == Amount.Parse(row.GetProperty("value").GetString()!).ToString(CultureInfo.InvariantCulture)))
                    throw new InvalidDataException("地址索引记录不能由回执证明");
            events.AddRange(transactionEvents);
        }
        return new(events.DistinctBy(e => e.Key).ToArray(), next, data.GetArrayLength());
    }
    private static HttpRequestMessage Request(MonitorConfig config, HttpMethod method, string route, object? body = null)
    {
        var request = new HttpRequestMessage(method, new Uri(new Uri(config.Endpoint.TrimEnd('/') + "/"), route));
        if (config.ApiKey.Length > 0) request.Headers.Add("TRON-PRO-API-KEY", config.ApiKey);
        if (body != null) request.Content = JsonContent.Create(body);
        return request;
    }
}
