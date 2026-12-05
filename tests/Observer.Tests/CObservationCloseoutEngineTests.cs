using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class CObservationCloseoutEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverCloseoutEngine", Guid.NewGuid().ToString("N"));
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static string Address(int value) => TronAddress.FromHex("41" + value.ToString("x40"));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnExpiredRecentLaneAndBlockedHistoryStillFinishTheOriginalObservationWindow(int mode)
    {
        var store = new ObserverStore(Path.Combine(_root, "test.db")); store.Initialize();
        MonitorConfig a = new("a", "fixture", Chain.Tron, "https://example.org", "contract", Address(1), 6, 100, 1);
        await store.AddAsync(a);
        var firstTime = _now - 1000000; var started = firstTime + 1000; var deadline = started + 300000;
        Transfer first = new("a:first:0", a.Id, 100, "h100", "first", 0, a.Address, Address(2), "1000000", firstTime, 0);
        await store.CommitAsync(a, new(100, "h100", "h99", firstTime, [first]), default);
        await store.DiscoverFollowLinksAsync(default, firstTime);
        var b = Assert.Single(store.FollowWork(firstTime)); var scope = store.AddressScope(b.ScopeId);
        AddressWindow initial = new(scope.Id, b.Config, scope.StartUtc, started + 1000, 500, "h500", null);
        Transfer second = new($"{b.Config.Id}:second:0", b.Config.Id, 101, "h101", "second", 0, Address(2), Address(3), "1000000", started, 0);
        await store.BeginAddressWindowAsync(initial, default); await store.CommitAddressPageAsync(initial, new([second], null, 1), default);
        await store.EvaluateCObservationsAsync(default, started + 1);
        await store.EvaluateCObservationsAsync(default, _now);
        Assert.Empty(store.AutomaticCWork(_now, recent: true)); // Older than the ordinary recent lane's five-minute retention.

        var pages = new Pages(a.Address, started, deadline, mode); var engine = new MonitorEngine(store, new Headers(_now), pages);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)); var run = engine.RunAsync(stop.Token);
        try
        {
            await pages.HistoryStarted.Task.WaitAsync(stop.Token);
            if (mode > 0)
            {
                while (true)
                {
                    using var db = new SqliteConnection($"Data Source={store.DatabasePath};Mode=ReadOnly"); db.Open();
                    using var query = db.CreateCommand(); query.CommandText = mode == 1
                        ? "SELECT COUNT(*) FROM CObservationCoverage WHERE State='Partial' AND NextAttemptUtc-LastCheckedUtc>=290000"
                        : "SELECT COUNT(*) FROM CObservationCoverage WHERE State='Waiting' AND Error LIKE 'InvalidDataException%' AND NextAttemptUtc>LastCheckedUtc";
                    if (Convert.ToInt32(query.ExecuteScalar()) == 2) break;
                    await Task.Delay(25, stop.Token);
                }
                if (mode == 1) Assert.Empty(await store.ObservationCloseoutWorkAsync(_now + 240000));
                Assert.Equal(2, (await store.ObservationCloseoutWorkAsync(DateTimeOffset.UtcNow.AddSeconds(305).ToUnixTimeMilliseconds())).Count);
                Assert.DoesNotContain(store.Alerts(), row => row.IsPriorityObservation);
                Assert.Contains(mode == 1 ? "首屏未齐" : "核验退避", Assert.Single(store.FollowPaths(Assert.Single(store.FollowTargets()).Id)).BCoverage);
                Assert.False(run.IsCompleted);
                Assert.False(pages.HistoryCancelled.Task.IsCompleted);
                return;
            }
            while (!store.FollowPaths(Assert.Single(store.FollowTargets()).Id).Any(p => p.Observation.Contains("未见C转出")))
                await Task.Delay(25, stop.Token);
            Assert.False(pages.HistoryCancelled.Task.IsCompleted);
            Assert.Equal(2, pages.CloseoutAddresses.Count); Assert.Contains(Address(2), pages.CloseoutAddresses); Assert.Contains(Address(3), pages.CloseoutAddresses);
            Assert.Single(store.Alerts(), row => row.Kind == "CObservation" && row.IsPriorityObservation);
            Assert.Empty(await store.ObservationCloseoutWorkAsync()); Assert.Single(store.Configs());
            store.ValidateIntegrity();
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.True(pages.HistoryCancelled.Task.IsCompleted);
    }

    private sealed class Pages(string root, long started, long deadline, int mode) : IAddressHistoryReader
    {
        public readonly TaskCompletionSource<bool> HistoryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> HistoryCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> CloseoutAddresses = new();
        public async Task<AddressHistoryPage> ReadPageAsync(AddressWindow window, CancellationToken token)
        {
            if (window.OutgoingOnly)
            {
                Assert.Equal(started, window.FromUtc); Assert.Equal(deadline, window.ToUtc); Assert.True(window.NewestFirst);
                CloseoutAddresses.TryAdd(window.Config.Address, true);
                if (mode == 2) throw new InvalidDataException("节点分页响应不完整");
                return new([], mode == 1 ? "more-pages" : null, mode == 1 ? 1 : 0);
            }
            if (window.Config.Address == root && !window.NewestFirst)
            {
                HistoryStarted.TrySetResult(true);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { HistoryCancelled.TrySetResult(true); throw; }
            }
            return new([], "not-complete", 1); // Ordinary traffic cannot accidentally supply the complete closeout proof.
        }
    }

    private sealed class Headers(long now) : IChainReader
    {
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) => Task.FromResult(1100L);
        public Task<BlockHeader> ReadHeaderAsync(MonitorConfig config, long height, CancellationToken token) =>
            Task.FromResult(new BlockHeader(height, $"h{height}", $"h{height - 1}", now - (1100 - height) * 1000L));
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token) => throw new InvalidOperationException("不允许整块采集");
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
