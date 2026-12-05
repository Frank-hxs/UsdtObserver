using System.Data.Common;
using System.Collections.Concurrent;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class AddressMonitorEngine
{
    private const long RecentLookback = 300000L;
    private readonly ConcurrentDictionary<string, int> _recentFailures = new();

    private async Task RecentLoopAsync(bool followOnly, ConcurrentDictionary<string, Lazy<Task<long>>> heads,
        ConcurrentDictionary<string, Lazy<Task<BlockHeader>>> headers, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (heads.Count > 64) foreach (var key in heads.Keys.Take(32)) heads.TryRemove(key, out _);
                if (headers.Count > 512) foreach (var key in headers.Keys.Take(256)) headers.TryRemove(key, out _);
                var captures = store.CaptureConfigs().Where(c => c.Chain == Chain.Tron).ToDictionary(c => c.Id);
                var groups = followOnly
                    ? store.AutomaticCWork(token: token, recent: true).Concat(store.FollowWork(recent: true))
                        .GroupBy(w => w.ScopeId).Select(g => new WorkGroup([], g.First() with { UntilUtc = g.Max(w => w.UntilUtc) })).ToArray()
                    : store.Configs().Where(w => w.Enabled && w.Chain == Chain.Tron)
                        .GroupBy(w => (Data: store.DataId(w.Id), w.Address)).Select(g => new WorkGroup(g.ToArray(), null)).ToArray();
                foreach (var work in groups)
                {
                    token.ThrowIfCancellationRequested();
                    await ProbeRecentAsync(work, captures, heads, headers, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or FormatException or InvalidOperationException)
            { store.SetRecentRuntimeError(ex.GetType().Name + " · 近期通道调度重试中"); }
            await Task.Delay(1000, token);
        }
    }

    private async Task ProbeRecentAsync(WorkGroup work, IReadOnlyDictionary<string, MonitorConfig> captures,
        ConcurrentDictionary<string, Lazy<Task<long>>> heads, ConcurrentDictionary<string, Lazy<Task<BlockHeader>>> headers, CancellationToken token)
    {
        AddressScope? scope = null; string stamp = "";
        try
        {
            scope = work.Follow is { } follow ? store.AddressScope(follow.ScopeId) : await store.EnsureAddressScopeAsync(work.Watches, token);
            scope = await store.RestrictAddressSessionAsync(scope, token);
            if (work.Follow != null && !store.IsAddressScopeSubscribed(scope.Id)) return;
            var config = captures[scope.DataId] with { Address = scope.Address, StartBlock = scope.StartBlock };
            var source = store.Connection(Chain.Tron) ?? throw new InvalidOperationException("请配置统一TRON节点");
            stamp = store.AddressQueryStamp(config, source); var recent = store.RecentAddress(scope.Id);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var node = ObserverStore.ConnectionStamp(config);
            if (recent.ConnectionStamp == stamp && recent.NextAttemptUtc > now || _nodeRetry.TryGetValue(node, out var retry) && retry > now) return;
            var revision = store.CanonicalRevision(); var generation = now / 30000;
            var head = await heads.GetOrAdd(node + ":" + generation, _ => new(() => chain.GetHeadAsync(config, token))).Value;
            Task<BlockHeader> Header(long height) => headers.GetOrAdd(node + ":" + height + ":" + generation, _ => new(() => chain.ReadHeaderAsync(config, height, token))).Value;
            var tip = await Header(head);
            var boundary = await Header(Math.Max(1, head - config.Confirmations));
            if (scope.StartBlock > boundary.Height) return;
            var starts = store.UninitializedAddressStarts(scope.Id);
            if (scope.StartUtc == 0 || starts.Count > 0)
            {
                Dictionary<string, long> times = [];
                foreach (var pair in starts) times[pair.Key] = (await Header(pair.Value)).TimeUtc;
                await store.InitializeAddressBoundaryAsync(scope.Id, await Header(scope.StartBlock), times, token); scope = store.AddressScope(scope.Id);
            }
            var end = boundary.TimeUtc - Math.Clamp(source.IndexLagSeconds, 5, 600) * 1000L;
            if (work.Follow is { } target) end = Math.Min(end, target.UntilUtc);
            if (end < scope.StartUtc) return;
            var pending = store.PendingAddressWindow(scope.Id, config, stamp);
            // A caught-up ordinary window already serves current traffic. Avoid duplicating that request.
            if (scope.LastSuccessUtc > 0 && scope.LastError.Length == 0 && scope.ConnectionStamp == stamp &&
                scope.CoveredUtc >= end - RecentLookback && pending == null) return;
            if (recent.BoundaryHeight > boundary.Height) throw new InvalidDataException("近期确认边界落后");
            if (recent.BoundaryHeight >= 0 && recent.BoundaryHash.Length > 0 && (await Header(recent.BoundaryHeight)).Hash != recent.BoundaryHash)
            {
                await store.InvalidateAddressCaptureAsync(scope.DataId, token); requests?.InvalidateCache(); return;
            }
            var window = new AddressWindow(scope.Id, config, Math.Max(scope.StartUtc, end - RecentLookback), end,
                boundary.Height, boundary.Hash, null, PolicyStamp: stamp, NewestFirst: true, Revision: revision);
            if (work.Follow != null && !store.IsAddressScopeSubscribed(scope.Id)) return;
            var page = await history.ReadPageAsync(window, token);
            // Recent pages publish positive evidence immediately, so every page needs a fresh boundary check.
            if ((await chain.ReadFreshHeaderAsync(config, boundary.Height, token)).Hash != boundary.Hash)
            {
                await store.InvalidateAddressCaptureAsync(scope.DataId, token); requests?.InvalidateCache(); return;
            }
            var finished = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var sourceFresh = tip.TimeUtc >= finished - 120000 && tip.TimeUtc <= finished + 120000;
            await store.CommitRecentPageAsync(window with { SourceFresh = sourceFresh }, page, token);
            store.SetRecentRuntimeError("");
            await store.DiscoverRecentFollowLinksAsync(scope.DataId, page.Events, token);
            var poll = work.Follow == null ? Math.Clamp(source.PollSeconds, 3, 3600) : Math.Max(source.PollSeconds, store.FollowSettings().PollSeconds);
            await store.ScheduleRecentAddressAsync(scope.Id, DateTimeOffset.UtcNow.AddSeconds(poll).ToUnixTimeMilliseconds(), token);
            Emit(work.Watches, store.AddressScope(scope.Id), sourceFresh ? "近期优先监听" : "近期来源滞后",
                !sourceFresh ? "来源链头时间滞后；已核验记录仍保留，不能证明近期无转出" : page.NextFingerprint == null ? "近期查询区间已完整核验" : "最新首屏已核验并发布；该近期区间仍有后续页，不能判断无转出",
                "历史与近期覆盖分别校验", head: head);
            _recentFailures.TryRemove(scope.Id, out _);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or InvalidOperationException or System.Text.Json.JsonException or KeyNotFoundException or ArgumentException or FormatException or OverflowException or System.Data.Common.DbException or OperationCanceledException)
        {
            if (scope == null) return;
            var attempt = _recentFailures.AddOrUpdate(scope.Id, 1, (_, value) => Math.Min(value + 1, 8));
            var delay = Math.Min(300, 1 << attempt);
            if (ex is SourceRequestException response)
            {
                if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized) delay = 300;
                if (response.RetryAfter is { } requested) delay = (int)Math.Max(delay, Math.Clamp(requested.TotalSeconds, 1, 86400));
            }
            await store.ScheduleRecentAddressAsync(scope.Id, DateTimeOffset.UtcNow.AddSeconds(delay).ToUnixTimeMilliseconds(), token,
                "Waiting", ex.GetType().Name + " · 近期查询重试中", stamp);
            Emit(work.Watches, store.AddressScope(scope.Id), "近期查询重试", $"近期通道 {delay} 秒后重试；历史覆盖不因此推进", "等待近期核验");
        }
    }
}
