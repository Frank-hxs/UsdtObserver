namespace Observer.Infrastructure;

public enum EnergyPaymentAction { UseExisting, Rent, Burn }

public sealed record EnergyRentalOffer(long UnitEnergy, decimal LotPrice, long Stock, decimal PlatformBalanceTrx);
public sealed record EnergyRentalOutcome(bool Delegated, int Lots, long Energy, decimal PaidTrx, string OrderId, string Detail);

public class RentalBillingHoldException(string message) : InvalidOperationException(message);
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
        var detail = $"平台租金 {RentTrx:0.######} TRX，带宽费约 {bandwidthFee:0.######} TRX，合计约 {rentalTotal:0.######} TRX。直接付网络费约 {directTotal:0.######} TRX。";
        return this with { RequiresCostReview = rentalTotal >= directTotal, Reason = detail };
    }

    public static void CheckApproval(string payer, string? reviewedPayer,
        EnergyPaymentDecision? reviewed, EnergyPaymentDecision? current)
    {
        if (current?.RequiresCostReview == true || reviewed?.RequiresCostReview == true)
            throw new RentalQuoteChangedException("本次租赁总费用尚未确认低于直接付费，已暂停支出。");
        var approvedRent = reviewed?.Action == EnergyPaymentAction.Rent;
        var requestedRent = current?.Action == EnergyPaymentAction.Rent;
        if (!approvedRent && !requestedRent) return;
        if (!approvedRent || !requestedRent || payer != reviewedPayer || current!.RentTrx <= 0 || current.RentTrx > reviewed!.RentTrx)
            throw new RentalQuoteChangedException("付款地址、付费方式或租金已超出本次确认范围，已暂停支出。请重新核对报价。");
    }

    public EnergyRentalOutcome RequireReceipt(string owner, EnergyRentalOutcome? outcome)
    {
        if (outcome is { Delegated: true } && !string.IsNullOrWhiteSpace(outcome.OrderId) && outcome.Lots == Lots &&
            outcome.PaidTrx == RentTrx && outcome.Energy == RentEnergy)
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
    /// </summary>
    public static EnergyPaymentDecision Evaluate(long energyUsed, long availableEnergy, decimal burnTrx,
        long unitEnergy, decimal lotPrice, decimal platformBalanceTrx, long stock)
    {
        var needed = Math.Max(0, energyUsed - availableEnergy);
        if (needed <= 0) return UseExisting(energyUsed, availableEnergy);
        if (unitEnergy <= 0 || lotPrice <= 0) return Burn(needed, availableEnergy, burnTrx, "租赁报价无效，按燃烧处理");
        var lots = checked((int)((needed - 1) / unitEnergy + 1));
        var rentEnergy = checked(lots * unitEnergy);
        var rentTrx = checked(lots * lotPrice);
        if (stock < rentEnergy) return Burn(needed, availableEnergy, burnTrx, $"租赁库存不足（需 {rentEnergy:N0}，剩 {stock:N0}），按燃烧处理");
        if (platformBalanceTrx < rentTrx) return Burn(needed, availableEnergy, burnTrx, $"平台余额不足（租金 {rentTrx:0.######}，余额 {platformBalanceTrx:0.######}），按燃烧处理");
        if (rentTrx < burnTrx)
            return new(EnergyPaymentAction.Rent, needed, availableEnergy, lots, rentEnergy, rentTrx, burnTrx,
                $"租金 {rentTrx:0.######} TRX 低于燃烧 {burnTrx:0.######} TRX，自动租赁 {rentEnergy:N0} 能量");
        return Burn(needed, availableEnergy, burnTrx, $"燃烧 {burnTrx:0.######} TRX 低于租金 {rentTrx:0.######} TRX，不租赁");
    }
}
