using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class TrxFeeSupplementTests
{
    private const long Reserve = 30_000_000;
    private static readonly DirectPaymentFees Fees = new(10, 100, 19m, 1m, 19m, 1m, "");
    private static readonly EnergyPaymentDecision Burn = EnergyPaymentDecision.Burn(10, 0, 20m, "");
    private static readonly DisbursementRow Row = new(1324, 1, "", "recipient", "", 1m, 0.1m,
        DisbursementAmountMode.Fixed, DisbursementState.AwaitingConfirmation, "", "intermediate", "", 4, 0,
        "", "", 0, 0, 0, 0, 0, 0, 0);

    private static DisbursementPreflight Preview(decimal? limit)
    {
        var hop = DisbursementHopPreview.FromFees(Fees);
        var plan = DisbursementHopEnergyPlan.From(Burn);
        return new("payer", Row.MatchedAddress, Row.CAddress, Row.Amount, 1m, 50m, 0m, hop, hop, limit,
            "", plan, plan) { TaskId = Row.Id };
    }

    [Fact]
    public void MissingBalancesAndFeeNeverAuthorizeTheFallback()
    {
        var review = TrxFeeSupplement.Review(null, null, Reserve, null, null, false);
        Assert.Null(review.AmountTrx);
        Assert.Contains("TRX 余额和第二跳网络费估算", review.HoldReason);
        Assert.Throws<RentalQuoteChangedException>(() => review.ApprovedSun(Preview(30m), Row, "payer", Row.Amount));
    }

    [Fact]
    public void MissingAccountFeeCannotBeReplacedByGrossFeeOrFeeLimit()
    {
        var partial = Fees with { EnergyTrx = null };
        var review = TrxFeeSupplement.Review(Burn, partial, Reserve, 0m, 50m, false);
        Assert.Null(review.AmountTrx);
        Assert.Contains("网络费估算不完整", review.HoldReason);
    }

    [Theory]
    [InlineData(null, 50, "匹配地址")]
    [InlineData(0, null, "主钱包")]
    [InlineData(0, 5, "低于拟补款")]
    public void BothBalancesMustSubstantiateAnExtraCharge(int? receiver, int? payer, string reason)
    {
        var review = TrxFeeSupplement.Review(Burn, Fees, Reserve, receiver, payer, false);
        Assert.Null(review.AmountTrx);
        Assert.Contains(reason, review.HoldReason);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(20, 20)]
    public void ReserveAloneDoesNotJustifyAnExpense(int fee, int balance)
    {
        var covered = Fees with { EnergyTrx = fee, BandwidthTrx = 0m };
        var review = TrxFeeSupplement.Review(Burn, covered, Reserve, balance, 50m, false);
        Assert.Null(review.AmountTrx);
        Assert.Contains("已覆盖预计网络费", review.HoldReason);
    }

    [Fact]
    public void BandwidthChargeAloneCannotAuthorizeAFixedReserve()
    {
        var fees = Fees with { EnergyTrx = 0m };
        var review = TrxFeeSupplement.Review(EnergyPaymentDecision.UseExisting(10, 10), fees, Reserve, 0m, 50m, false);
        Assert.Null(review.AmountTrx);
        Assert.Contains("固定预留值", review.HoldReason);
    }

    [Fact]
    public void AnExistingFeeRecordPreventsASecondChargeOnAStaleBalance()
    {
        var review = TrxFeeSupplement.Review(Burn, Fees, Reserve, 0m, 50m, true);
        Assert.Null(review.AmountTrx);
        Assert.Contains("已有 TRX 补款记录", review.HoldReason);
    }

    [Fact]
    public void ExtraChargeMustStayWithinTheReviewedTaskWalletsAmountAndCap()
    {
        var review = TrxFeeSupplement.Review(Burn, Fees, Reserve, 0m, 50m, false);
        var shown = Preview(30m);
        DisbursementPreflight?[] unapproved = [null, Preview(null), Preview(0m), Preview(29.999999m),
            shown with { TaskId = 10 }, shown with { MainAddress = "changed" }, shown with { MatchedAddress = "changed" },
            shown with { CAddress = "changed" }, shown with { AmountUsdt = 1m }, shown with { Error = "需核对" }];
        foreach (var preview in unapproved)
            Assert.Throws<RentalQuoteChangedException>(() => review.ApprovedSun(preview, Row, "payer", Row.Amount));
    }

    [Fact]
    public void AConfirmedZeroFundingAmountRemainsZero()
    {
        var review = TrxFeeSupplement.Review(Burn, Fees, Reserve, 30m, 50m, true);
        Assert.Equal(0m, review.AmountTrx);
        Assert.Equal("", review.HoldReason);
        Assert.Equal(0, review.ApprovedSun(Preview(0m), Row, "payer", Row.Amount));
    }
}
