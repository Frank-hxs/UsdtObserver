using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

/// <summary>
/// 代付任务自动恢复监控：每 30 秒扫一遍未完成任务，按「跳1/跳2」状态决定下一步——
/// 跳1 已确认且匹配地址余额足够 → 只重试跳2；余额不足 → 重做跳1；
/// 平台限流/网络/链上跳内失败 → 30 秒后重试，最多 3 次；平台明确拒绝 → 停止等人工。
/// 成功后停止监控并清空重试计数。
/// </summary>
internal sealed class DisbursementSupervisor(
    DisbursementStore ledger,
    Func<DisbursementRow, DisbursementPaymentWiring?> buildPayment,
    Func<NodeConnection?> node,
    TronTransferClient transfers,
    Action refresh) : IDisposable
{
// 重试次数/间隔来自代付设置（默认 3 次 / 30 秒），这里不再写死。
    private const string UsdtContract = "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t";
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    internal void Start()
    {
        if (_loop == null) _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    public void Dispose() { _stop.Cancel(); }

    private async Task RunAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try { await SweepAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex) { App.LogActivity("自动恢复监控异常 · " + ex.GetType().Name + " · " + ex.Message); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task SweepAsync(CancellationToken token)
    {
        var rows = await ledger.PendingSupervisionAsync(token).ConfigureAwait(false);
        var options = ledger.Settings();
        foreach (var row in rows)
        {
            if (token.IsCancellationRequested) return;
            var (count, nextUtc, lastError) = await ledger.ReadRetryAsync(row.Id, token).ConfigureAwait(false);
            if (count > Math.Max(0, options.RetryMax)) continue;
            if (nextUtc > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) continue;
            if (row.State is DisbursementState.Completed or DisbursementState.Cancelled)
            {
                await ledger.ClearRetryAsync(row.Id, token).ConfigureAwait(false);
                continue;
            }
            var wiring = buildPayment(row);
            if (wiring == null) continue;
            try
            {
                // 跳2 余额判断：跳1 已确认时，匹配地址余额不够就自动重做跳1（用户已允许）。
                if (row.FirstHash.Length > 0 && row.FirstConfirmedUtc > 0 && row.MatchedAddress.Length > 0 && node() is { } n)
                {
                    var balanceSun = await transfers.GetTrc20BalanceAsync(n, UsdtContract, row.MatchedAddress, token).ConfigureAwait(false);
                    if (balanceSun < UsdtAmount.ToSun(row.Amount))
                    {
                        await ledger.ResetFirstAsync(row.Id, token).ConfigureAwait(false);
                        App.LogActivity($"自动恢复 · 任务 #{row.Id} 匹配地址余额不足，重做第一笔（主钱包 → 匹配地址）");
                    }
                }
                var preflight = await wiring.Service.PreflightAsync(row, row.Amount, options.FeeLimitSun, token).ConfigureAwait(false);
                if (preflight.HasError && Definite(preflight.Error))
                {
                    await ledger.SaveRetryAsync(row.Id, Math.Max(0, options.RetryMax) + 1, 0, preflight.Error, token).ConfigureAwait(false);
                    App.LogActivity($"自动恢复 · 任务 #{row.Id} 平台明确拒绝，已停止：{preflight.Error}");
                    refresh();
                    continue;
                }
                var outcome = await Task.Run(() => wiring.Service.ExecuteAsync(row, row.Amount, options.FeeLimitSun, token, preflight), token).ConfigureAwait(false);
                if (outcome.State == DisbursementState.Completed)
                {
                    await ledger.ClearRetryAsync(row.Id, token).ConfigureAwait(false);
                    App.LogActivity($"自动恢复 · 任务 #{row.Id} 已完成");
                    refresh();
                    continue;
                }
                if (Definite(outcome.Message))
                {
                    await ledger.SaveRetryAsync(row.Id, Math.Max(0, options.RetryMax) + 1, 0, outcome.Message, token).ConfigureAwait(false);
                    App.LogActivity($"自动恢复 · 任务 #{row.Id} 明确失败，已停止：{outcome.Message}");
                    refresh();
                    continue;
                }
                var next = count + 1;
                var delay = Math.Max(10, options.RetrySeconds) * 1000L;
                await ledger.SaveRetryAsync(row.Id, next, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + delay, outcome.Message, token).ConfigureAwait(false);
                var cap = Math.Max(0, options.RetryMax);
                App.LogActivity(next > cap
                    ? $"自动恢复 · 任务 #{row.Id} 已用尽 {cap} 次重试，停止（需人工处理）：{outcome.Message}"
                    : $"自动恢复 · 任务 #{row.Id} 第 {next}/{cap} 次重试已排期（{options.RetrySeconds} 秒后）：{outcome.Message}");
                refresh();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                var next = count + 1;
                var delayMs = Math.Max(10, options.RetrySeconds) * 1000L;
                await ledger.SaveRetryAsync(row.Id, next, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + delayMs, ex.Message, token).ConfigureAwait(false);
                App.LogActivity($"自动恢复 · 任务 #{row.Id} 异常 · {ex.GetType().Name} · {ex.Message}");
            }
        }
    }

    /// <summary>平台/链上的明确拒绝：不再自动重试，交给人工（与"限流/超时/跳内失败"区分）。</summary>
    private static bool Definite(string message) =>
        message.Contains("地址无效", StringComparison.Ordinal) || message.Contains("参数", StringComparison.Ordinal) ||
        message.Contains("不支持", StringComparison.Ordinal) || message.Contains("配额", StringComparison.Ordinal) ||
        message.Contains("未加入", StringComparison.Ordinal) || message.Contains("请先在", StringComparison.Ordinal) ||
        message.Contains("无效", StringComparison.Ordinal);
}
