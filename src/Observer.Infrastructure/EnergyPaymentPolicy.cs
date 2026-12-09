namespace Observer.Infrastructure;

public enum EnergyPaymentAction { UseExisting, Rent, Burn }

public sealed record EnergyRentalOffer(long UnitEnergy, decimal LotPrice, long Stock, decimal PlatformBalanceTrx,
    decimal PlatformBalanceUsdt = 0m);
public sealed record EnergyRentalOutcome(bool Delegated, int Lots, long Energy, decimal PaidTrx, string OrderId, string Detail);

public class RentalBillingHoldException(string message) : InvalidOperationException(message);

/// <summary>平台已有未到期的能量委托（同址不允许重复下单），且链上可用能量不足本次需要。</summary>
public sealed class RentalOrderInUseException(string message, string orderId, long? availableEnergy)
    : RentalBillingHoldException(message)
{
    public string OrderId { get; } = orderId;
    public long? AvailableEnergy { get; } = availableEnergy;
}
public sealed class RentalQuoteChangedException(string message) : RentalBillingHoldException(message);

/// <summary>一跳的能量付费决策：现有能量够用不租；缺口按「租金 vs 燃烧费」取更省的一侧。</summary>
public sealed record EnergyPaymentDecision(EnergyPaymentAction Action, long NeededEnergy, long AvailableEnergy,
    int Lots, long RentEnergy, decimal RentTrx, decimal BurnTrx, string Reason)
{
    public bool RequiresCostReview { get; private init; }

    public EnergyPaymentDecision ReviewRentalCosts(decimal? energyFee, decimal? bandwidthFee)
    {
        if (Action != EnergyPaymentAction.Rent) return this;
        if (energyFee is not >= 0 || bandwidthFee is not >= 0)
            return this with { RequiresCostReview = true, Reason = "网络费估算不完整，暂不能确认租赁总费用。" };
        if (RentTrx <= 0 || RentTrx != decimal.Round(RentTrx, 6) || Lots <= 0 || RentEnergy <= 0 ||
            RentTrx > decimal.MaxValue - bandwidthFee.Value || energyFee.Value > decimal.MaxValue - bandwidthFee.Value)
            return this with { RequiresCostReview = true, Reason = "报价的金额或数量无法核对，已暂停支出。" };

        var rentalTotal = checked(RentTrx + bandwidthFee.Value);
        var directTotal = checked(energyFee.Value + bandwidthFee.Value);
        var detail = $"平台租金 {RentTrx:0.######} TRX（从 CatFee 平台账户扣），主钱包仅付带宽费约 {bandwidthFee:0.######} TRX。直接付网络费约 {directTotal:0.######} TRX。";
        return this with { RequiresCostReview = rentalTotal >= directTotal, Reason = detail };
    }

    public static void CheckApproval(string payer, string? reviewedPayer,
        EnergyPaymentDecision? reviewed, EnergyPaymentDecision? current, string stage = "签名前复核",
        DisbursementRentAllowance? autoRent = null)
    {
        if (current?.RequiresCostReview == true || reviewed?.RequiresCostReview == true)
            throw new RentalQuoteChangedException("本次租赁总费用尚未确认低于直接付费，已暂停支出。");
        var approvedRent = reviewed?.Action == EnergyPaymentAction.Rent;
        var requestedRent = current?.Action == EnergyPaymentAction.Rent;
        // 确认时已授权「执行时能量不足自动补租」：按不超过授权额度的租金直接放行，不再弹回重新确认。
        if (!approvedRent && requestedRent && autoRent is { } allow && payer == reviewedPayer &&
            current is { RentTrx: > 0m } && current.RentTrx <= allow.Trx) return;
        if (!approvedRent && !requestedRent) return;
        if (!approvedRent || !requestedRent || payer != reviewedPayer || current!.RentTrx <= 0 || current.RentTrx > reviewed!.RentTrx)
        {
            // 暂停原因写具体：原确认的付费方式、复核得到的付费方式、哪一项超出授权。
            var changes = new List<string>();
            if (payer != reviewedPayer) changes.Add($"付款地址由 {reviewedPayer ?? "未记录"} 变为 {payer}");
            if (approvedRent != requestedRent)
                changes.Add($"付费方式由「{PlanName(reviewed?.Action)}」改为「{PlanName(current?.Action)}」" + (current?.Action == EnergyPaymentAction.Rent ? $"（租金 {current.RentTrx:0.######} TRX）" : ""));
            if (approvedRent && requestedRent && current!.RentTrx > reviewed!.RentTrx)
                changes.Add($"租金由 {reviewed.RentTrx:0.######} 涨到 {current.RentTrx:0.######} TRX");
            throw new RentalQuoteChangedException(
                stage + "，以下内容超出本次确认范围，已暂停且未新增任何扣款：" +
                (changes.Count > 0 ? string.Join("；", changes) : "付费方案与确认不一致") +
                "。请重新核对报价后重新确认。");
        }
    }

    private static string PlanName(EnergyPaymentAction? action) => action switch
    {
        EnergyPaymentAction.Rent => "租赁能量",
        EnergyPaymentAction.Burn => "直接燃烧 TRX",
        EnergyPaymentAction.UseExisting => "使用已有能量",
        _ => "未知"
    };

    public EnergyRentalOutcome RequireReceipt(string owner, EnergyRentalOutcome? outcome)
    {
        if (outcome is { Delegated: true } && !string.IsNullOrWhiteSpace(outcome.OrderId) && outcome.Lots == Lots &&
            outcome.PaidTrx is > 0 && outcome.PaidTrx <= RentTrx && outcome.Energy == RentEnergy)
            return outcome;
        var order = string.IsNullOrEmpty(outcome?.OrderId) ? "" : $" 订单号 {outcome.OrderId}。";
        throw new RentalBillingHoldException($"租赁待核对，已暂停支出。{outcome?.Detail}{order} 请在设置中核对地址 {owner} 的租赁订单。");
    }

    /// <summary>能量缺口为零：直接用现有能量，不产生额外费用。</summary>
    public static EnergyPaymentDecision UseExisting(long used, long available) =>
        new(EnergyPaymentAction.UseExisting, 0, available, 0, 0, 0m, 0m, $"现有能量 {available:N0} ≥ 需要 {used:N0}，无需租赁");

    /// <summary>不租（燃烧更省、库存不足、平台余额不足或报价不可用）。</summary>
    public static EnergyPaymentDecision Burn(long needed, long available, decimal burnTrx, string reason) =>
        new(EnergyPaymentAction.Burn, needed, available, 0, 0, 0m, burnTrx, reason);

    /// <summary>
    /// 比较「补足缺口能量的租金」与「缺口直接燃烧的 TRX」：
    /// 租金 = 向上取整(缺口 ÷ 每份能量) × 份价；租金更便宜才租。库存或平台余额不足时退回燃烧。
    /// 平台余额按「TRX 余额 + USDT 余额 × 保守汇率」计算：平台默认先扣 TRX，TRX 不足时按实时汇率扣 USDT。
    /// </summary>
    public static EnergyPaymentDecision Evaluate(long energyUsed, long availableEnergy, decimal burnTrx,
        long unitEnergy, decimal lotPrice, decimal platformBalanceTrx, long stock) =>
        Evaluate(energyUsed, availableEnergy, burnTrx, unitEnergy, lotPrice, platformBalanceTrx, platformBalanceUsdt: 0m, stock);

    /// <summary>USDT 余额按保守汇率折算成可支付的 TRX（宁可低估：真不够时平台会拒绝，不会多扣）。</summary>
    internal const decimal UsdtAsTrxRate = 3.0m;

    public static EnergyPaymentDecision Evaluate(long energyUsed, long availableEnergy, decimal burnTrx,
        long unitEnergy, decimal lotPrice, decimal platformBalanceTrx, decimal platformBalanceUsdt, long stock)
    {
        var needed = Math.Max(0, energyUsed - availableEnergy);
        if (needed <= 0) return UseExisting(energyUsed, availableEnergy);
        if (unitEnergy <= 0 || lotPrice <= 0) return Burn(needed, availableEnergy, burnTrx, "租赁报价无效，按燃烧处理");
        var lots = checked((int)((needed - 1) / unitEnergy + 1));
        var rentEnergy = checked(lots * unitEnergy);
        var rentTrx = checked(lots * lotPrice);
        if (stock < rentEnergy) return Burn(needed, availableEnergy, burnTrx, $"租赁库存不足（需 {rentEnergy:N0}，剩 {stock:N0}），按燃烧处理");
        var payable = platformBalanceTrx + Math.Max(0m, platformBalanceUsdt) * UsdtAsTrxRate;
        if (payable < rentTrx)
            return Burn(needed, availableEnergy, burnTrx,
                $"平台余额不足（租金 {rentTrx:0.######}，TRX 余额 {platformBalanceTrx:0.######}，USDT 余额 {platformBalanceUsdt:0.######}），按燃烧处理");
        if (rentTrx < burnTrx)
            return new(EnergyPaymentAction.Rent, needed, availableEnergy, lots, rentEnergy, rentTrx, burnTrx,
                $"租金 {rentTrx:0.######} TRX 低于燃烧 {burnTrx:0.######} TRX，自动租赁 {rentEnergy:N0} 能量");
        return Burn(needed, availableEnergy, burnTrx, $"燃烧 {burnTrx:0.######} TRX 低于租金 {rentTrx:0.######} TRX，不租赁");
    }
}
