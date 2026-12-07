using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

/// <summary>
/// 静默代付使用的 CatFee 租赁：报价取 1 份（平台最少 65,500 能量）的实时单价，
/// 下单按本跳实际需要的能量一次租足，并轮询到链上委托确认后才放行转账。
/// </summary>
internal sealed class CatFeeDisbursementRental(ApplicationPaths paths, CatFeeApi api, Action<string>? log = null)
{
    internal const int MinEnergy = 65_500;
    private const string Scope = "CatFee.Disbursement";
    private readonly CatFeeCredential _credential = new(paths.ConfigurationDirectory);

    internal async Task<EnergyRentalOffer?> QuoteAsync(CancellationToken ct)
    {
        var credentials = _credential.Read();
        var estimate = api.EstimateAsync(MinEnergy, credentials, ct);
        var account = api.BalanceAsync(credentials, ct);
        await Task.WhenAll(estimate, account).ConfigureAwait(false);
        var price = await estimate.ConfigureAwait(false);
        var balance = await account.ConfigureAwait(false);
        return new(MinEnergy, price / 1_000_000m, long.MaxValue,
            balance.TrxSun / 1_000_000m, balance.UsdtSun / 1_000_000m);
    }

    /// <summary>核对租赁台账：有未核对的 CatFee 订单时先回平台查一次并更新本地记录（平台确认＝放行，失败＝清除，仍处理中才暂停）。</summary>
    internal async Task CheckLedgerAsync(string owner, CancellationToken ct)
    {
        var journal = Journal(owner);
        var before = await journal.ReadAsync(ct).ConfigureAwait(false);
        if (before.Attempt is not { Unresolved: true } pending) return;
        var resolved = await ReconcileAsync(journal, before, pending, ct).ConfigureAwait(false);
        if (resolved is { Status: RentalStatus.Delegated }) return;                       // 平台已确认：链上能量由后续核查放行
        if (resolved is { Status: RentalStatus.Failed, ChargedSun: 0 or null }) return;   // 平台明确失败/退款：允许重新下单
        var label = pending.OrderId.Length > 0 ? pending.OrderId : "编号待核对";
        throw new RentalBillingHoldException(
            $"该地址仍有待核对的 CatFee 租赁订单（{label}），平台尚未给出最终结果，已暂停支出。");
    }

