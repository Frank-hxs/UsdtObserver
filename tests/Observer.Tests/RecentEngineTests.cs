using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class RecentEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverRecentEngine", Guid.NewGuid().ToString("N"));
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static string Address(char hex) => TronAddress.FromHex("41" + new string(hex, 40));
    private MonitorConfig Watch => new("watch", "自有A", Chain.Tron, "https://example.org", "contract", Address('1'), 6, 100, 1);
    private string Database => Path.Combine(_root, "test.db");

    private async Task<ObserverStore> Create(bool alias = false)
    {
        var store = new ObserverStore(Database); store.Initialize();
        // A long poll interval makes each expected first query distinguishable from a normal later poll.
        await store.SaveConnectionAsync(new(Chain.Tron, "https://example.org", "", RequestsPerSecond: 100,
            PollSeconds: 3600, IndexLagSeconds: 5, OverlapSeconds: 30));
        await store.AddAsync(Watch);
        if (alias) await store.AddAsync(Watch with { Id = "alias", Label = "同址任务" });
        using var db = new SqliteConnection($"Data Source={Database}"); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE WatchNotificationStarts SET FromUtc=$since";
        cmd.Parameters.AddWithValue("$since", _now - 300000); cmd.ExecuteNonQuery();
        return store;
    }

    private static async Task Until(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(20, token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LatestVerifiedPagePublishesWhileHistoricalRequestIsStillBlocked(bool malformedOnce)
    {
        var store = await Create(); var pages = new BlockingHistory(_now, partialRecent: true, malformedOnce: malformedOnce);
        var chain = new Headers(_now); var engine = new MonitorEngine(store, chain, pages);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)); var run = engine.RunAsync(stop.Token);
        try
        {
            await pages.HistoricalRootStarted.Task.WaitAsync(stop.Token);
            await Until(() => store.Alerts().Any(a => a.Hash == "recent-first"), stop.Token);
            var historical = pages.HistoricalRootWindow!; var scope = store.AddressScope(historical.ScopeId);
            Assert.False(pages.ReleaseHistory.Task.IsCompleted);
            Assert.False(pages.HistoricalRootCancelled.Task.IsCompleted);
            Assert.Equal(_now - 3600000 - 1, scope.CoveredUtc); Assert.Equal(0, scope.LastSuccessUtc);
            Assert.NotNull(store.PendingAddressWindow(scope.Id, historical.Config, historical.PolicyStamp));
            Assert.Equal(0, store.PendingAddressWindow(scope.Id, historical.Config, historical.PolicyStamp)!.PageCount);
            var recent = store.RecentAddress(scope.Id);
            Assert.Equal("Partial", recent.State); Assert.Equal(0, recent.LastCompleteUtc);
            Assert.True(recent.LastCheckedUtc > 0);
            Assert.Equal("recent-first", Assert.Single(store.SearchTransactions(new(WatchId: Watch.Id)).Rows).Hash);
            Assert.Single(store.Alerts(), a => a.Hash == "recent-first" && a.Direction == "转出");
            Assert.Equal(1, pages.HistoricalRootCalls); Assert.Equal(0, chain.BulkReads);
            Assert.Equal(malformedOnce ? 2 : 1, pages.RecentRootCalls); Assert.False(run.IsCompleted);
            Assert.Empty(store.Notices()); store.ValidateIntegrity();
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.True(pages.HistoricalRootCancelled.Task.IsCompleted);
    }

    [Fact]
    public async Task RecentRootTransferCreatesSharedBAndCFollowBeforeRootHistoryCompletes()
    {
        var store = await Create(alias: true); var pages = new BlockingHistory(_now, partialRecent: false, includeSecondHop: true);
        var chain = new Headers(_now); var engine = new MonitorEngine(store, chain, pages);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)); var run = engine.RunAsync(stop.Token);
        try
        {
            await pages.HistoricalRootStarted.Task.WaitAsync(stop.Token);
            await Until(() => store.Alerts().Count(a => a.Direction == "二层转出" && a.Hash == "recent-second") == 2, stop.Token);
            await Until(() => pages.RecentCCalls > 0, stop.Token);
            Assert.False(pages.ReleaseHistory.Task.IsCompleted); Assert.False(pages.HistoricalRootCancelled.Task.IsCompleted);
            Assert.Equal(1, pages.HistoricalRootCalls); Assert.Equal(1, pages.RecentRootCalls);
            // One B query per lane is legitimate; two aliases must never fan it out to two queries in either lane.
            Assert.InRange(pages.HistoricalBCalls, 0, 1); Assert.InRange(pages.RecentBCalls, 0, 1);
            Assert.True(pages.HistoricalBCalls + pages.RecentBCalls >= 1); Assert.Equal(0, pages.OtherAddressCalls);
            Assert.Equal(1, pages.RecentCCalls); Assert.Equal(0, pages.HistoricalCCalls);
            Assert.Equal(2, store.Configs().Count); Assert.Equal(2, store.TaskParticipation().Count);
            Assert.Equal(2, store.FollowTargets().Count);
            Assert.All(store.FollowTargets(), row => Assert.Equal(1, row.Outgoing));
            Assert.Equal(2, store.Alerts().Count(a => a.Hash == "recent-first" && a.Direction == "转出"));
            var scope = store.AddressScope(pages.HistoricalRootWindow!.ScopeId);
            Assert.Equal(_now - 3600000 - 1, scope.CoveredUtc); Assert.Equal(0, chain.BulkReads);
            store.ValidateIntegrity();
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    private sealed class BlockingHistory(long now, bool partialRecent, bool includeSecondHop = false, bool malformedOnce = false) : IAddressHistoryReader
    {
        public readonly TaskCompletionSource<bool> HistoricalRootStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> HistoricalRootCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> ReleaseHistory = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AddressWindow? HistoricalRootWindow;
        public int HistoricalRootCalls, RecentRootCalls, HistoricalBCalls, RecentBCalls, HistoricalCCalls, RecentCCalls, OtherAddressCalls;

        public async Task<AddressHistoryPage> ReadPageAsync(AddressWindow window, CancellationToken token)
        {
            var address = window.Config.Address;
            if (address == Address('1') && !window.NewestFirst)
            {
                Interlocked.Increment(ref HistoricalRootCalls); HistoricalRootWindow = window;
                HistoricalRootStarted.TrySetResult(true);
                try { await ReleaseHistory.Task.WaitAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { HistoricalRootCancelled.TrySetResult(true); throw; }
                return new([], null, 0);
            }
            if (address == Address('1'))
            {
                var attempt = Interlocked.Increment(ref RecentRootCalls); Assert.Null(window.Fingerprint);
                if (malformedOnce && attempt == 1) throw new InvalidDataException("索引响应不完整");
                var firstTime = now - 60000;
                Transfer first = new($"{window.Config.Id}:recent-first:0", window.Config.Id, 1280, "h1280", "recent-first", 0,
                    Address('1'), Address('2'), "1000000", firstTime, 0);
                Assert.InRange(first.TimeUtc, window.FromUtc, window.ToUtc);
                return new([first], partialRecent ? "remaining-older-records" : null, 1);
            }
            if (address == Address('2'))
            {
                if (window.NewestFirst) Interlocked.Increment(ref RecentBCalls); else Interlocked.Increment(ref HistoricalBCalls);
                if (!includeSecondHop) return new([], null, 0);
                Transfer second = new($"{window.Config.Id}:recent-second:0", window.Config.Id, 1290, "h1290", "recent-second", 0,
                    Address('2'), Address('3'), "1000000", now - 30000, 0);
                return new(second.TimeUtc >= window.FromUtc && second.TimeUtc <= window.ToUtc ? [second] : [], null, 1);
            }
            if (address == Address('3'))
            {
                if (window.NewestFirst) Interlocked.Increment(ref RecentCCalls); else Interlocked.Increment(ref HistoricalCCalls);
                return new([], null, 0);
            }
            Interlocked.Increment(ref OtherAddressCalls); return new([], null, 0);
        }
    }

    private sealed class Headers(long now) : IChainReader
    {
        public int BulkReads;
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) => Task.FromResult(1300L);
        public Task<BlockHeader> ReadHeaderAsync(MonitorConfig config, long height, CancellationToken token) =>
            Task.FromResult(new BlockHeader(height, $"h{height}", $"h{height - 1}", now - (1300 - height) * 3000));
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token)
        {
            Interlocked.Increment(ref BulkReads); throw new InvalidOperationException("近期监听不应整块扫描");
        }
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
