using System.Globalization;

namespace Observer.Core;

/// <summary>代付任务生命周期。Paying/FirstPending/SecondPending 均为已广播或执行中的不可回退状态。</summary>
public enum DisbursementState
{
    /// <summary>触发后未在自有地址目录中找到后缀匹配地址。</summary>
    Unmatched,
    /// <summary>匹配完成，等待人工确认。</summary>
    AwaitingConfirmation,
    /// <summary>主钱包 USDT 余额不足。</summary>
    InsufficientFunds,
    /// <summary>主钱包 TRX 不足以支付能量费用上限。</summary>
    FeeShortage,
    /// <summary>执行中（含两跳之间的等待）。</summary>
    Paying,
    /// <summary>第一笔已广播，等待链上确认。</summary>
    FirstPending,
    /// <summary>第二笔已广播，等待确认。</summary>
    SecondPending,
    /// <summary>两笔均完成。</summary>
    Completed,
    /// <summary>执行失败且未广播任何交易（可人工重新确认）。</summary>
    Failed,
    /// <summary>交易已广播但未在期限内确认，需要人工按哈希核实。</summary>
    ManualReview,
    /// <summary>人工取消。</summary>
    Cancelled,
    Observed
}

public enum DisbursementAmountMode
{
    /// <summary>按 C 收到的金额乘以比例计算。</summary>
    FollowC,
    /// <summary>使用固定金额。</summary>
    Fixed
}

public sealed record DisbursementOptions(
    bool Enabled = false,
    int WindowMinutes = 5,
    DisbursementAmountMode AmountMode = DisbursementAmountMode.FollowC,
    int FollowPercent = 100,
    decimal FixedAmount = 1m,
    decimal SingleLimit = 1000m,
    decimal DailyLimit = 10000m,
    /// <summary>每笔转账允许燃烧的 TRX 上限（sun）。</summary>
    long FeeLimitSun = 300_000_000L,
    int ConfirmTimeoutSeconds = 120,
    int PollSeconds = 10,
    /// <summary>执行代付的主钱包地址（须已导入私钥）。</summary>
    string MainWalletAddress = "",
    /// <summary>自动恢复监控的最大重试次数（0 表示关闭自动重试）。</summary>
    int RetryMax = 3,
    /// <summary>自动重试间隔（秒）。</summary>
    int RetrySeconds = 30)
{
    public static DisbursementOptions Validate(DisbursementOptions options)
    {
        if (options.WindowMinutes is < 1 or > 1440) throw new FormatException("静默窗口必须是 1–1440 分钟");
        if (options.FollowPercent is < 1 or > 10000) throw new FormatException("跟随比例必须是 1–10000 的整数百分比");
        if (options.FixedAmount <= 0m || options.FixedAmount >= 1_000_000_000m) throw new FormatException("固定金额必须是大于 0 的数值");
        if (options.SingleLimit <= 0m) throw new FormatException("单笔上限必须大于 0");
        if (options.DailyLimit < options.SingleLimit) throw new FormatException("每日上限不能小于单笔上限");
        if (options.FeeLimitSun is < 0 or > 1_000_000_000L) throw new FormatException("费用上限超出允许范围");
        if (options.ConfirmTimeoutSeconds is < 30 or > 3600) throw new FormatException("确认等待时长必须是 30–3600 秒");
        if (options.RetryMax is < 0 or > 20) throw new FormatException("自动重试次数必须是 0–20");
        if (options.RetrySeconds is < 10 or > 3600) throw new FormatException("自动重试间隔必须是 10–3600 秒");
        if (options.PollSeconds is < 5 or > 3600) throw new FormatException("扫描间隔必须是 5–3600 秒");
        return options;
    }
}

/// <summary>候选自有地址：Suffix 为与 C 从末尾连续相同的位数。</summary>
public sealed record DisbursementCandidate(long Id, string Address, string KeyReference, int Suffix, long RegisteredUtc);

public sealed record TaskWalletCheck(string Address, long StartedUtc)
{
    public string Description => $"{Address}（核验发起于 {DateTimeOffset.FromUnixTimeMilliseconds(StartedUtc).LocalDateTime:yyyy-MM-dd HH:mm:ss}）";
}

