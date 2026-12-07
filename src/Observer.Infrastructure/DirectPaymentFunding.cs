using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record DirectPaymentFunding(DirectPaymentFees Fees, long TrxSun, long UsdtSun)
{
    public string HoldReason(DirectPayment payment)
    {
        if (UsdtSun < payment.AmountSun)
            return $"主钱包只有 {UsdtAmount.SunText(UsdtSun)} USDT，低于本笔金额。";
        if (Fees.SimulationStatus != FeeSimulationStatus.Ok || Fees.EnergyUsed is not > 0 ||
            Fees.AvailableEnergy == null || Fees.TotalTrx == null || Fees.GrossEnergyTrx is not { } gross)
            return Fees.ReadIssue.Length > 0 ? Fees.ReadIssue : "未能核实本笔链上费用和可用资源。";
        // 费用上限按「能量 + 带宽」合计校验（链上 fee_limit 也是这两项之和），并直接写出超出多少。
        var limit = payment.FeeLimitSun / 1_000_000m;
        var total = gross + (Fees.BandwidthTrx ?? 0m);
        if (total > limit)
            return $"预计链上费用（能量 {gross:0.######} + 带宽 {(Fees.BandwidthTrx ?? 0m):0.######}）合计 {total:0.######} TRX，" +
                $"超过本笔费用上限 {payment.FeeText} TRX，超出 {total - limit:0.######} TRX。";
        // 配置了 CatFee 无感节点时带宽由平台代付：钱包 TRX 不够不拦截，广播会自动改走无感节点。
        if (DirectPaymentService.SeamlessEndpoint == null && Fees.BandwidthTrx > TrxSun / 1_000_000m)
            return $"主钱包 TRX 不足以覆盖预计带宽费 {Fees.BandwidthTrx:0.######} TRX。";
        return "";
    }

    public long EnergyToRent => Fees.TotalTrx > TrxSun / 1_000_000m && Fees.EnergyUsed is { } need && Fees.AvailableEnergy is { } available
        ? Math.Max(0, need - available) : 0;
}

public sealed partial class DirectPaymentService
{
    public async Task<DirectPaymentFunding> ReadFundingAsync(DirectPayment payment, CancellationToken token, bool fresh = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(9));
        var node = await GetNodeAsync(deadline.Token).ConfigureAwait(false);
        var owner = TronAddress.ToHex(payment.Owner);
        var fees = EstimateFeesAsync(node, payment, deadline.Token, fresh);
        var trx = ReadFundingBalanceAsync(node, "wallet/getaccount", new { address = owner, visible = false }, fresh, deadline.Token);
        var usdt = ReadFundingBalanceAsync(node, "wallet/triggerconstantcontract", new
        {
            owner_address = owner, contract_address = TronAddress.ToHex(MainWalletAsset.TronUsdt),
            function_selector = "balanceOf(address)", parameter = owner[2..].PadLeft(64, '0'), visible = false
        }, fresh, deadline.Token);
        await Task.WhenAll(fees, trx, usdt).ConfigureAwait(false);
        var account = await trx.ConfigureAwait(false);
        return new(await fees.ConfigureAwait(false),
            account.ValueKind == JsonValueKind.Object && !account.EnumerateObject().Any() ? 0 : TronBalanceResponse.ReadTrx(account, payment.Owner),
            TronBalanceResponse.ReadUsdt(await usdt.ConfigureAwait(false)));
    }

    private async Task<JsonElement> ReadFundingBalanceAsync(NodeConnection node, string route, object payload, bool fresh, CancellationToken token)
    {
        using var request = Request(node, route, payload);
        return _reads == null ? await ReadUncachedFeesAsync(request, token).ConfigureAwait(false)
            : await _reads.SendAsync(request, token, TimeSpan.FromSeconds(5), node.RequestsPerSecond, forceFresh: fresh,
                dailyWarningBudget: node.EffectiveDailyWarningBudget).ConfigureAwait(false);
    }

    public async Task CheckRentalPaymentAsync(DirectPayment payment, DirectPaymentLimits? limits, CancellationToken token)
    {
        if (await _ledger.FindDirectAsync(payment.RequestId.ToString("N"), token).ConfigureAwait(false) != null)
            throw new MainWalletException("AlreadySubmitted");
        var owner = (await CurrentWalletAsync(token).ConfigureAwait(false)).Wallet;
        if (owner?.Address != payment.Owner) throw new MainWalletException("FundingWalletChanged");
        if (!owner.HasPrivateKey) throw new MainWalletException("InvalidPrivateKey");
        if (limits == null) return;
        limits.Validate(payment);
        var day = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).ToUnixTimeMilliseconds();
        if (limits.UtcDayStart != day) throw new MainWalletException("SpendingDayChanged");
        var submitted = await _ledger.DirectSpendingSinceAsync(day, token).ConfigureAwait(false);
        if ((submitted + limits.HistoricalSpentSun + payment.AmountSun) / 1_000_000m > limits.DailyUsdt)
            throw new MainWalletException("DailyLimitExceeded");
    }
}
