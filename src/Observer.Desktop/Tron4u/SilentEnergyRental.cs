using Observer.Infrastructure;

namespace Observer.Desktop;

/// <summary>
/// 静默代付自动租赁的 TRON4U 适配器：报价（份大小、份价、库存、平台余额）与下单后的委托等待。
/// 先记录扣费意图。回执缺失时保留记录供人工核对。
/// </summary>
internal sealed class SilentEnergyRental(ApplicationPaths paths, Tron4uApi api, TimeProvider? clock = null)
{
    internal SilentEnergyRental(ApplicationPaths paths) : this(paths, Tron4uApi.Live) { }
    private readonly Tron4uCredential _credential = new(paths.ConfigurationDirectory);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private static readonly TimeSpan DelegateWait = TimeSpan.FromSeconds(90);

    internal async Task CheckLedgerAsync(string owner, CancellationToken token)
    {
        RentalJournal.Snapshot state;
        try { state = await new RentalJournal(paths.MonitoringDatabasePath, owner).ReadAsync(token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new RentalBillingHoldException($"未能读取 {owner} 的租赁账单（{ex.GetType().Name}），已暂停支出。");
        }
        if (state.Attempt is { Unresolved: true } attempt)
            throw new RentalBillingHoldException($"已有租赁待核对，已暂停支出。请在设置中核对地址 {owner} 的租赁订单。{attempt.OrderDescription}");
    }

    internal async Task<EnergyRentalOffer?> QuoteAsync(CancellationToken token)
    {
        try
        {
            var key = _credential.Read();
            var offerTask = api.OfferAsync(token);
            var accountTask = api.AccountAsync(key, token);
            await Task.WhenAll(offerTask, accountTask).ConfigureAwait(false);
            var offer = await offerTask.ConfigureAwait(false);
            var account = await accountTask.ConfigureAwait(false);
            if (offer.Unit <= 0 || offer.Price <= 0) return null;
            return new(offer.Unit, offer.Price, offer.Stock, account.BalanceTrx);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    internal async Task<EnergyRentalOutcome?> RentAsync(string owner, int lots, long energy, decimal price, CancellationToken token)
    {
        var journal = new RentalJournal(paths.MonitoringDatabasePath, owner);
        var receiptId = "";
        try
        {
            var key = _credential.Read();
            var before = await journal.ReadAsync(token).ConfigureAwait(false);
            if (before.Attempt is { Unresolved: true })
                return new(false, lots, energy, price, before.Attempt.OrderId, "已有待核对的租赁订单。");
            if (before.Attempt is { Status: RentalStatus.Delegated } active &&
                (active.Expires == null || active.Expires > DateTimeOffset.UtcNow))
                return new(false, lots, energy, price, active.OrderId, "这个地址已有尚未到期的能量委托，已暂停再次扣费。");

            var account = await api.AccountAsync(key, token).ConfigureAwait(false);
            var attempt = new RentalAttempt(Guid.NewGuid(), Guid.NewGuid(), owner, energy, price,
                DateTimeOffset.UtcNow, RentalStatus.Sending, Account: account.Tag);
            var reserved = await journal.ReplaceAsync(before, attempt, token).ConfigureAwait(false);
            (string Id, decimal Price, long Energy) receipt;
            try { receipt = await api.BuyAsync(owner, lots, price, key, token).ConfigureAwait(false); }
            catch (RentalRejected ex)
            {
                await journal.SaveReceiptAsync(reserved, attempt with { Status = RentalStatus.Failed }).ConfigureAwait(false);
                return new(false, lots, energy, price, "", ex.Message);
            }
            catch (Exception)
            {
                await journal.SaveReceiptAsync(reserved, attempt with { Status = RentalStatus.Unknown }).ConfigureAwait(false);
                return new(false, lots, energy, price, "", "平台回执缺失，扣款结果待核对。");
            }
            receiptId = receipt.Id;
            var amountsMatch = receipt.Price == price && receipt.Energy == energy;
            var pendingSnapshot = await journal.SaveReceiptAsync(reserved, attempt with
                { OrderId = receiptId, Status = amountsMatch ? RentalStatus.Pending : RentalStatus.Unknown }).ConfigureAwait(false);
            if (!amountsMatch)
                return new(false, lots, receipt.Energy, receipt.Price, receiptId, "平台回执的价格或能量与确认内容不同。");

            var started = _clock.GetTimestamp();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var order = await api.OrderAsync(receipt.Id, key, token).ConfigureAwait(false);
                if (order.Id != receipt.Id || order.Owner != owner || order.Price != price || order.Energy != energy)
                    return new(false, lots, energy, price, receiptId, "订单内容与本次确认不符，请核对平台账单。");
                if (order.Status == RentalStatus.Delegated)
                {
                    await journal.SaveReceiptAsync(pendingSnapshot,
                        pendingSnapshot.Attempt! with { Status = RentalStatus.Delegated, TxId = order.TxId, Expires = order.Expires }).ConfigureAwait(false);
                    return new(true, lots, order.Energy, order.Price, order.Id, "");
                }
                if (order.Status is RentalStatus.Failed or RentalStatus.Completed)
                {
                    await journal.SaveReceiptAsync(pendingSnapshot, pendingSnapshot.Attempt! with { Status = order.Status }).ConfigureAwait(false);
                    return new(false, lots, order.Energy, order.Price, order.Id, "平台订单状态：" + order.Status);
                }
                if (_clock.GetElapsedTime(started) >= DelegateWait)
                    return new(false, lots, receipt.Energy, receipt.Price, receipt.Id, "平台已接单，等待委托超时。");
                await Task.Delay(TimeSpan.FromSeconds(3), _clock, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            return new(false, lots, energy, price, receiptId, $"本次租赁结果未核实（{ex.GetType().Name}）。");
        }
    }
}
