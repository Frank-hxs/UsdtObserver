using System.Globalization;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record DirectPaymentLimits(decimal SingleUsdt, decimal DailyUsdt, long EnergyCapSun, long UtcDayStart, long HistoricalSpentSun)
{
    public void Validate(DirectPayment payment)
    {
        if (payment.AmountSun / 1_000_000m > SingleUsdt) throw new FormatException($"金额超过已设置的单笔上限 {SingleUsdt:0.######} USDT。");
        if (payment.FeeLimitSun > EnergyCapSun) throw new FormatException($"能量费上限超过设置中的 {UsdtAmount.SunText(EnergyCapSun)} TRX。");
    }
}

public sealed class DirectPayment
{
    private DirectPayment(string owner, string recipient, long amount, long feeLimit)
    {
        Owner = owner;
        Recipient = recipient;
        AmountSun = amount;
        FeeLimitSun = feeLimit;
    }

    public Guid RequestId { get; } = Guid.NewGuid();
    public string Owner { get; }
    public string Recipient { get; }
    public long AmountSun { get; }
    public long FeeLimitSun { get; }
    public string AmountText => UsdtAmount.SunText(AmountSun);
    public string FeeText => UsdtAmount.SunText(FeeLimitSun);

    public static DirectPayment Review(string owner, string recipient, string amount, string feeLimit)
    {
        _ = TronAddress.ToHex(owner);
        recipient = recipient.Trim();
        _ = TronAddress.ToHex(recipient);
        var fee = Units(feeLimit, "能量费上限");
        if (fee > 15_000_000_000L) throw new FormatException("能量费上限不能超过 15,000 TRX");
        return new(owner, recipient, Units(amount, "转账金额"), fee);
    }

    /// <summary>以最小单位直接构造（金额与费用须为正数）。供两跳执行器复用同一交易模型。</summary>
    public static DirectPayment FromSun(string owner, string recipient, long amountSun, long feeLimitSun)
    {
        _ = TronAddress.ToHex(owner);
        _ = TronAddress.ToHex(recipient);
        if (amountSun <= 0) throw new ArgumentOutOfRangeException(nameof(amountSun));
        if (feeLimitSun is <= 0 or > 15_000_000_000L) throw new ArgumentOutOfRangeException(nameof(feeLimitSun));
        return new(owner, recipient, amountSun, feeLimitSun);
    }

    private static long Units(string text, string field)
    {
        var parts = text.Trim().Split('.');
        if (parts.Length is 1 or 2 && parts[0].Length > 0 && (parts.Length == 1 || parts[1].Length is > 0 and <= 6) &&
            parts.All(part => part.All(char.IsAsciiDigit)) &&
            long.TryParse(parts[0] + (parts.Length == 1 ? "" : parts[1]).PadRight(6, '0'),
                NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0) return value;
        throw new FormatException(field + "须为正数，最多支持 6 位小数，请勿使用逗号或科学计数法");
    }
}

public enum DirectPaymentState { AwaitingResult, Submitted, NodeRejected, Confirmed, ExecutionFailed }
public enum DirectReceiptFilter { All, Received, NotReceived, AwaitingConfirmation }

public sealed record DirectPaymentRecord(long Id, string RequestId, long CreatedUtc, string Owner, string Recipient,
    long AmountSun, long FeeLimitSun, string Hash, DirectPaymentState State, string Detail)
{
    public string TimeText => DateTimeOffset.FromUnixTimeMilliseconds(CreatedUtc).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    public string AmountText => UsdtAmount.SunText(AmountSun);
    public string ReceiptStatusText => State switch
    {
        DirectPaymentState.Confirmed => "已收到",
        DirectPaymentState.ExecutionFailed => "未收到 · 链上失败",
        DirectPaymentState.NodeRejected => "未收到 · 节点拒绝",
        _ => "尚未确认到账"
    };
    public string FeeText => UsdtAmount.SunText(FeeLimitSun);
    public string StatusText => State switch
    {
        DirectPaymentState.Submitted => "节点已接收，待确认",
        DirectPaymentState.NodeRejected => "节点已拒绝",
        DirectPaymentState.Confirmed => "链上已确认",
        DirectPaymentState.ExecutionFailed => "链上执行失败",
        _ => "提交结果待查"
    };
    public bool CanCheckReceipt => State is DirectPaymentState.AwaitingResult or DirectPaymentState.Submitted;
    public bool CanReadReceipt => CanCheckReceipt || State is DirectPaymentState.Confirmed or DirectPaymentState.ExecutionFailed;
}

internal sealed record SignedDirectPayment(string Hash, string TransactionHex)
{
    public override string ToString() => Hash;
}
