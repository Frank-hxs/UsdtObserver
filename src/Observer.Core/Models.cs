using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Observer.Core;

public enum Chain { Ethereum, Bsc, Tron }
public sealed record NodeConnection(Chain Chain, string Endpoint, string ApiKey, long LastHead = 0, long CheckedUtc = 0,
    int RequestsPerSecond = 5, int PollSeconds = 10, int IndexLagSeconds = 30, int OverlapSeconds = 120)
{
    public int? DailyWarningBudget { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int EffectiveDailyWarningBudget => DailyWarningBudget ?? (Chain == Chain.Tron
        && Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri)
        && uri.Host.Equals("api.trongrid.io", StringComparison.OrdinalIgnoreCase) ? 100000 : 0);
}
public sealed record MonitorConfig(string Id, string Label, Chain Chain, string Endpoint, string Contract,
    string Address, int Decimals, long StartBlock, int Confirmations = 20, int SilenceSeconds = 300,
    bool Enabled = true, string ApiKey = "");
public sealed record Transfer(string Key, string MonitorId, long Height, string BlockHash, string TxHash,
    int Ordinal, string From, string To, string RawAmount, long TimeUtc, int TxIndex = -1)
{
    public string DisplayAmount(int decimals) => Amount.Format(RawAmount, decimals);
}
public sealed record BlockBatch(long Height, string Hash, string ParentHash, long TimeUtc, IReadOnlyList<Transfer> Events);
public sealed record BlockHeader(long Height, string Hash, string ParentHash, long TimeUtc);
public sealed record StoredBlock(long Height, string Hash, string ParentHash, long TimeUtc, long AnchorUtc);
public sealed record NoticeRow(long Id, string Monitor, string Kind, string State, string Message, long CoveredHeight, string Time);
public sealed record MonitorSnapshot(string Id, string Label, string Network, string Address, string State,
    long Cursor, long Head, string Detail, string Silence, string Coverage = "等待首次完成", string RecentCoverage = "尚未近期查询");
public sealed record EventRow(long Id, string Network, string Time, string From, string To, string Amount, string Hash);
public sealed record EventPage(IReadOnlyList<EventRow> Rows, long Revision, bool CursorInvalidated);
public sealed record PathRow(string A, string B, string C, string FirstHash, string SecondHash);
public sealed record RiskRow(string Reference, string Observed, int Suffix, string Explanation,
    long Id = 0, string Level = "信息", string State = "有效", string Evidence = "");
public sealed record ScanPosition(long Height, string Hash, long TimeUtc, long AnchorUtc);

public static class Amount
{
    public static BigInteger Parse(string raw)
    {
        if (raw.Length is 0 or > 78 || raw.Any(c => c is < '0' or > '9')) throw new FormatException("金额不是有效非负整数");
        var value = BigInteger.Parse(raw, CultureInfo.InvariantCulture);
        if (value >= BigInteger.Pow(2, 256)) throw new FormatException("金额超出 uint256");
        return value;
    }
    public static string Format(string raw, int decimals)
    {
        if (decimals is < 0 or > 36) throw new ArgumentOutOfRangeException(nameof(decimals));
        var s = Parse(raw).ToString(CultureInfo.InvariantCulture).PadLeft(decimals + 1, '0');
        return decimals == 0 ? s : (s[..^decimals] + "." + s[^decimals..]).TrimEnd('0').TrimEnd('.');
    }
}
public static partial class AddressRules
{
    [GeneratedRegex("^0x[0-9a-fA-F]{40}$")] private static partial Regex EvmPattern();
    public static string Evm(string address) => EvmPattern().IsMatch(address.Trim())
        ? address.Trim().ToLowerInvariant() : throw new FormatException("EVM 地址应为 0x 加 40 位十六进制字符");
    public static int CommonSuffix(string a, string b)
    {
        if (a == b) return 0;
        var n = 0;
        while (n < Math.Min(a.Length, b.Length) && a[^(n + 1)] == b[^(n + 1)]) n++;
        return n;
    }
}
public static class SilenceRule
{
    public static bool IsEligible(long anchorUtc, long coveredUtc, int seconds, bool healthy) =>
        healthy && anchorUtc > 0 && coveredUtc >= checked(anchorUtc + seconds * 1000L);
}
public interface IChainReader
{
    Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token);
    Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token);
    Task<BlockHeader> ReadFreshHeaderAsync(MonitorConfig config, long height, CancellationToken token) => ReadHeaderAsync(config, height, token);
    async Task<BlockHeader> ReadHeaderAsync(MonitorConfig config, long height, CancellationToken token)
    {
        var block = await ReadBlockAsync(config, height, token);
        return new(block.Height, block.Hash, block.ParentHash, block.TimeUtc);
    }
}
