using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

internal sealed record CatFeeQuote(int Energy, long PriceSun, string Account);
internal sealed class CatFeeQuoteChanged(string message) : Exception(message);

/// <summary>CatFee orders are scoped to an explicitly confirmed ordinary payment and delegate only to its payer.</summary>
internal sealed class CatFeeDirectRental(ApplicationPaths paths, CatFeeApi api, Action<string>? log = null)
{
    private readonly CatFeeCredential _credential = new(paths.ConfigurationDirectory);

    internal async Task<CatFeeQuote> QuoteAsync(long deficit, CancellationToken ct)
    {
        if (deficit is <= 0 or > int.MaxValue) throw new RentalIssue("本笔能量缺口超出 CatFee 支持的范围。");
        var energy = Math.Max(65_000, (int)deficit);
        var credentials = _credential.Read();
        var estimate = api.EstimateAsync(energy, credentials, ct);
        var account = api.BalanceAsync(credentials, ct);
        await Task.WhenAll(estimate, account).ConfigureAwait(false);
        var price = await estimate.ConfigureAwait(false);
        var balance = await account.ConfigureAwait(false);
        if (balance.TrxSun < price && balance.UsdtSun == 0)
            throw new RentalIssue($"CatFee 平台余额不足。预计租金 {UsdtAmount.SunText(price)} TRX，平台余额 {UsdtAmount.SunText(balance.TrxSun)} TRX。");
        return new(energy, price, AccountId(credentials));
    }

    internal async Task<CatFeeOrder> RentAsync(DirectPayment payment, int energy, CatFeeQuote approved, CancellationToken ct)
    {
        var credentials = _credential.Read();
        if (AccountId(credentials) != approved.Account || energy > approved.Energy)
            throw new CatFeeQuoteChanged("CatFee 账户或能量需求已变化，请核对新的报价。");
        var journal = new RentalJournal(paths.MonitoringDatabasePath, payment.Owner, "CatFee.DirectRental");
        var before = await journal.ReadAsync(ct).ConfigureAwait(false);
        var previous = before.Attempt;
        if (previous != null && (previous.Unresolved || (previous.PaymentId == payment.RequestId &&
            previous is not { Status: RentalStatus.Failed, ChargedSun: 0 })))
        {
            if (previous.Account != approved.Account)
                throw new RentalIssue("该主钱包已有 CatFee 订单待核对，请使用下单时的 CatFee 账户。");
            var existing = await FollowOrderAsync(journal, before, previous, credentials, null, ct).ConfigureAwait(false);
            if (previous.PaymentId != payment.RequestId)
                throw new RentalIssue($"前一笔 CatFee 订单 {existing.Id} 已确认，请刷新链上资源后重新确认。");
            CheckCharge(existing, approved);
            return existing;
        }

        var latestPrice = await api.EstimateAsync(energy, credentials, ct).ConfigureAwait(false);
        if (latestPrice > approved.PriceSun)
            throw new CatFeeQuoteChanged($"CatFee 复查报价涨到 {UsdtAmount.SunText(latestPrice)} TRX，请重新核对确认。");
        var attempt = new RentalAttempt(Guid.NewGuid(), payment.RequestId, payment.Owner, energy, approved.PriceSun / 1_000_000m,
            DateTimeOffset.UtcNow, RentalStatus.Sending, Account: approved.Account);
        var saved = await journal.ReplaceAsync(before, attempt, ct).ConfigureAwait(false);
        log?.Invoke($"普通转账 · CatFee 提交租赁 · 编号 {attempt.AttemptId:N} · {energy:N0} 能量");
        CatFeeOrder first;
        try { first = await api.CreateAsync(payment.Owner, energy, attempt.AttemptId, credentials, ct).ConfigureAwait(false); }
        catch (CatFeeRejected error)
        {
            await journal.SaveReceiptAsync(saved, attempt with { Status = RentalStatus.Failed, ChargedSun = 0 }).ConfigureAwait(false);
            throw new RentalIssue(error.Message);
        }
        catch (Exception ex) when (ex is RentalIssue or HttpRequestException or IOException or System.Text.Json.JsonException or OperationCanceledException)
        {
            await journal.SaveReceiptAsync(saved, attempt with { Status = RentalStatus.Unknown }).ConfigureAwait(false);
            throw new RentalIssue($"CatFee 下单结果待核对（编号 {attempt.AttemptId:N}）。{Describe(ex)}");
        }
        var order = await FollowOrderAsync(journal, saved, attempt, credentials, first, ct).ConfigureAwait(false);
        CheckCharge(order, approved);
        return order;
    }

    private async Task<CatFeeOrder> FollowOrderAsync(RentalJournal journal, RentalJournal.Snapshot saved, RentalAttempt attempt,
        CatFeeCredentials credentials, CatFeeOrder? order, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(36));
        while (true)
        {
            if (order == null)
            {
                try { order = await api.LookupAsync(attempt.AttemptId, credentials, timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is RentalIssue or CatFeeRejected or HttpRequestException or IOException
                    or System.Text.Json.JsonException or OperationCanceledException)
                {
                    throw new RentalIssue($"CatFee 订单待核对（编号 {attempt.AttemptId:N}）。{Describe(ex)}");
                }
            }
            if (order.ClientOrderId != attempt.AttemptId.ToString("N") || order.Owner != attempt.Owner || order.Energy != attempt.Energy ||
                (attempt.OrderId.Length > 0 && order.Id != attempt.OrderId))
                throw new RentalIssue("CatFee 返回的订单与已保存的付款钱包或租赁数量不一致，待核对。");
            var status = order.Confirmed ? RentalStatus.Delegated : order.ClearedWithoutCharge ? RentalStatus.Failed : RentalStatus.Pending;
            var next = attempt with { OrderId = order.Id, Status = status, ChargedSun = order.ClearedWithoutCharge ? 0 : order.PaidSun };
            if (next != attempt) saved = await journal.SaveReceiptAsync(saved, next).ConfigureAwait(false);
            attempt = next;
            if (order.Failed) throw new RentalIssue($"CatFee 订单 {order.Id} 未完成（{order.Status} {order.Confirmation}）。");
            if (order.Confirmed)
            {
                log?.Invoke($"普通转账 · CatFee 订单 {order.Id} · 委托已确认" +
                    (order.PaidSun.HasValue ? $" · 实付 {UsdtAmount.SunText(order.PaidSun.Value)} TRX" : " · 金额待核对"));
                return order;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(3), timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw new RentalIssue($"CatFee 订单 {order.Id} 等待链上确认，可再次核对。"); }
            order = null;
        }
    }

    private static void CheckCharge(CatFeeOrder order, CatFeeQuote approved)
    {
        if (order.PaidSun is not { } paid)
            throw new RentalIssue($"CatFee 订单 {order.Id} 已确认，平台扣费仍待核对。");
        if (order.ActivationSun > 0 || paid > approved.PriceSun)
            throw new RentalIssue($"CatFee 订单 {order.Id} 实付 {UsdtAmount.SunText(paid)} TRX，超出确认时的报价或产生了额外激活费。请核对平台订单。");
    }

    private static string AccountId(CatFeeCredentials credentials) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credentials.Key)));

    private static string Describe(Exception ex) => ex is RentalIssue or CatFeeRejected ? ex.Message : "CatFee 连接或平台响应异常。";
}
