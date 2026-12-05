using System.Globalization;
using System.Numerics;

namespace Observer.Core;

public enum TransactionField { Any, Sender, Recipient, Hash }
public enum TextMatch { Exact, Prefix }
public enum TransferDirection { All, Incoming, Outgoing }
public sealed record TransactionSearch(string Keyword = "", TransactionField Field = TransactionField.Any,
    TextMatch Match = TextMatch.Prefix, Chain? Network = null, string WatchId = "@active",
    TransferDirection Direction = TransferDirection.All, long? FromUtc = null, long? ToUtcExclusive = null,
    string Minimum = "", string Maximum = "")
{
    public TransactionSearch Validate()
    {
        var result = this with { Keyword = Keyword.Trim(), Minimum = Minimum.Trim(), Maximum = Maximum.Trim() };
        if (!Enum.IsDefined(Field) || !Enum.IsDefined(Match) || !Enum.IsDefined(Direction) || (Network != null && !Enum.IsDefined(Network.Value))) throw new FormatException("筛选选项无效");
        if (result.Keyword.Length > 128 || result.Keyword.Any(c => !char.IsAsciiLetterOrDigit(c))) throw new FormatException("搜索内容只填写地址或交易哈希，不含空格和符号");
        if (result.Keyword.Length > 0 && Match == TextMatch.Prefix && result.Keyword.Length < 4) throw new FormatException("开头匹配至少填写 4 个字符；也可选择完整匹配");
        if (FromUtc < 0 || ToUtcExclusive < 0 || (FromUtc != null && ToUtcExclusive != null && FromUtc >= ToUtcExclusive)) throw new FormatException("开始时间需要早于结束时间");
        if (WatchId.Length > 128) throw new FormatException("任务筛选无效");
        if (WatchId == "" && Direction != TransferDirection.All) throw new FormatException("转入/转出需要选择监控任务或现有任务地址范围");
        if (result.Minimum.Length > 0) DecimalAmount.Bounds(result.Minimum, 36);
        if (result.Maximum.Length > 0) DecimalAmount.Bounds(result.Maximum, 36);
        if (result.Minimum.Length > 0 && result.Maximum.Length > 0 && DecimalAmount.Bounds(result.Minimum, 36).Floor > DecimalAmount.Bounds(result.Maximum, 36).Floor) throw new FormatException("最低金额不能大于最高金额");
        return result;
    }
}
public static class DecimalAmount
{
    public static (BigInteger Floor, BigInteger Ceiling) Bounds(string value, int decimals)
    {
        if (decimals is < 0 or > 36 || value.Length is 0 or > 115) throw new FormatException("金额格式无效");
        var parts = value.Split('.');
        if (parts.Length > 2 || parts[0].Length is 0 or > 78 || parts.Any(p => p.Length == 0 || p.Any(c => c is < '0' or > '9')) || (parts.Length == 2 && parts[1].Length > 36)) throw new FormatException("金额使用非负十进制数字，最多 36 位小数，不使用逗号或科学计数法");
        var fraction = parts.Length == 2 ? parts[1] : "";
        var kept = fraction.PadRight(decimals, '0')[..decimals];
        var floor = BigInteger.Parse(parts[0] + kept, CultureInfo.InvariantCulture);
        return (floor, floor + (fraction.Skip(decimals).Any(c => c != '0') ? 1 : 0));
    }
}
public sealed record TransactionCursor(long TimeUtc, long Id);
public sealed record TransactionRow(long Id, Chain Chain, string Time, long TimeUtc, string From, string To,
    string Amount, string Hash, long Height, string Contract, string WatchLabels, string Direction);
public sealed record TransactionSlice(IReadOnlyList<TransactionRow> Rows, bool HasMore, long SnapshotId, long Revision, bool Reset);
public sealed record TransferAlert(long Id, string WatchId, string Label, string Direction, Chain Chain, string Amount,
    string From, string To, string Hash, string Time, string State, bool Unread, string FirstHash = "", string RootAddress = "", string Kind = "Transfer")
{
    public bool IsPriorityObservation => Kind == "CObservation" && Direction.StartsWith("重点观察", StringComparison.Ordinal);
    public long TimeUtc { get; init; }
    public string Category => Kind == "CObservation" ? "规则观察" : "转账记录";
}
public sealed record NotificationPreferences(bool Desktop = true, bool Sound = true);
