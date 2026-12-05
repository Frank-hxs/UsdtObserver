using System.Data.Common;
using System.Collections.Concurrent;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class AddressMonitorEngine
{
    private readonly ConcurrentDictionary<string, int> _closeoutFailures = new();

    private async Task CloseoutLoopAsync(ConcurrentDictionary<string, Lazy<Task<long>>> heads,
        ConcurrentDictionary<string, Lazy<Task<BlockHeader>>> headers, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var groups = await store.ObservationCloseoutWorkAsync(token: token);
                foreach (var group in groups)
                {
                    token.ThrowIfCancellationRequested();
                    await ProbeObservationWindowAsync(group, heads, headers, token);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or FormatException or InvalidOperationException)
            { store.SetObservationCloseoutRuntimeError(ex.GetType().Name + " · 到期窗口核验调度重试中"); }
            await Task.Delay(1000, token);
        }
    }

    private async Task ProbeObservationWindowAsync(CObservationProbe probe, ConcurrentDictionary<string, Lazy<Task<long>>> heads,
        ConcurrentDictionary<string, Lazy<Task<BlockHeader>>> headers, CancellationToken token)
    {
        if (probe.FromUtc < store.SessionStartUtc) return;
        AddressWindow? window = null;
        try
        {
            var scope = store.AddressScope(probe.ScopeId);
            var config = probe.Config with { Address = scope.Address, StartBlock = scope.StartBlock };
            var source = store.Connection(Chain.Tron) ?? throw new InvalidOperationException("请配置统一TRON节点");
            var policy = store.AddressQueryStamp(config, source); var revision = store.CanonicalRevision();
            window = new(scope.Id, config, probe.FromUtc, probe.UntilUtc, -1, "", null, PolicyStamp: policy, NewestFirst: true, Revision: revision, OutgoingOnly: true);
            await store.RefreshObservationProbesAsync(probe.ObservationIds, token);
            if (!probe.ObservationIds.Any(id => store.IsObservationProbePending(id, window))) return;
            var node = ObserverStore.ConnectionStamp(config); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_nodeRetry.TryGetValue(node, out var retry) && retry > now)
            { await ScheduleAsync(retry, "Waiting", "节点正在共享退避，观察窗口尚未核验"); return; }
            await ScheduleAsync(now + 60000L, "Querying", "");
            // A slow busy address must yield rather than occupy the entire closeout lane indefinitely.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token); budget.CancelAfter(TimeSpan.FromSeconds(60));
            var queryToken = budget.Token; var generation = now / 30000;
            // Shared cached requests use the engine lifetime token; a per-probe timeout must not poison other lanes' shared promises.
            var headTask = heads.GetOrAdd(node + ":" + generation, _ => new(() => chain.GetHeadAsync(config, token))).Value;
            var head = await headTask.WaitAsync(queryToken);
            Task<BlockHeader> Header(long height) => headers.GetOrAdd(node + ":" + height + ":" + generation,
                _ => new(() => chain.ReadHeaderAsync(config, height, token))).Value.WaitAsync(queryToken);
            var tip = await Header(head); var boundary = await Header(Math.Max(1, head - config.Confirmations));
            var safeEnd = boundary.TimeUtc - Math.Clamp(source.IndexLagSeconds, 5, 600) * 1000L;
            if (safeEnd < probe.UntilUtc || boundary.Height < scope.StartBlock)
            { await ScheduleAsync(DateTimeOffset.UtcNow.AddSeconds(source.PollSeconds).ToUnixTimeMilliseconds(), "AwaitingBoundary", "确认与索引安全边界尚未覆盖观察截止"); return; }
            var starts = store.UninitializedAddressStarts(scope.Id);
            if (scope.StartUtc == 0 || starts.Count > 0)
            {
                Dictionary<string, long> times = [];
                foreach (var pair in starts) times[pair.Key] = (await Header(pair.Value)).TimeUtc;
                await store.InitializeAddressBoundaryAsync(scope.Id, await Header(scope.StartBlock), times, queryToken);
                scope = store.AddressScope(scope.Id); config = config with { StartBlock = scope.StartBlock };
            }
            window = window with { Config = config, BoundaryHeight = boundary.Height, BoundaryHash = boundary.Hash };
            await store.RefreshObservationProbesAsync(probe.ObservationIds, queryToken);
            if (!probe.ObservationIds.Any(id => store.IsObservationProbePending(id, window))) return;
            var page = await history.ReadPageAsync(window, queryToken);
            if ((await chain.ReadFreshHeaderAsync(config, boundary.Height, queryToken)).Hash != boundary.Hash)
            { await store.InvalidateAddressCaptureAsync(scope.DataId, token); requests?.InvalidateCache(); return; }
            var finished = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var fresh = tip.TimeUtc >= finished - 120000L && tip.TimeUtc <= finished + 120000L;
            window = window with { SourceFresh = fresh };
            foreach (var id in probe.ObservationIds)
            {
                if (!store.IsObservationProbePending(id, window)) continue;
                try { await store.CommitObservationPageAsync(id, window, page, queryToken); }
                catch (InvalidOperationException) when (!store.IsObservationProbePending(id, window)) { }
            }
            await store.RefreshObservationProbesAsync(probe.ObservationIds, queryToken);
            var delay = Math.Max(source.PollSeconds, store.FollowSettings().PollSeconds);
            // This bounded probe cannot certify a paginated window. Let history advance instead
            // of repeatedly spending quota on the same first page at the normal live cadence.
            if (fresh && page.NextFingerprint != null) delay = Math.Max(delay, 300);
            await ScheduleAsync(DateTimeOffset.UtcNow.AddSeconds(delay).ToUnixTimeMilliseconds(),
                !fresh ? "SourceStale" : page.NextFingerprint != null ? "Partial" : null,
                !fresh ? "来源链头时间滞后，不能证明观察窗口完整" : page.NextFingerprint != null ? "收尾首屏已核验但仍有后续页，继续历史补查" : "");
            store.SetObservationCloseoutRuntimeError(""); _closeoutFailures.TryRemove(probe.ScopeId, out _);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or InvalidOperationException or System.Text.Json.JsonException or
            KeyNotFoundException or ArgumentException or FormatException or OverflowException or System.Data.Common.DbException or OperationCanceledException)
        {
            store.SetObservationCloseoutRuntimeError(ex.GetType().Name + " · 到期窗口尚未核验，将自动重试");
            if (window == null) return;
            var attempt = _closeoutFailures.AddOrUpdate(probe.ScopeId, 1, (_, value) => Math.Min(value + 1, 8));
            var delay = Math.Max(10, Math.Min(300, 1 << attempt));
            if (ex is SourceRequestException response)
            {
                if (response.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized) delay = 300;
                if (response.RetryAfter is { } requested) delay = (int)Math.Max(delay, Math.Clamp(requested.TotalSeconds, 1, 86400));
            }
            await ScheduleAsync(DateTimeOffset.UtcNow.AddSeconds(delay).ToUnixTimeMilliseconds(), "Waiting", ex.GetType().Name + " · 到期核验重试中");
        }

        async Task ScheduleAsync(long next, string? state, string error)
        {
            if (window == null) return;
            foreach (var id in probe.ObservationIds)
                await store.ScheduleObservationProbeAsync(id, window, next, state, error, token);
        }
    }
}
