namespace Observer.Infrastructure;

/// <summary>一跳的网络费预览（实际需燃烧部分）。</summary>
public sealed record DisbursementHopPreview(decimal? EnergyTrx, decimal? BandwidthTrx, decimal? TotalTrx, long? EnergyUsed, string Notice)
{
    internal string ReadIssue { get; init; } = "";
    /// <summary>全额链上费用（不扣除已有能量覆盖的部分）：签名时的 fee_limit 必须按它设置，避免能量中途消失时无法用 TRX 补足。</summary>
    public decimal? GrossTotalTrx { get; init; }
    public static DisbursementHopPreview FromFees(DirectPaymentFees? fees) => fees == null
        ? new(null, null, null, null, "本次未取得节点估算")
        : new(fees.EnergyTrx ?? fees.GrossEnergyTrx, fees.BandwidthTrx ?? fees.GrossBandwidthTrx, fees.TotalTrx,
            fees.EnergyUsed, fees.Notice)
        {
            ReadIssue = fees.ReadIssue,
            GrossTotalTrx = fees.GrossEnergyTrx + fees.GrossBandwidthTrx
        };

    public string Summary => TotalTrx is { } total
        ? $"{total:0.######} TRX" + (EnergyUsed is { } energy ? $"（能量 {energy:N0}）" : "")
        : EnergyUsed is { } units ? $"已估算能量 {units:N0}，TRX 费用尚未核实" : "暂未能估算";
}

/// <summary>一跳的能量付费方案（供确认窗口展示）。</summary>
public sealed record DisbursementHopEnergyPlan(string Text, EnergyPaymentDecision? Decision)
{
    public static DisbursementHopEnergyPlan From(EnergyPaymentDecision? decision)
    {
        if (decision == null) return new("能量用量未知，本次未生成租赁方案。", null);
        return decision.Action switch
        {
            EnergyPaymentAction.UseExisting => new(decision.Reason + "。本次平台租金上限 0 TRX。", decision),
            EnergyPaymentAction.Rent => new(decision.Reason + (decision.RequiresCostReview
                ? " 此报价需核对，已暂停支出。" : $" 预计租金 {decision.RentTrx:0.######} TRX，实际扣款由平台下单时确定。"), decision),
            _ => new(decision.Reason + "。本次平台租金上限 0 TRX。", decision)
        };
    }
}

/// <summary>确认时额外授权的自动租赁额度：执行时能量若不够，可按此额度直接下单，不必再次确认。</summary>
public sealed record DisbursementRentAllowance(int Lots, long Energy, decimal Trx)
{
    public override string ToString() => $"{Lots} 份 / {Energy:N0} 能量 / {Trx:0.######} TRX";
}

/// <summary>两跳执行的广播前预检结果。余额与估算为尽力取得，null 表示本次未读到。</summary>
public sealed record DisbursementPreflight(
    string MainAddress, string MatchedAddress, string CAddress, decimal AmountUsdt,
    decimal? MainUsdt, decimal? MainTrx, decimal? MatchedTrx,
    DisbursementHopPreview First, DisbursementHopPreview Second, decimal? FundTrx, string Error,
    DisbursementHopEnergyPlan FirstEnergy, DisbursementHopEnergyPlan SecondEnergy)
{
    public long TaskId { get; init; }
    internal string FirstReserveIssue { get; init; } = "";
    /// <summary>确认时一并授权「执行时能量不足可自动补租」的上限（按本笔全额能量计算）。</summary>
    public DisbursementRentAllowance? FirstAutoRent { get; init; }
    /// <summary>同上，第二笔。</summary>
    public DisbursementRentAllowance? SecondAutoRent { get; init; }
    public string ActivitySummary
    {
        get
        {
            var details = new List<string>();
            if (HasError)
            {
                // 活动日志保留完整原因（含金额数字）；未识别为已知阶段的错误才用兜底文案。
                var stage = OperationDiagnostics.PaymentContext(Error);
                details.Add(stage == "详细说明见任务记录" ? stage : Error);
            }
            if (FirstReserveIssue.Length > 0 && !details.Any(d => d.Contains(FirstReserveIssue, StringComparison.Ordinal)))
                details.Add(FirstReserveIssue);
            if (First.ReadIssue.Length > 0) details.Add("第一笔 · " + First.ReadIssue);
            if (Second.ReadIssue.Length > 0) details.Add("第二笔 · " + Second.ReadIssue);
            return string.Join(" · ", details);
        }
    }
    public IReadOnlyList<string> BalanceReadIssues { get; init; } = [];
    /// <summary>第二跳燃烧路径的补款预留（估算 × 1.5 余量、受费用上限约束、尚未扣除匹配地址现有 TRX）；已租能量时无补款。</summary>
    public decimal? BurnReserveTrx { get; init; }
    /// <summary>匹配地址现有 USDT（未激活按 0；读不到为 null）。</summary>
    public decimal? MatchedUsdt { get; init; }
    /// <summary>匹配地址首次使用准备：是否需要 0.000001 TRX 激活转账。</summary>
    public bool PrepareActivation { get; init; }
    /// <summary>为匹配地址准备的租赁份数（0 = 本次不租）。</summary>
    public int PrepareRentLots { get; init; }
    /// <summary>为匹配地址准备的租赁能量总量。</summary>
    public long PrepareRentEnergy { get; init; }
    /// <summary>为匹配地址准备的租金。</summary>
    public decimal PrepareRentTrx { get; init; }
    /// <summary>首笔多转并留存匹配地址的 USDT（0.01 留存让地址保持非零余额，下次转 U 免双倍能量）。</summary>
    public decimal ReserveUsdt { get; init; }
    public bool HasError => Error.Length > 0;
}