    /// <summary>回平台查一次订单并把结果写回台账。返回更新后的尝试；查询失败原样返回。</summary>
    private async Task<RentalAttempt?> ReconcileAsync(RentalJournal journal, RentalJournal.Snapshot before, RentalAttempt attempt, CancellationToken ct)
    {
        CatFeeOrder order;
        try { order = await api.LookupAsync(attempt.AttemptId, _credential.Read(), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is RentalIssue or CatFeeRejected or HttpRequestException or IOException
            or System.Text.Json.JsonException or OperationCanceledException)
        {
            return attempt;
        }
        if (order.ClientOrderId != attempt.AttemptId.ToString("N") || order.Owner != attempt.Owner)
            return attempt;
        // 只有「已确认委托且实付金额明确不超确认报价」才解除暂停；
        // 金额缺失或超价时保持待核对（台账 ChargedSun 记实际金额），由人工核对后放行。
        var approvedSun = (long)decimal.Round(attempt.Price * 1_000_000m, 0);
        var settled = order.Confirmed && order.PaidSun is { } paidSun && paidSun <= approvedSun;
        var status = settled ? RentalStatus.Delegated : order.ClearedWithoutCharge ? RentalStatus.Failed : RentalStatus.Pending;
        var next = attempt with { OrderId = order.Id, Status = status, ChargedSun = order.ClearedWithoutCharge ? 0 : order.PaidSun };
        if (next != attempt) await journal.SaveReceiptAsync(before, next).ConfigureAwait(false);
        log?.Invoke($"CatFee 订单 {order.Id} 复核：{order.Status} {order.Confirmation}" +
            (order.PaidSun is { } paid ? $" · 实付 {UsdtAmount.SunText(paid)} TRX" : " · 实付金额待核对") +
            (order.Confirmed && !settled ? " · 金额未核实，保持暂停" : ""));
        return next;
    }

    internal async Task<EnergyRentalOutcome?> RentAsync(string owner, int lots, long energy, decimal price, long neededEnergy,
        CancellationToken token, bool forceTopUp = false)
    {
        var credentials = _credential.Read();
        var quantity = (int)Math.Clamp(energy, MinEnergy, int.MaxValue);
        var approvedSun = (long)decimal.Round(price * 1_000_000m, 0);
        // 下单前复查报价：涨价就停，绝不按旧价先扣费。
        var latest = await api.EstimateAsync(quantity, credentials, token).ConfigureAwait(false);
        if (latest > approvedSun)
            return new(false, lots, quantity, price, "",
                $"CatFee 复查报价涨到 {UsdtAmount.SunText(latest)} TRX，超出确认的 {UsdtAmount.SunText(approvedSun)} TRX，已暂停支出。");

        var journal = Journal(owner);
        var before = await journal.ReadAsync(token).ConfigureAwait(false);
        if (before.Attempt is { Unresolved: true } unresolved)
            return new(false, lots, quantity, price, unresolved.OrderId, "已有待核对的 CatFee 租赁订单。");
        var attempt = new RentalAttempt(Guid.NewGuid(), Guid.NewGuid(), owner, quantity, price,
            DateTimeOffset.UtcNow, RentalStatus.Sending, Account: AccountId(credentials));
        var saved = await journal.ReplaceAsync(before, attempt, token).ConfigureAwait(false);
        log?.Invoke($"CatFee 提交租赁 · 地址 {owner} · {quantity:N0} 能量 · 编号 {attempt.AttemptId:N}");
        CatFeeOrder order;
        try { order = await api.CreateAsync(owner, quantity, attempt.AttemptId, credentials, token, activate: true).ConfigureAwait(false); }
        catch (CatFeeRejected error)
        {
            await journal.SaveReceiptAsync(saved, attempt with { Status = RentalStatus.Failed, ChargedSun = 0 }).ConfigureAwait(false);
            return new(false, lots, quantity, price, "", error.Message);
        }
        catch (Exception ex) when (ex is RentalIssue or HttpRequestException or IOException
            or System.Text.Json.JsonException or OperationCanceledException)
        {
            await journal.SaveReceiptAsync(saved, attempt with { Status = RentalStatus.Unknown }).ConfigureAwait(false);
            return new(false, lots, quantity, price, "", "CatFee 下单结果待核对（编号 " + attempt.AttemptId.ToString("N") + "）。");
        }
        var followed = await FollowAsync(journal, saved, attempt, credentials, order, token).ConfigureAwait(false);
        if (followed.Confirmed)
            log?.Invoke($"CatFee 订单 {followed.Id} 委托已确认" +
                (followed.PaidSun is { } confirmedPaid ? $" · 实付 {UsdtAmount.SunText(confirmedPaid)} TRX" : "") + $" · {quantity:N0} 能量");
        // 平台没有价格上限参数：实付金额只能在扣款后核对。核对不通过（金额缺失或超出确认报价）
        // 一律按「暂停后续支出」处理，绝不带着未核实的扣款继续花钱；能量可能已到账，重新确认即可直接使用。
        if (!followed.Confirmed)
            return new(false, lots, quantity, price, followed.Id,
                $"CatFee 订单未确认（{followed.Status} {followed.Confirmation}），已暂停支出。");
        if (followed.PaidSun is not { } paid)
            return new(false, lots, quantity, price, followed.Id,
                $"CatFee 订单 {followed.Id} 已确认委托，但平台未返回实付金额，无法核对扣款；已暂停后续支出（能量可能已到账，可重新确认执行）。");
        if (paid > approvedSun)
            return new(false, lots, quantity, price, followed.Id,
                $"CatFee 订单 {followed.Id} 实付 {UsdtAmount.SunText(paid)} TRX 超出确认报价 {UsdtAmount.SunText(approvedSun)} TRX；" +
                "已暂停后续支出（能量可能已到账，可重新确认执行）。");
        var activation = followed.ActivationSun > 0 ? $"，平台代激活费 {UsdtAmount.SunText(followed.ActivationSun)} TRX" : "";
        return new(true, lots, quantity, paid / 1_000_000m, followed.Id,
            $"CatFee 订单 {followed.Id} 实付 {UsdtAmount.SunText(paid)} TRX（确认报价 {UsdtAmount.SunText(approvedSun)} TRX{activation}）");
    }

    private async Task<CatFeeOrder> FollowAsync(RentalJournal journal, RentalJournal.Snapshot saved, RentalAttempt attempt,
        CatFeeCredentials credentials, CatFeeOrder first, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(36));
        var order = first;
        while (true)
        {
            if (order.ClientOrderId != attempt.AttemptId.ToString("N") || order.Owner != attempt.Owner || order.Energy != attempt.Energy)
                throw new RentalIssue("CatFee 返回的订单与已保存的钱包地址或租赁数量不一致，待核对。");
            // 首次保存就按同一条规则：只有实付金额明确且不超确认报价才算 Delegated；
            // 金额缺失或超价一律保持 Pending（仍属待核对），重开软件也不会漏掉这笔。
            var approvedSun = (long)decimal.Round(attempt.Price * 1_000_000m, 0);
            var settled = order.Confirmed && order.PaidSun is { } paidSun && paidSun <= approvedSun;
            var status = settled ? RentalStatus.Delegated : order.ClearedWithoutCharge ? RentalStatus.Failed : RentalStatus.Pending;
            var next = attempt with { OrderId = order.Id, Status = status, ChargedSun = order.ClearedWithoutCharge ? 0 : order.PaidSun };
            if (next != attempt) saved = await journal.SaveReceiptAsync(saved, next).ConfigureAwait(false);
            attempt = next;
            if (order.Confirmed || order.Failed) return order;
            try { await Task.Delay(TimeSpan.FromSeconds(3), timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return order; }
            order = await api.LookupAsync(attempt.AttemptId, credentials, timeout.Token).ConfigureAwait(false);
        }
    }

    private RentalJournal Journal(string owner) => new(paths.MonitoringDatabasePath, owner, Scope);

    private static string AccountId(CatFeeCredentials credentials) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credentials.Key)));
}
