using System.Globalization;
using System.Net.Http.Json;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed class ChainReader(HttpClient http, ReadOnlyRequestDispatcher? dispatcher = null,
    Func<Chain, NodeConnection?>? connections = null) : IChainReader
{
    private const string Topic = "0xddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
    private sealed record SolidTip(string Source, long Version, long Received, BlockHeader Header);
    private SolidTip? _solidTip;
    private (int Rate, int? Budget) Policy(MonitorConfig config)
    {
        var node = connections?.Invoke(config.Chain);
        var value = node?.RequestsPerSecond ?? 5;
        return (config.Chain == Chain.Tron && config.ApiKey.Length == 0 ? 1 : value, node?.EffectiveDailyWarningBudget);
    }
    private static long HexLong(string s) => long.Parse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    private async Task<JsonElement> Rpc(MonitorConfig c, string method, object[] args, CancellationToken ct)
    {
        if (method is not ("eth_chainId" or "eth_blockNumber" or "eth_getBlockByNumber" or "eth_getLogs"))
            throw new InvalidOperationException("只允许公开只读 RPC");
        using var request = new HttpRequestMessage(HttpMethod.Post, c.Endpoint) { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = args }) };
        var policy = Policy(c);
        var root = dispatcher == null ? await SendReadOnlyAsync(request, ct) : await dispatcher.SendAsync(request, ct,
            method == "eth_chainId" ? TimeSpan.FromMinutes(5) : null, policy.Rate, dailyWarningBudget: policy.Budget);
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("RPC 响应结构错误");
        if (root.TryGetProperty("error", out _)) throw new IOException("RPC 返回错误；扫描进度未推进");
        if (!root.TryGetProperty("result", out var result)) throw new InvalidDataException("RPC 缺少结果；范围未记完整");
        return result.Clone();
    }
    private async Task<JsonElement> TronPost(MonitorConfig c, string route, object body, CancellationToken ct, bool noCache = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(c.Endpoint.TrimEnd('/') + "/"), route)) { Content = JsonContent.Create(body) };
        if (c.ApiKey.Length > 0) request.Headers.Add("TRON-PRO-API-KEY", c.ApiKey);
        var cache = route == "wallet/getblock" && JsonSerializer.Serialize(body).Contains("\"id_or_num\":\"0\"", StringComparison.Ordinal)
            ? TimeSpan.FromMinutes(5) : route is "walletsolidity/getblock" or "walletsolidity/getnowblock" ? TimeSpan.FromSeconds(3) : TimeSpan.Zero;
        var policy = Policy(c);
        var root = dispatcher == null ? await SendReadOnlyAsync(request, ct) : await dispatcher.SendAsync(request, ct, cache, policy.Rate, forceFresh: noCache, dailyWarningBudget: policy.Budget);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Error", out _)) throw new InvalidDataException("TRON 返回应用级错误；范围未记完整");
        return root;
    }
    private async Task<JsonElement> SendReadOnlyAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(http.Timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromSeconds(15) : http.Timeout);
        var ct = timeout.Token;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var header = response.Headers.RetryAfter;
            var retry = header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
            throw new SourceRequestException(response.StatusCode, retry);
        }
        const int limit = 32 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("接口响应超过 32MB 上限");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream(); var chunk = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) != 0)
        {
            if (buffer.Length + read > limit) throw new InvalidDataException("接口响应超过 32MB 上限");
            buffer.Write(chunk, 0, read);
        }
        using var doc = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length)));
        return doc.RootElement.Clone();
    }
    public async Task<long> GetHeadAsync(MonitorConfig c, CancellationToken ct)
    {
        if (c.Chain == Chain.Tron)
        {
            var genesis = await TronPost(c, "wallet/getblock", new { id_or_num = "0", detail = false }, ct);
            if (!genesis.GetProperty("blockID").GetString()!.Equals("00000000000000001ebf88508a03865c71d452e25f4d51194196a1d22b6653dc", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("TRON 主网创世区块指纹未通过核验");
            var version = dispatcher?.CacheVersion;
            var block = await TronPost(c, "walletsolidity/getblock", new { detail = false }, ct);
            var raw = block.GetProperty("block_header").GetProperty("raw_data");
            var height = raw.GetProperty("number").GetInt64();
            if (version.HasValue && block.TryGetProperty("blockID", out var hash) && hash.ValueKind == JsonValueKind.String
                && raw.TryGetProperty("parentHash", out var parent) && parent.ValueKind == JsonValueKind.String
                && raw.TryGetProperty("timestamp", out var time) && time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var timestamp))
            {
                var header = new BlockHeader(height, hash.GetString()!, parent.GetString()!, timestamp);
                Volatile.Write(ref _solidTip, new(ObserverStore.ConnectionStamp(c), version.Value, Environment.TickCount64, header));
            }
            return height;
        }
        var chain = HexLong((await Rpc(c, "eth_chainId", [], ct)).GetString()!);
        if (chain != (c.Chain == Chain.Ethereum ? 1 : 56)) throw new InvalidDataException("RPC 网络与所选网络不一致");
        return HexLong((await Rpc(c, "eth_blockNumber", [], ct)).GetString()!);
    }
    public async Task<BlockBatch> ReadBlockAsync(MonitorConfig c, long height, CancellationToken ct)
    {
        return c.Chain == Chain.Tron ? await ReadTron(c, height, ct) : await ReadEvm(c, height, ct);
    }
    public async Task<BlockHeader> ReadHeaderAsync(MonitorConfig c, long height, CancellationToken ct)
    {
        if (c.Chain == Chain.Tron)
        {
            ct.ThrowIfCancellationRequested();
            var tip = Volatile.Read(ref _solidTip);
            if (tip != null && tip.Version == dispatcher?.CacheVersion && tip.Header.Height == height
                && Environment.TickCount64 - tip.Received < 3000 && tip.Source == ObserverStore.ConnectionStamp(c))
                return tip.Header;
            return await ReadTronHeaderAsync(c, height, ct, fresh: false);
        }
        var hex = "0x" + height.ToString("x", CultureInfo.InvariantCulture);
        var header = await Rpc(c, "eth_getBlockByNumber", [hex, false], ct);
        if (HexLong(header.GetProperty("number").GetString()!) != height) throw new InvalidDataException("区块高度不匹配");
        return new(height, header.GetProperty("hash").GetString()!, header.GetProperty("parentHash").GetString()!, HexLong(header.GetProperty("timestamp").GetString()!) * 1000);
    }
    public Task<BlockHeader> ReadFreshHeaderAsync(MonitorConfig c, long height, CancellationToken ct) =>
        c.Chain == Chain.Tron ? ReadTronHeaderAsync(c, height, ct, fresh: true) : ReadHeaderAsync(c, height, ct);

    private async Task<BlockHeader> ReadTronHeaderAsync(MonitorConfig c, long height, CancellationToken ct, bool fresh)
    {
        var block = await TronPost(c, "walletsolidity/getblock", new { id_or_num = height.ToString(CultureInfo.InvariantCulture), detail = false }, ct, fresh);
        var raw = block.GetProperty("block_header").GetProperty("raw_data");
        if (raw.GetProperty("number").GetInt64() != height) throw new InvalidDataException("区块高度不匹配");
        return new(height, block.GetProperty("blockID").GetString()!, raw.GetProperty("parentHash").GetString()!, raw.GetProperty("timestamp").GetInt64());
    }
    private async Task<BlockBatch> ReadEvm(MonitorConfig c, long height, CancellationToken ct)
    {
        var hex = "0x" + height.ToString("x", CultureInfo.InvariantCulture);
        var block = await Rpc(c, "eth_getBlockByNumber", [hex, false], ct);
        var hash = block.GetProperty("hash").GetString()!;
        var parent = block.GetProperty("parentHash").GetString()!;
        var time = HexLong(block.GetProperty("timestamp").GetString()!) * 1000;
        var logs = await Rpc(c, "eth_getLogs", [new { fromBlock = hex, toBlock = hex, address = c.Contract, topics = new[] { Topic } }], ct);
        if (logs.GetArrayLength() > 10000) throw new InvalidDataException("单区块事件超过安全处理上限");
        List<Transfer> events = [];
        foreach (var log in logs.EnumerateArray())
        {
            if (log.GetProperty("blockHash").GetString() != hash || HexLong(log.GetProperty("blockNumber").GetString()!) != height)
                throw new InvalidDataException("区块与事件不一致，等待重新读取");
            if (log.TryGetProperty("removed", out var removed) && removed.GetBoolean()) throw new InvalidDataException("事件已被回滚");
            var topics = log.GetProperty("topics");
            if (topics.GetArrayLength() != 3 || topics[0].GetString() != Topic || !string.Equals(log.GetProperty("address").GetString(), c.Contract, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("事件签名或合约不匹配");
            var from = AddressRules.Evm("0x" + topics[1].GetString()![^40..]);
            var to = AddressRules.Evm("0x" + topics[2].GetString()![^40..]);
            var tx = log.GetProperty("transactionHash").GetString()!;
            var ordinal = checked((int)HexLong(log.GetProperty("logIndex").GetString()!));
            var raw = new BigInteger(Convert.FromHexString(log.GetProperty("data").GetString()![2..]), true, true).ToString(CultureInfo.InvariantCulture);
            Amount.Parse(raw);
            var txIndex = checked((int)HexLong(log.GetProperty("transactionIndex").GetString()!));
            events.Add(new($"{c.Id}:{tx}:{ordinal}", c.Id, height, hash, tx, ordinal, from, to, raw, time, txIndex));
        }
        return new(height, hash, parent, time, events);
    }
    private async Task<BlockBatch> ReadTron(MonitorConfig c, long height, CancellationToken ct)
    {
        var block = await TronPost(c, "walletsolidity/getblockbynum", new { num = height }, ct);
        var header = block.GetProperty("block_header").GetProperty("raw_data");
        if (header.GetProperty("number").GetInt64() != height) throw new InvalidDataException("TRON 区块高度不匹配");
        var time = header.GetProperty("timestamp").GetInt64();
        var hash = block.GetProperty("blockID").GetString()!;
        // Read complete receipt list for a solidified block, rather than an unbounded latest-event feed.
        var receipts = await TronPost(c, "wallet/gettransactioninfobyblocknum", new { num = height }, ct);
        var txCount = block.TryGetProperty("transactions", out var txs) ? txs.GetArrayLength() : 0;
        if (receipts.ValueKind != JsonValueKind.Array || receipts.GetArrayLength() != txCount)
            throw new InvalidDataException("TRON 交易回执不完整；该区块未记为完成");
        var receiptIds = receipts.EnumerateArray().Select(r => r.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal);
        if (receiptIds.Count != txCount || (txCount > 0 && txs.EnumerateArray().Any(t => !receiptIds.Contains(t.GetProperty("txID").GetString()!))))
            throw new InvalidDataException("TRON 回执身份集合与区块交易不一致");
        var contractHex = TronAddress.ToHex(c.Contract)[2..];
        var positions = txCount == 0 ? new Dictionary<string, int>() : txs.EnumerateArray()
            .Select((t, i) => (Id: t.GetProperty("txID").GetString()!, Index: i)).ToDictionary(t => t.Id, t => t.Index);
        List<Transfer> events = [];
        foreach (var r in receipts.EnumerateArray())
        {
            if (r.GetProperty("blockNumber").GetInt64() != height) throw new InvalidDataException("TRON 回执高度不一致");
            if (!r.TryGetProperty("log", out var logs)) continue;
            if (r.TryGetProperty("receipt", out var receipt) && receipt.TryGetProperty("result", out var result) && result.GetString() != "SUCCESS") continue;
            var ordinal = 0;
            foreach (var log in logs.EnumerateArray())
            {
                var index = ordinal++;
                if (!string.Equals(log.GetProperty("address").GetString(), contractHex, StringComparison.OrdinalIgnoreCase)) continue;
                var topics = log.GetProperty("topics");
                if (topics.GetArrayLength() != 3 || !string.Equals(topics[0].GetString(), Topic[2..], StringComparison.OrdinalIgnoreCase)) continue;
                var from = TronAddress.FromHex("41" + topics[1].GetString()![^40..]);
                var to = TronAddress.FromHex("41" + topics[2].GetString()![^40..]);
                var tx = r.GetProperty("id").GetString()!;
                var raw = new BigInteger(Convert.FromHexString(log.GetProperty("data").GetString()!), true, true).ToString(CultureInfo.InvariantCulture);
                Amount.Parse(raw);
                events.Add(new($"{c.Id}:{tx}:{index}", c.Id, height, hash, tx, index, from, to, raw, time, positions[tx]));
            }
        }
        return new(height, hash, header.GetProperty("parentHash").GetString()!, time, events);
    }
}

public static class TronAddress
{
    private const string Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    public static string ToHex(string address)
    {
        if (address.Length != 34 || address[0] != 'T') throw new FormatException("TRON 主网地址应为 T 开头的 34 位字符");
        BigInteger n = 0;
        foreach (var c in address)
        {
            var i = Alphabet.IndexOf(c);
            if (i < 0) throw new FormatException("TRON 地址含非法字符");
            n = n * 58 + i;
        }
        var bytes = n.ToByteArray(true, true);
        if (bytes.Length != 25 || bytes[0] != 0x41 || !SHA256.HashData(SHA256.HashData(bytes[..21]))[..4].SequenceEqual(bytes[21..]))
            throw new FormatException("TRON 地址校验失败");
        return Convert.ToHexString(bytes[..21]).ToLowerInvariant();
    }
    public static string FromHex(string hex)
    {
        var payload = Convert.FromHexString(hex);
        if (payload.Length != 21 || payload[0] != 0x41) throw new FormatException("TRON 地址长度不正确");
        var checksum = SHA256.HashData(SHA256.HashData(payload));
        var n = new BigInteger(payload.Concat(checksum[..4]).ToArray(), true, true);
        var s = "";
        while (n > 0) { n = BigInteger.DivRem(n, 58, out var rem); s = Alphabet[(int)rem] + s; }
        return s;
    }
}
