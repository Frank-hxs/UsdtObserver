using System.Data.Common;
using System.Collections.Concurrent;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class AddressMonitorEngine(ObserverStore store, IChainReader chain, IAddressHistoryReader history, ReadOnlyRequestDispatcher? requests = null)
{
    private sealed record WorkGroup(MonitorConfig[] Watches, FollowWork? Follow);
    public event Action<MonitorSnapshot>? Changed;
    private readonly ConcurrentDictionary<string, long> _nodeRetry = new();
    private readonly SemaphoreSlim _historyPages = new(1, 1);
    private readonly ConcurrentDictionary<string, int> _failures = new();
    public async Task RunAsync(CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var heads = new ConcurrentDictionary<string, Lazy<Task<long>>>();
        var headers = new ConcurrentDictionary<string, Lazy<Task<BlockHeader>>>();
        var primary = RunLoopAsync(false, heads, headers, stop.Token);
        var follow = RunLoopAsync(true, heads, headers, stop.Token);
        var observation = ObserveLoopAsync(stop.Token);
        var recentRoots = RecentLoopAsync(false, heads, headers, stop.Token);
        var recentFollow = RecentLoopAsync(true, heads, headers, stop.Token);
        var closeout = CloseoutLoopAsync(heads, headers, stop.Token);
        await Task.WhenAny(primary, follow, observation, recentRoots, recentFollow, closeout);
        await stop.CancelAsync(); await Task.WhenAll(primary, follow, observation, recentRoots, recentFollow, closeout);
    }
    private async Task ObserveLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await store.EvaluateCObservationsAsync(token); store.SetObservationRuntimeError(""); }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or FormatException)
            { store.SetObservationRuntimeError(ex.GetType().Name + " · C观察计算重试中，不能据此判定未转出"); }
            await Task.Delay(2000, token);
        }
    }
    private async Task RunLoopAsync(bool followOnly, ConcurrentDictionary<string, Lazy<Task<long>>> heads,
        ConcurrentDictionary<string, Lazy<Task<BlockHeader>>> headers, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var captures = store.CaptureConfigs().Where(c => c.Chain == Chain.Tron).ToDictionary(c => c.Id);
            List<WorkGroup> groups = [];
            if (followOnly)
            {
                try
                {
                    await store.DiscoverFollowLinksAsync(token); await store.QueueCachedFollowAlertsAsync(token);
                    groups.AddRange(store.AutomaticCWork(token: token).Concat(store.FollowWork()).GroupBy(f => f.ScopeId)
                        .Select(g => new WorkGroup([], g.First() with { UntilUtc = g.Max(f => f.UntilUtc) }))); store.SetFollowRuntimeError("");
                }
                catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or FormatException)
                { store.SetFollowRuntimeError(ex.GetType().Name + " · 二层调度正在重试，父任务继续运行"); }
            }
            else groups.AddRange(store.Configs().Where(w => w.Enabled && w.Chain == Chain.Tron)
                .GroupBy(w => (Data: store.DataId(w.Id), w.Address)).Select(g => new WorkGroup(g.ToArray(), null)));
            if (heads.Count > 64) foreach (var key in heads.Keys.Take(32)) heads.TryRemove(key, out _);
            if (headers.Count > 512) foreach (var key in headers.Keys.Take(256)) headers.TryRemove(key, out _);
            await Parallel.ForEachAsync(groups, new ParallelOptions { MaxDegreeOfParallelism = 1, CancellationToken = token }, async (work, ct) =>
            {
                var watches = work.Watches;
                await ProcessAsync(work, watches, ct);
            });
            await Task.Delay(1000, token);

            async Task ProcessAsync(WorkGroup work, MonitorConfig[] watches, CancellationToken ct)
            {
                AddressScope? scope = null; AddressWindow? window = null; string stamp = ""; string nodeStamp = "";
                try
                {
                    scope = work.Follow is { } follow ? store.AddressScope(follow.ScopeId) : await store.EnsureAddressScopeAsync(watches, ct);
                    scope = await store.RestrictAddressSessionAsync(scope, ct);
                    if (work.Follow != null && !store.IsAddressScopeSubscribed(scope.Id)) return;
                    var source = store.Connection(Chain.Tron) ?? throw new InvalidOperationException("请配置统一 TRON 节点");
                    var config = captures[scope.DataId] with { Address = scope.Address, StartBlock = scope.StartBlock };
                    stamp = store.AddressQueryStamp(config, source); nodeStamp = ObserverStore.ConnectionStamp(config);
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var nodeWaiting = _nodeRetry.TryGetValue(nodeStamp, out var retry) && retry > now;
                    if ((scope.ConnectionStamp == stamp && scope.NextAttemptUtc > now) || nodeWaiting)
                    {
                        var normalPoll = !nodeWaiting && scope.State == "Following" && scope.LastError.Length == 0;
                        Emit(watches, scope, normalPoll ? "按地址监听" : "等待调度", normalPoll ? "上个索引窗已完成，等待下一轮查询" : "请求退避中；不会因此判定静默", normalPoll ? "上个窗口已完成" : "等待健康校验", healthy: normalPoll); return;
                    }
                    var generation = now / 30000;
                    var head = await heads.GetOrAdd(nodeStamp + ":" + generation, _ => new(() => chain.GetHeadAsync(config, ct))).Value;
                    store.RememberHead(Chain.Tron, head);
                    Task<BlockHeader> Header(long height) => headers.GetOrAdd(nodeStamp + ":" + height + ":" + generation, _ => new(() => chain.ReadHeaderAsync(config, height, ct))).Value;
                    var tip = await Header(head); var boundary = await Header(Math.Max(1, head - config.Confirmations));
                    if (scope.LastSuccessUtc > 0 && scope.BoundaryHeight > boundary.Height) throw new InvalidDataException("来源确认边界落后于已完成查询");
                    if (scope.StartBlock > boundary.Height) { Emit(watches, scope, "等待起点确认", "配置的起始高度尚未进入确认边界", "等待覆盖"); return; }
                    if (scope.LastSuccessUtc > 0 && scope.BoundaryHeight >= 0 && (await Header(scope.BoundaryHeight)).Hash != scope.BoundaryHash)
                    {
                        await store.InvalidateAddressCaptureAsync(scope.DataId, ct); requests?.InvalidateCache();
                        Emit(watches, store.AddressScope(scope.Id), "重建覆盖", "确认边界变化；旧证据已归档，重新查询地址范围", "等待覆盖"); return;
                    }
                    var starts = store.UninitializedAddressStarts(scope.Id);
                    if (scope.StartUtc == 0 || starts.Count > 0)
                    {
                        var startHeader = await Header(scope.StartBlock); Dictionary<string, long> times = [];
                        foreach (var pair in starts) times[pair.Key] = (await Header(pair.Value)).TimeUtc;
                        await store.InitializeAddressBoundaryAsync(scope.Id, startHeader, times, ct); scope = store.AddressScope(scope.Id);
                    }
                    var safeEnd = boundary.TimeUtc - Math.Clamp(source.IndexLagSeconds, 5, 600) * 1000L;
                    if (work.Follow is { } target) safeEnd = Math.Min(safeEnd, target.UntilUtc);
                    if (safeEnd < scope.StartUtc) { Emit(watches, scope, "等待索引缓冲", "确认边界尚未跨过索引延迟缓冲", "等待覆盖"); return; }
                    window = store.PendingAddressWindow(scope.Id, config, stamp);
                    if (window == null)
                    {
                        var from = Math.Max(scope.StartUtc, scope.CoveredUtc - Math.Clamp(source.OverlapSeconds, 30, 3600) * 1000L);
                        var lag = safeEnd - Math.Max(scope.StartUtc, scope.CoveredUtc);
                        var span = lag > 86400000 ? 86400000L : lag > 3600000 ? 3600000L : 300000L;
                        var to = Math.Min(safeEnd, Math.Max(scope.StartUtc, scope.CoveredUtc) + span);
                        window = new(scope.Id, config, from, to, boundary.Height, boundary.Hash, null, PolicyStamp: stamp);
                        await store.BeginAddressWindowAsync(window, ct);
                    }
                    var previousCoverage = scope.LastSuccessUtc > 0
                        ? $"更新中 · 上次覆盖 {DateTimeOffset.FromUnixTimeMilliseconds(scope.CoveredUtc).ToLocalTime():HH:mm:ss}"
                        : "首次查询中 · 尚无完整覆盖";
                    Emit(watches, scope, scope.LastSuccessUtc > 0 ? "更新查询中" : "首次查询中",
                        $"历史窗口 {DateTimeOffset.FromUnixTimeMilliseconds(window.FromUtc).ToLocalTime():MM-dd HH:mm:ss} → {DateTimeOffset.FromUnixTimeMilliseconds(window.ToUtc).ToLocalTime():MM-dd HH:mm:ss} · 已处理 {window.PageCount} 页；最新确认交易由独立近期通道查询", previousCoverage);
                    await _historyPages.WaitAsync(ct);
                    AddressHistoryPage page;
                    try
                    {
                        if (work.Follow != null && !store.IsAddressScopeSubscribed(scope.Id)) return;
                        page = await history.ReadPageAsync(window, ct);
                    }
                    finally { _historyPages.Release(); }
                    if (page.NextFingerprint == null && (await chain.ReadFreshHeaderAsync(config, window.BoundaryHeight, ct)).Hash != window.BoundaryHash)
                    {
                        await store.InvalidateAddressCaptureAsync(scope.DataId, ct); requests?.InvalidateCache(); return;
                    }
                    var completed = await store.CommitAddressPageAsync(window, page, ct);
                    scope = store.AddressScope(scope.Id);
                    var finishedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var sourceFresh = tip.TimeUtc <= finishedUtc + 120000 && tip.TimeUtc >= finishedUtc - 120000;
                    var healthy = completed && sourceFresh && scope.CoveredUtc >= safeEnd && scope.LastError.Length == 0;
                    if (completed)
                    {
                        foreach (var watch in watches)
                        {
                            await store.AnalyzeRisksAsync(watch, ct);
                            await store.RecordSilenceAsync(watch, store.Position(watch.Id), healthy, ct);
                        }
                    }
                    await store.ScheduleAddressAsync(scope.Id, DateTimeOffset.UtcNow.AddSeconds(healthy ? (work.Follow != null ? Math.Max(store.FollowSettings().PollSeconds, source.PollSeconds) : Math.Clamp(source.PollSeconds, 3, 3600)) : 1).ToUnixTimeMilliseconds(), ct,
                        !completed ? "Paging" : !sourceFresh ? "SourceStale" : healthy ? "Following" : "Backfilling");
                    Emit(watches, scope, healthy ? "按地址监听" : completed ? "补齐历史" : "分页补扫",
                        healthy ? "索引窗已完成；事件经固化回执核验，非全链完整性证明" : "检查点只在全部分页完成后推进",
                        "等待完整分页与健康校验", healthy, head);
                    _failures.TryRemove(scope.Id, out _);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or InvalidOperationException or System.Text.Json.JsonException or KeyNotFoundException or ArgumentException or FormatException or OverflowException or System.Data.Common.DbException or OperationCanceledException)
                {
                    if (scope == null) { foreach (var w in watches) Changed?.Invoke(new(w.Id, w.Label, w.Chain.ToString(), w.Address, "等待配置恢复", -1, 0, ex.GetType().Name, "等待覆盖")); return; }
                    var attempt = _failures.AddOrUpdate(scope.Id, 1, (_, count) => Math.Min(count + 1, 12));
                    var delay = Math.Min(300, Math.Pow(2, attempt)) + Random.Shared.Next(1, 4);
                    if (ex is SourceRequestException source)
                    {
                        if (source.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) delay = Math.Max(delay, 300);
                        if (source.RetryAfter is { } requested) delay = Math.Max(delay, Math.Clamp(requested.TotalSeconds, 0, 86400));
                        if (source.StatusCode == System.Net.HttpStatusCode.BadRequest && window != null) await store.ResetAddressWindowAsync(scope.Id, ct);
                    }
                    if (ex is InvalidDataException && ex.Message.Contains("游标", StringComparison.Ordinal)) await store.ResetAddressWindowAsync(scope.Id, ct);
                    var until = DateTimeOffset.UtcNow.AddSeconds(delay).ToUnixTimeMilliseconds();
                    if (ex is HttpRequestException or OperationCanceledException) _nodeRetry[nodeStamp] = until;
                    await store.AddressFailureAsync(scope.Id, ex is SourceRequestException httpError ? $"HTTP {(int?)httpError.StatusCode} · 检查节点权限、配额或网络" : ex.GetType().Name + " · 数据校验未通过", until, ct, stamp);
                    Emit(watches, store.AddressScope(scope.Id), "自动恢复中", $"{delay:0} 秒后重试；已完成检查点未跨越缺口", "等待健康校验");
                }
            }
        }
    }
    private void Emit(IReadOnlyList<MonitorConfig> watches, AddressScope scope, string state, string detail, string silence, bool healthy = false, long head = 0)
    {
        foreach (var watch in watches)
        {
            var text = silence;
            if (healthy)
            {
                var position = store.Position(watch.Id);
                var remaining = Math.Max(0, (position.AnchorUtc + watch.SilenceSeconds * 1000L - position.TimeUtc + 999) / 1000);
                text = position.AnchorUtc == 0 ? "等待起点覆盖" : remaining > 0 ? $"索引计时中 · 还需 {remaining} 秒覆盖" : "索引窗未见新出账";
            }
            var coverage = scope.LastSuccessUtc > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(scope.CoveredUtc).ToLocalTime().ToString("MM-dd HH:mm:ss") : "等待首次完成";
            var recent = store.RecentAddress(scope.Id);
            var recentText = recent.State == "SourceStale" ? "近期来源链头滞后" : recent.Error.Length > 0 ? "近期查询退避中" : recent.LastCheckedUtc == 0
                ? scope.LastSuccessUtc > 0 && scope.CoveredUtc >= DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds() ? "近期随当前窗口查询" : "等待独立近期查询"
                : recent.State == "Complete"
                ? $"完整至 {DateTimeOffset.FromUnixTimeMilliseconds(recent.CoveredUtc).ToLocalTime():MM-dd HH:mm:ss}"
                : $"首屏已核验 {DateTimeOffset.FromUnixTimeMilliseconds(recent.LastCheckedUtc).ToLocalTime():HH:mm:ss} · 区间未齐";
            Changed?.Invoke(new(watch.Id, watch.Label, watch.Chain.ToString(), watch.Address, state, scope.BoundaryHeight, head > 0 ? head : store.RecentHead(watch.Chain) ?? 0, detail, text, coverage, recentText));
        }
    }
}
