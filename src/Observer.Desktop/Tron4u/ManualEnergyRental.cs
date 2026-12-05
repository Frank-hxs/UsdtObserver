using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

internal sealed record EnergyQuote(Guid PaymentId, DateTimeOffset At, long Required, long Available, long Lots, long Energy,
    decimal LotPrice, decimal Total, bool InStock, decimal? BandwidthFee)
{
    internal long Missing => Math.Max(0, Required - Available);
}

internal sealed class ManualEnergyRental(MainWalletEntry payer, DirectPayment? payment,
    Func<CancellationToken, Task<OutgoingWalletPreference>> currentWallet,
    Func<DirectPayment, CancellationToken, Task<DirectPaymentFees>> estimate,
    Tron4uApi api, Tron4uCredential credential, RentalJournal journal)
    : RentalOrderReview(payer.Address, api, credential, journal)
{
    internal bool HasDraft => payment != null;

    private async Task EnsurePayerAsync(CancellationToken ct)
    {
        var current = (await currentWallet(ct)).Wallet;
        if (current?.Id != payer.Id || current.Address != payer.Address || current.Chain != Chain.Tron || !current.HasPrivateKey ||
            (payment != null && payment.Owner != current.Address))
            throw new RentalIssue("默认转出主钱包已更改，请重新打开普通转账核对付款地址。");
    }

    internal async Task<EnergyQuote> QuoteAsync(CancellationToken ct)
    {
        if (payment == null) throw new RentalIssue("请返回填写普通转账的完整收款地址和金额，再获取报价。");
        await EnsurePayerAsync(ct);
        var feesTask = estimate(payment, ct);
        var offerTask = Api.OfferAsync(ct);
        var availableTask = Api.AvailableAsync(payer.Address, ct);
        await Task.WhenAll(feesTask, offerTask, availableTask);
        var fees = await feesTask;
        if (fees.EnergyUsed is not > 0) throw new RentalIssue("节点未给出本笔转账的能量用量，暂时无法报价。" + fees.Notice);
        var required = fees.EnergyUsed.Value;
        var available = await availableTask;
        var offer = await offerTask;
        var missing = Math.Max(0, required - available);
        var lots = missing == 0 ? 0 : (missing - 1) / offer.Unit + 1;
        var energy = checked(lots * offer.Unit);
        return new(payment.RequestId, DateTimeOffset.UtcNow, required, available, lots, energy,
            offer.Price, checked(lots * offer.Price), energy <= offer.Stock, fees.BandwidthTrx);
    }

    internal static bool Locked(RentalAttempt? prior, Guid? draft) => prior != null && (prior.Unresolved ||
        (prior.PaymentId == draft && prior.Status is RentalStatus.Delegated or RentalStatus.Completed &&
         (prior.Expires == null || prior.Expires > DateTimeOffset.UtcNow)));

    internal async Task<RentalJournal.Snapshot> PurchaseAsync(EnergyQuote approved, RentalJournal.Snapshot shown, CancellationToken ct)
    {
        if (payment == null || approved.PaymentId != payment.RequestId || approved.Lots <= 0 || !approved.InStock ||
            DateTimeOffset.UtcNow - approved.At > TimeSpan.FromMinutes(1))
            throw new RentalIssue("报价已失效，请重新获取报价后确认。");
        if (Locked(shown.Attempt, payment.RequestId)) throw new RentalIssue("已有租赁记录，请先核对订单。");
        var key = Credential.Read();
        var account = await Api.AccountAsync(key, ct);
        var fresh = await QuoteAsync(ct);
        if (fresh.Lots != approved.Lots || fresh.Energy != approved.Energy || fresh.Total != approved.Total || !fresh.InStock)
            throw new RentalIssue("可用能量、库存或租价已变化，请获取新报价后确认。");
        await EnsurePayerAsync(ct);
        var attempt = new RentalAttempt(Guid.NewGuid(), payment.RequestId, payer.Address, approved.Energy, approved.Total,
            DateTimeOffset.UtcNow, RentalStatus.Sending, Account: account.Tag);
        var reserved = await Journal.ReplaceAsync(shown, attempt, ct);
        var next = attempt with { Status = RentalStatus.Unknown };
        string detail = "";
        try
        {
            var receipt = await Api.BuyAsync(payer.Address, approved.Lots, approved.Total, key, ct);
            next = next with { OrderId = receipt.Id };
            if (receipt.Price == approved.Total && receipt.Energy == approved.Energy) next = next with { Status = RentalStatus.Pending };
            else detail = "回执价格或数量与确认内容不同，请核对平台订单。";
        }
        catch (RentalRejected e)
        {
            next = next with { Status = RentalStatus.Failed };
            detail = e.Message + $" 本次报价 {approved.Total:0.######} TRX，平台查询时的 TRX 余额为 {account.BalanceTrx:0.######}。";
        }
        catch (Exception) { detail = "下单响应未能核实，请使用「核对订单」查询本笔结果。"; }
        RentalJournal.Snapshot result;
        try { result = await Journal.SaveReceiptAsync(reserved, next); }
        catch (Exception) { throw new RentalIssue("下单后的本地记录待核对，请刷新订单。" + (next.OrderId.Length > 0 ? " 平台订单号 " + next.OrderId : "")); }
        if (detail.Length != 0) throw new RentalIssue(detail);
        return result;
    }
}