public sealed record DisbursementRow(
    long Id, long ObservationId, string WatchLabel, string CAddress, string BAddress,
    decimal ObservedAmount, decimal Amount, DisbursementAmountMode AmountMode,
    DisbursementState State, string Error,
    string MatchedAddress, string KeyReference, int MatchedSuffix, long MatchedRegisteredUtc,
    string FirstHash, string SecondHash,
    long CreatedUtc, long ConfirmedUtc, long FirstBroadcastUtc, long FirstConfirmedUtc,
    long SecondBroadcastUtc, long CompletedUtc, long UpdatedUtc,
    /// <summary>费用补充交易哈希（主钱包 → 匹配地址的 TRX 转账，仅在匹配地址费用不足时发生）。</summary>
    string FeeHash = "",
    /// <summary>第一笔实际广播的金额（sun）。首笔带 0.01 USDT 留存时为「金额 + 0.01」，恢复执行时按此核验回执。</summary>
    long FirstAmountSun = 0,
    /// <summary>本次执行确认使用的付款主钱包地址（钱包变更会让确认失效，这里记录实际付款方）。</summary>
    string MainAddress = "",
    /// <summary>两跳的能量方案与租赁订单摘要（租赁/燃烧、份数、租金、激活与补款），供代付记录对账。</summary>
    string RentNote = "",
    /// <summary>第一笔链上实付 TRX（fee，sun）。</summary>
    long FirstFeeSun = 0,
    /// <summary>第一笔带宽用量（字节）。</summary>
    long FirstNetUsage = 0,
    /// <summary>第二笔链上实付 TRX（fee，sun）。</summary>
    long SecondFeeSun = 0,
    /// <summary>第二笔带宽用量（字节）。</summary>
    long SecondNetUsage = 0,
    /// <summary>第一笔能量用量（能量单位）。</summary>
    long FirstEnergyUsage = 0,
    /// <summary>第二笔能量用量（能量单位）。</summary>
    long SecondEnergyUsage = 0,
    /// <summary>自动恢复监控的重试次数（0 表示没重试过或已成功清空）。</summary>
    int RetryCount = 0,
    /// <summary>下次自动重试时间（UTC 毫秒，0 表示无排期）。</summary>
    long NextRetryUtc = 0,
    /// <summary>最近一次自动重试的错误原因。</summary>
    string RetryError = "")
{
    public TaskWalletCheck? LastWalletCheck { get; init; }
    public string RetryText => RetryCount == 0 ? "—" : RetryCount + "/3";
    public string NextRetryText => NextRetryUtc > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(NextRetryUtc).ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "—";
    public string RetryErrorText => RetryError.Length > 60 ? RetryError[..60] + "…" : RetryError;
    private bool MatchReadFailed => State == DisbursementState.Unmatched && Error.StartsWith("匹配查询未完成", StringComparison.Ordinal);
    private bool RegistrationFailed => State == DisbursementState.Unmatched && Error.StartsWith("任务登记未完成", StringComparison.Ordinal);
    private bool LegacyZero => Error.StartsWith("主钱包 USDT 不足：现有 0，需要 ", StringComparison.Ordinal);
    public string MatchResultText => MatchedAddress.Length > 0 ? MatchedAddress :
        State == DisbursementState.Observed ? "—" : MatchReadFailed ? "查询未完成" : RegistrationFailed ? "登记未完成" : "未匹配";
    public string RecordNote
    {
        get
        {
            if (LegacyZero) return "旧版记录的主钱包余额为 0 USDT。该记录无法区分真实零余额和节点未返回余额。";
            if (MatchReadFailed && Error.EndsWith("MySqlException", StringComparison.Ordinal)) return "MySQL 查询出错，未取得匹配结果。";
            if (Error.StartsWith("USDT 余额未核实", StringComparison.Ordinal))
                return "本次任务的节点查询未能核实 USDT 余额。右上角显示主钱包最近一次独立核实的结果。";
            return Error;
        }
    }
    public string StateText => State switch
    {
        DisbursementState.Unmatched when MatchReadFailed => "查询失败",
        DisbursementState.Unmatched when RegistrationFailed => "登记失败",
        DisbursementState.InsufficientFunds when LegacyZero => "旧余额待核实",
        DisbursementState.Unmatched => "未匹配",
        DisbursementState.AwaitingConfirmation => "待确认",
        DisbursementState.InsufficientFunds => "余额不足",
        DisbursementState.FeeShortage => "费用不足",
        DisbursementState.Paying => "执行中",
        DisbursementState.FirstPending => "第一笔待确认",
        DisbursementState.SecondPending => "第二笔待确认",
        DisbursementState.Completed => "已完成",
        DisbursementState.Failed => "失败",
        DisbursementState.ManualReview => "人工核实",
        DisbursementState.Cancelled => "已取消",
        DisbursementState.Observed => "已观察",
        _ => "未知"
    };
    public string AmountText => Amount.ToString("0.######", CultureInfo.InvariantCulture);
    public string ObservedAmountText => ObservedAmount.ToString("0.######", CultureInfo.InvariantCulture);
    public string CreatedTime => Time(CreatedUtc);
    public string UpdatedTime => UpdatedUtc > 0 ? Time(UpdatedUtc) : "未知";
    public string CompletedTime => CompletedUtc == 0 ? "" : Time(CompletedUtc);
    private static string Time(long utc) => DateTimeOffset.FromUnixTimeMilliseconds(utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
}

public sealed record DisbursementPage(IReadOnlyList<DisbursementRow> Rows, DisbursementState? Filter = null)
{
    public static readonly IReadOnlyList<ChoiceLabel> StateFilters =
    [
        new("全部状态", null), new("已观察", DisbursementState.Observed), new("未匹配 / 查询失败", DisbursementState.Unmatched), new("待确认", DisbursementState.AwaitingConfirmation),
        new("余额不足", DisbursementState.InsufficientFunds), new("费用不足", DisbursementState.FeeShortage),
        new("执行中", DisbursementState.Paying), new("第一笔待确认", DisbursementState.FirstPending),
        new("第二笔待确认", DisbursementState.SecondPending), new("已完成", DisbursementState.Completed),
        new("失败", DisbursementState.Failed), new("人工核实", DisbursementState.ManualReview), new("已取消", DisbursementState.Cancelled)
    ];
}

public sealed record ChoiceLabel(string Label, DisbursementState? Value)
{
    public override string ToString() => Label;
}

/// <summary>USDT 数值与最小单位（6 位小数，sun 级整数）互转；只接受有限范围的正数。</summary>
public static class UsdtAmount
{
    public static decimal Parse(string text)
    {
        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ||
            value <= 0m || value >= 1_000_000_000m || decimal.Round(value, 6) != value)
            throw new FormatException("金额必须是 0 以上、最多 6 位小数的数值");
        return value;
    }

    public static long ToSun(decimal amount) => (long)(amount * 1_000_000m);

    public static decimal FromSun(long sun) => sun / 1_000_000m;

    public static string SunText(long sun) => FromSun(sun).ToString("0.######", CultureInfo.InvariantCulture);
}
