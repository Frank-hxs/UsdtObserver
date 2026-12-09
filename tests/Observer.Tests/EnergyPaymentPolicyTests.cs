using Observer.Infrastructure;

namespace Observer.Tests;

/// <summary>能量付费决策（纯函数）：现有能量够用不租；缺口按租金 vs 燃烧费取更低，库存/余额不足退燃烧。</summary>
public sealed class EnergyPaymentPolicyTests
{
    [Fact]
    public void SameBandwidthFeeOnBothBillsCannotJustifyAnExtraRentalCharge()
    {
        var quote = EnergyPaymentDecision.Evaluate(100, 0, 7m, 100, 6m, 20m, 100).ReviewRentalCosts(5m, 2m);
        Assert.True(quote.RequiresCostReview);
        // 租金从平台账户扣，主钱包只付带宽费；合计不再包含租金。
        Assert.Contains("主钱包仅付带宽费约 2 TRX", quote.Reason);
        Assert.Contains("平台租金 6 TRX", quote.Reason);
        Assert.Contains("直接付网络费约 7 TRX", quote.Reason);
        Assert.Throws<RentalQuoteChangedException>(() => EnergyPaymentDecision.CheckApproval("payer", "payer", quote, quote));
        Assert.True(quote.ReviewRentalCosts(5m, null).RequiresCostReview);
    }

    [Fact]
    public void PlatformChargeNeedsTheReviewedPayerAndMayNotExceedTheConfirmedQuote()
    {
        var shown = EnergyPaymentDecision.Evaluate(100, 0, 12m, 100, 5m, 30m, 100).ReviewRentalCosts(10m, 2m);
        var higher = shown with { RentTrx = 8m };
        Assert.Throws<RentalQuoteChangedException>(() => EnergyPaymentDecision.CheckApproval("payer", "payer", shown, higher));
        Assert.Throws<RentalQuoteChangedException>(() => EnergyPaymentDecision.CheckApproval("other", "payer", shown, shown));
        Assert.Throws<RentalQuoteChangedException>(() => EnergyPaymentDecision.CheckApproval("payer", null, null, shown));
        Assert.Throws<RentalQuoteChangedException>(() => EnergyPaymentDecision.CheckApproval("payer", "payer", shown, null));
        Assert.Throws<RentalQuoteChangedException>(() => EnergyPaymentDecision.CheckApproval("payer", "payer", shown,
            EnergyPaymentDecision.UseExisting(100, 100)));
    }

    [Fact]
    public void MissingOrConflictingReceiptsCannotAuthorizeFurtherSpend()
    {
        var shown = EnergyPaymentDecision.Evaluate(100, 0, 12m, 100, 5m, 30m, 100);
        var pending = new EnergyRentalOutcome(false, 1, 100, 5m, "bill-1", "等待回执");
        Assert.Contains("bill-1", Assert.Throws<RentalBillingHoldException>(() => shown.RequireReceipt("payer", pending)).Message);
        Assert.Throws<RentalBillingHoldException>(() => shown.RequireReceipt("payer", null));
        Assert.Throws<RentalBillingHoldException>(() => shown.RequireReceipt("payer", pending with { Delegated = true, PaidTrx = 8m }));
        Assert.Throws<RentalBillingHoldException>(() => shown.RequireReceipt("payer", pending with { Delegated = true, Energy = 80 }));
        Assert.Throws<RentalBillingHoldException>(() => shown.RequireReceipt("payer", pending with { Delegated = true, Lots = 2 }));
    }

    [Fact]
    public void UsesExistingEnergyWhenEnough()
    {
        var decision = EnergyPaymentDecision.Evaluate(energyUsed: 65_000, availableEnergy: 70_000, burnTrx: 27.3m,
            unitEnergy: 65_000, lotPrice: 10m, platformBalanceTrx: 100m, stock: 130_000);
        Assert.Equal(EnergyPaymentAction.UseExisting, decision.Action);
        Assert.Equal(0, decision.Lots);
    }

    [Fact]
    public void RentsWhenCheaper()
    {
        var decision = EnergyPaymentDecision.Evaluate(energyUsed: 65_000, availableEnergy: 0, burnTrx: 27.3m,
            unitEnergy: 65_000, lotPrice: 10m, platformBalanceTrx: 100m, stock: 130_000);
        Assert.Equal(EnergyPaymentAction.Rent, decision.Action);
        Assert.Equal(1, decision.Lots);
        Assert.Equal(65_000, decision.RentEnergy);
        Assert.Equal(10m, decision.RentTrx);
    }

    [Fact]
    public void BurnsWhenCheaper()
    {
        var decision = EnergyPaymentDecision.Evaluate(energyUsed: 65_000, availableEnergy: 0, burnTrx: 5m,
            unitEnergy: 65_000, lotPrice: 10m, platformBalanceTrx: 100m, stock: 130_000);
        Assert.Equal(EnergyPaymentAction.Burn, decision.Action);
        Assert.Equal(0, decision.Lots);
    }

    [Fact]
    public void RoundsLotsUpToCoverTheGap()
    {
        var decision = EnergyPaymentDecision.Evaluate(energyUsed: 100_000, availableEnergy: 10_000, burnTrx: 40m,
            unitEnergy: 65_000, lotPrice: 10m, platformBalanceTrx: 100m, stock: 130_000);
        Assert.Equal(EnergyPaymentAction.Rent, decision.Action);
        Assert.Equal(2, decision.Lots);
        Assert.Equal(130_000, decision.RentEnergy);
        Assert.Equal(20m, decision.RentTrx);
    }

    [Fact]
    public void PlatformUsdtBalanceCanPayTheRent()
    {
        // 平台默认先扣 TRX，TRX 不足按实时汇率扣 USDT：0.4 TRX + 20 USDT 足够付 1 TRX 租金。
        var decision = EnergyPaymentDecision.Evaluate(energyUsed: 65_000, availableEnergy: 0, burnTrx: 27.3m,
            unitEnergy: 65_000, lotPrice: 1m, platformBalanceTrx: 0.4m, platformBalanceUsdt: 20m, stock: 130_000);
        Assert.Equal(EnergyPaymentAction.Rent, decision.Action);
    }

    [Fact]
    public void TrxOnlyBalanceBelowRentFallsBackToBurn()
    {
        var decision = EnergyPaymentDecision.Evaluate(energyUsed: 65_000, availableEnergy: 0, burnTrx: 27.3m,
            unitEnergy: 65_000, lotPrice: 1m, platformBalanceTrx: 0.4m, stock: 130_000);
        Assert.Equal(EnergyPaymentAction.Burn, decision.Action);
        Assert.Contains("平台余额不足", decision.Reason);
    }

    [Fact]
    public void BurnsWhenPlatformBalanceInsufficient()
    {
        var decision = EnergyPaymentDecision.Evaluate(energyUsed: 65_000, availableEnergy: 0, burnTrx: 27.3m,
            unitEnergy: 65_000, lotPrice: 10m, platformBalanceTrx: 5m, stock: 130_000);
        Assert.Equal(EnergyPaymentAction.Burn, decision.Action);
        Assert.Contains("平台余额不足", decision.Reason);
    }

    [Fact]
    public void BurnsWhenStockInsufficient()
    {
        var decision = EnergyPaymentDecision.Evaluate(energyUsed: 65_000, availableEnergy: 0, burnTrx: 27.3m,
            unitEnergy: 65_000, lotPrice: 10m, platformBalanceTrx: 100m, stock: 10_000);
        Assert.Equal(EnergyPaymentAction.Burn, decision.Action);
        Assert.Contains("租赁库存不足", decision.Reason);
    }
}