internal class RentalOrderReview(string owner, Tron4uApi api, Tron4uCredential credential, RentalJournal journal)
{
    internal string Owner { get; } = owner;
    internal Tron4uCredential Credential { get; } = credential;
    protected Tron4uApi Api { get; } = api;
    protected RentalJournal Journal { get; } = journal;
    internal Task<RentalJournal.Snapshot> ReadAsync(CancellationToken ct) => Journal.ReadAsync(ct);

    private bool InOrderWindow(RentalAttempt a, PlatformOrder o) => o.Owner == Owner &&
        o.Created >= a.Started.AddMinutes(-2) && o.Created <= a.Started.AddMinutes(10);
    private bool CouldBe(RentalAttempt a, PlatformOrder o) => InOrderWindow(a, o) && o.Energy == a.Energy && o.Price == a.Price;

    private async Task<(string Key, string Tag)> AccountForReviewAsync(RentalAttempt attempt, CancellationToken ct)
    {
        var key = Credential.Read();
        var account = await Api.AccountAsync(key, ct);
        if (!string.IsNullOrEmpty(attempt.Account) && account.Tag != attempt.Account) throw new RentalIssue("请使用下单时的 TRON4U 账户核对。");
        return (key, account.Tag);
    }

    internal async Task<(List<PlatformOrder> Candidates, bool CanRelease, bool Complete)> FindAsync(RentalJournal.Snapshot state, CancellationToken ct)
    {
        var a = state.Attempt ?? throw new RentalIssue("尚无本地订单。");
        if (!a.Unresolved || a.OrderId.Length != 0) throw new RentalIssue("请按已保存的订单号核对。");
        var account = await AccountForReviewAsync(a, ct);
        var recent = await Api.RecentAsync(Owner, account.Key, ct);
        var matches = recent.Orders.Where(o => CouldBe(a, o)).ToList();
        var canRelease = !string.IsNullOrEmpty(a.Account) && recent.Complete && !recent.Orders.Any(o => InOrderWindow(a, o))
            && DateTimeOffset.UtcNow - a.Started >= TimeSpan.FromMinutes(2);
        return (matches, canRelease, recent.Complete);
    }

    internal async Task<RentalJournal.Snapshot> RefreshAsync(RentalJournal.Snapshot state, string id, CancellationToken ct)
    {
        var a = state.Attempt ?? throw new RentalIssue("尚无本地订单。");
        if (a.OrderId.Length != 0 && a.OrderId != id) throw new RentalIssue("该订单号与本地记录不同。");
        var account = await AccountForReviewAsync(a, ct);
        var o = await Api.OrderAsync(id, account.Key, ct);
        if (o.Id != id || o.Owner != Owner || o.Energy != a.Energy || o.Price != a.Price ||
            ((a.OrderId.Length == 0 || string.IsNullOrEmpty(a.Account)) && !CouldBe(a, o)))
            throw new RentalIssue("平台订单的付款钱包、价格、数量或时间与本笔租赁不同，请在 TRON4U 核对。");
        var next = a with { Account = account.Tag, Status = o.Status, OrderId = o.Id, TxId = o.TxId, Expires = o.Expires };
        return next == a ? state : await Journal.ReplaceAsync(state, next, ct);
    }

    internal async Task<RentalJournal.Snapshot> ReleaseAsync(RentalJournal.Snapshot state, CancellationToken ct)
    {
        if (!(await FindAsync(state, ct)).CanRelease) throw new RentalIssue("当前订单仍待核对，请稍后刷新。");
        return await Journal.ReplaceAsync(state, state.Attempt! with { Status = RentalStatus.Released }, ct);
    }
}
