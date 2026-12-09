using System.Globalization;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

// Records new quiet observations in memory (SessionObservationHistory) and matches each new row against
// the own-wallet catalog. Matched rows are promoted to the task ledger as AwaitingConfirmation; pure
// observations stay in the current session.
internal sealed class DisbursementObservationLog(
    ObserverStore observations,
    DisbursementStore ledger,
    Func<string, CancellationToken, Task<DisbursementCandidate?>> match) : IDisposable
{
    private enum LookupResult { NoCandidate, ReadError, Queued, Skipped }
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private volatile string _status = "准备观察";

    internal SessionObservationHistory History { get; } = new(observations.SessionStartUtc > 0
        ? observations.SessionStartUtc : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    public string Status => _status;

    public event Action? Changed;

    public void Start()
    {
        if (_loop == null) _loop = Task.Run(() => RunAsync(_stop.Token));
    }

    private async Task RunAsync(CancellationToken token)
    {
        int retry = 5;
        try
        {
            while (!token.IsCancellationRequested)
            {
                int wait;
                try
                {
                    var options = ledger.Settings();
                    wait = Math.Clamp(options.PollSeconds, 5, 3600);
                    int count = 0;
                    if (options.Enabled)
                    {
                        var captured = History.Capture(observations.StrictQuietPage("", options.WindowMinutes, null, token).Rows, options);
                        count = captured.Count;
                        int misses = 0, failures = 0, queued = 0;
                        foreach (var row in captured)
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                switch (await MatchRowAsync(row, options, token))
                                {
                                    case LookupResult.NoCandidate: misses++; break;
                                    case LookupResult.ReadError: failures++; break;
                                    case LookupResult.Queued: queued++; break;
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                var detail = "任务登记未完成：" + OperationDiagnostics.DatabaseFailure(ex);
                                History.LookupFailed(row.ObservationId, detail);
                                App.LogActivity($"观察 #{row.ObservationId} {detail}");
                                throw;
                            }
                        }
                        if (count > 0) App.LogActivity($"本轮观察 {count} 条 · 待确认 {queued} · 未找到地址 {misses} · 查询出错 {failures} · 跳过 {count - queued - misses - failures}");
                    }
                    _status = options.Enabled ? (count == 0 ? "观察中" : $"观察中 · 本轮新增 {count} 条") : "观察登记已停用";
                    Changed?.Invoke();
                    retry = 5;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    App.Log(ex);
                    App.LogActivity("观察轮询中断 · " + OperationDiagnostics.DatabaseFailure(ex));
                    wait = retry;
                    retry = Math.Min(600, retry * 2);
                    _status = "观察资料暂未读到，稍后重试";
                    Changed?.Invoke();
                }
                await Task.Delay(TimeSpan.FromSeconds(wait), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>匹配一条新观察：后 4 位门槛 + 最长连续后缀优先，同长取注册最早；命中后升格进任务台账，未命中留在本次运行的观察里。</summary>
    /// <summary>「立即加入待办」：不等下一轮观察，把当前可登记的收款观察直接登记成静默代付任务（待确认）。</summary>
    internal async Task<(int Queued, int Misses, int Errors)> EnqueuePendingAsync(CancellationToken token)
    {
        var options = ledger.Settings();
        var captured = History.Capture(observations.StrictQuietPage("", options.WindowMinutes, null, token).Rows, options);
        int queued = 0, misses = 0, errors = 0;
        foreach (var row in captured)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                switch (await MatchRowAsync(row, options, token))
                {
                    case LookupResult.NoCandidate: misses++; break;
                    case LookupResult.ReadError: errors++; break;
                    case LookupResult.Queued: queued++; break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors++;
                var detail = "任务登记未完成：" + OperationDiagnostics.DatabaseFailure(ex);
                History.LookupFailed(row.ObservationId, detail);
                App.LogActivity($"观察 #{row.ObservationId} {detail}");
            }
        }
        App.LogActivity($"立即加入待办 · 检查 {captured.Count} 条 · 已加入 {queued} · 未找到地址 {misses} · 出错 {errors}");
        Changed?.Invoke();
        return (queued, misses, errors);
    }

    private async Task<LookupResult> MatchRowAsync(StrictQuietRow row, DisbursementOptions options, CancellationToken token)
    {
        DisbursementCandidate? candidate;
        try
        {
            candidate = await match(row.C, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var detail = "匹配查询未完成：" + OperationDiagnostics.DatabaseFailure(ex);
            History.LookupFailed(row.ObservationId, detail);
            App.LogActivity($"观察 #{row.ObservationId} {detail}");
            App.Log(ex);
            return LookupResult.ReadError;
        }
        if (candidate == null || candidate.Suffix < 4)
        {
            const string detail = "地址目录查询完成，未返回符合条件的地址。";
            History.LookupFailed(row.ObservationId, detail);
            App.LogActivity($"观察 #{row.ObservationId} · 未匹配 · {detail}");
            return LookupResult.NoCandidate;
        }
        if (!History.IsPending(row.ObservationId)) return LookupResult.Skipped;
        if (!decimal.TryParse(row.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var observed)) return LookupResult.Skipped;
        var planned = options.AmountMode == DisbursementAmountMode.FollowC ? observed * options.FollowPercent / 100m : options.FixedAmount;
        var recorded = await ledger.RecordAsync(row.ObservationId, row.Label, row.C, row.B, UsdtAmount.ToSun(observed),
            UsdtAmount.ToSun(decimal.Round(planned, 6, MidpointRounding.AwayFromZero)), options.AmountMode, token, DisbursementState.Unmatched);
        if (!recorded) return LookupResult.Skipped;
        var taskId = (await Task.Run(() => ledger.FindByObservation(row.ObservationId), token))!.Id;
        await ledger.ApplyMatchAsync(taskId, candidate.Address, candidate.KeyReference, candidate.Suffix,
            candidate.RegisteredUtc, DisbursementState.AwaitingConfirmation, "", token);
        return LookupResult.Queued;
    }

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        if (_loop != null) await _loop;
    }

    public void Dispose() => _stop.Dispose();
}
