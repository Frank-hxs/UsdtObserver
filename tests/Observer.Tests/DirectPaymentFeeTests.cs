using System.Text.Json;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class DirectPaymentFeeTests
{
    private static readonly DirectPayment Payment = DirectPayment.Review(TronAddress.FromHex("41" + new string('1', 40)),
        TronAddress.FromHex("41" + new string('2', 40)), "1.01", "30");
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    private static JsonElement Simulation => Json(new { result = new { result = true }, energy_used = 65000 });
    private static JsonElement Prices => Json(new { chainParameter = new[] {
        new { key = "getEnergyFee", value = 100 }, new { key = "getTransactionFee", value = 1000 } } });

    [Fact]
    public void ChargesOnlyEnergyDeficitButNeedsOneWholeBandwidthAllowance()
    {
        var fees = DirectPaymentService.CalculateFees(Payment, Simulation, Prices,
            Json(new { EnergyLimit = 60000, EnergyUsed = 6000, NetLimit = 220, freeNetLimit = 220 }));
        Assert.InRange(fees.Bandwidth, 221, 440);
        Assert.Equal(1.1m, fees.EnergyTrx);
        Assert.Equal(fees.Bandwidth / 1000m, fees.BandwidthTrx);
        Assert.Equal(1.1m + fees.Bandwidth / 1000m, fees.TotalTrx);
        Assert.Equal(6.5m, fees.GrossEnergyTrx);
    }

    [Theory]
    [InlineData(600, 0)] [InlineData(0, 600)]
    public void EnoughResourcesActuallyCostZero(int staked, int free)
    {
        var fees = DirectPaymentService.CalculateFees(Payment, Simulation, default,
            Json(new { NetLimit = staked, freeNetLimit = free, EnergyLimit = 65000 }));
        Assert.Equal(0m, fees.TotalTrx);
    }

    [Fact]
    public void MissingInformationRemainsUnknownAndShowsAvailableGrossQuote()
    {
        var fees = DirectPaymentService.CalculateFees(Payment, Simulation, Prices, Json(new { }));
        Assert.Null(fees.TotalTrx); Assert.Null(fees.BandwidthTrx); Assert.Null(fees.EnergyTrx);
        Assert.Equal(6.5m, fees.GrossEnergyTrx); Assert.True(fees.GrossBandwidthTrx > 0);
        var malformed = Json(new { TotalNetLimit = 123, TotalEnergyLimit = 123, EnergyUsed = "bad" });
        Assert.Null(DirectPaymentService.CalculateFees(Payment, Simulation, Prices, malformed).EnergyTrx);
        var known = DirectPaymentService.CalculateFees(Payment, Simulation, Prices, Json(new { TotalNetLimit = 111, TotalEnergyLimit = 999 }));
        Assert.Equal(6.5m, known.EnergyTrx);
    }

    [Fact]
    public void UnsuccessfulSimulationDoesNotTurnIntoAnEnergyPrice()
    {
        var wallet = Json(new { freeNetLimit = 650, EnergyLimit = 1000 });
        foreach (var failure in new[] { Json(new { result = new { result = false }, energy_used = 500 }),
            Json(new { result = new { result = true }, energy_used = 500, transaction = new { ret = new[] { new { contractRet = "REVERT" } } } }),
            Json(new { result = new { result = true }, energy_used = 500, constant_result = new[] { new string('0',64) } }), Json(new { }) })
        {
            var fees = DirectPaymentService.CalculateFees(Payment, failure, Prices, wallet);
            Assert.Null(fees.EnergyUsed); Assert.Null(fees.TotalTrx); Assert.Equal(0m, fees.BandwidthTrx);
            var zeroPrice = Json(new { chainParameter = new[] { new { key = "getEnergyFee", value = 0 } } });
            Assert.Null(DirectPaymentService.CalculateFees(Payment, failure, zeroPrice, wallet).EnergyTrx);
        }
    }

    [Fact]
    public void ExceedingCapShowsCostWithoutSilentlyClamping()
    {
        var capped = DirectPayment.Review(Payment.Owner, Payment.Recipient, "2", "1");
        var fees = DirectPaymentService.CalculateFees(capped, Simulation, Prices, Json(new { EnergyLimit = 0, freeNetLimit = 999 }));
        Assert.Equal(6.5m, fees.TotalTrx); Assert.Contains("超过", fees.Notice);
    }

    [Fact]
    public void RentalOnlyHelpsWhenEnergyIsTheReasonForTheTrxShortfall()
    {
        var fees = DirectPaymentService.CalculateFees(Payment, Simulation, Prices,
            Json(new { EnergyLimit = 60000, EnergyUsed = 6000, NetLimit = 0, freeNetLimit = 0 }));
        var canPay = new DirectPaymentFunding(fees, 2_000_000, 2_000_000);
        var energyShort = canPay with { TrxSun = 500_000 };
        var bandwidthShort = canPay with { TrxSun = 0 };
        Assert.Equal("", canPay.HoldReason(Payment));
        Assert.Equal(0, canPay.EnergyToRent);
        Assert.Equal("", energyShort.HoldReason(Payment));
        Assert.Equal(11_000, energyShort.EnergyToRent);
        Assert.Contains("带宽费", bandwidthShort.HoldReason(Payment));
        Assert.Contains("USDT", (canPay with { UsdtSun = 0 }).HoldReason(Payment));
        var missingFees = new DirectPaymentFunding(fees with { EnergyTrx = null }, 2_000_000, 2_000_000);
        Assert.NotEmpty(missingFees.HoldReason(Payment));
        Assert.Equal(0, missingFees.EnergyToRent);
    }

    [Fact]
    public void EstimatedBytesMatchActualEncodedSizeWithResultAllowance()
    {
        const long timestamp = 1_800_000_000_000;
        var key = new byte[32]; key[^1] = 3;
        var owner = TronWalletGenerator.DeriveAddress(key);
        var block = new BlockHeader(77, "000000000000004d" + new string('b', 48), "", timestamp);
        foreach (var cap in new[] { "0.000001", "30", "15000" })
        {
            var draft = DirectPayment.Review(owner, Payment.Recipient, "3.000001", cap);
            var bytes = Convert.FromHexString(DirectPaymentTransaction.Sign(draft, block, timestamp, key).TransactionHex);
            Assert.Equal(bytes.Length + 64, DirectPaymentTransaction.EstimateBandwidth(draft, timestamp));
        }
    }

    [Fact]
    public void ASettledReceiptReportsActualChargesIndependentlyOfTheConfiguredCap()
    {
        var row = new DirectPaymentRecord(1, "fixture", 1, Payment.Owner, Payment.Recipient, Payment.AmountSun,
            Payment.FeeLimitSun, new string('a', 64), DirectPaymentState.Submitted, "");
        var reply = Json(new { id = row.Hash, blockNumber = 77, result = "FAILED", fee = 1_230_456,
            receipt = new { result = "REVERT", energy_fee = 1_230_000, net_fee = 456 } });
        var (state, detail) = DirectPaymentService.InterpretReceipt(reply, row);
        Assert.Equal(DirectPaymentState.ExecutionFailed, state);
        Assert.Contains("实付网络费 1.230456 TRX", detail);
        Assert.Contains("带宽费 0.000456 TRX", detail);
    }

    [MySqlFact]
    public async Task ConcurrentApprovalsReserveOnlyOneRemainingDailyAllowance()
    {
        await using var db = await MySqlShardFixture.CreateAsync(1);
        await db.ReserveMainWalletDatabaseAsync(); await db.ReserveHistoryDatabaseAsync(); await db.ReserveDirectDatabaseAsync();
        var store = new MySqlMainWalletStore(db.VaultPath);
        var owner = await store.ImportPrivateKeyAsync("fixture", System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await store.OutgoingPreferenceAsync();
        var ledger = WalletHistoryStore.ForMainWallets(db.VaultPath)!;
        Assert.Empty(await ledger.DirectPageAsync(long.MaxValue, 2, default));
        var day = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var limits = new DirectPaymentLimits(1, 1.5m, 30_000_000, day, 500_000);
        var head = new BlockHeader(77, "000000000000004d" + new string('a', 48), "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        async Task<bool> Attempt()
        {
            try
            {
                await store.ReserveDirectAsync(DirectPayment.Review(owner.Address, Payment.Recipient, "1", "3"), head, default, limits);
                return true;
            }
            catch (MainWalletException e) when (e.Code == "DailyLimitExceeded") { return false; }
        }
        Assert.Equal(1, (await Task.WhenAll(Attempt(), Attempt())).Count(permitted => permitted));
        Assert.Single(await ledger.DirectPageAsync(long.MaxValue, 10, default));
        Assert.Throws<FormatException>(() => limits.Validate(DirectPayment.Review(owner.Address, Payment.Recipient, "1.001", "30")));
        Assert.Throws<FormatException>(() => limits.Validate(DirectPayment.Review(owner.Address, Payment.Recipient, "1", "31")));
    }
}
