using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class AddressEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverAddressEngine", Guid.NewGuid().ToString("N"));
    private readonly MonitorConfig _watch = new("watch", "fixture", Chain.Tron, "https://example.org", "contract", "address", 6, 100, 1, 30);
    private async Task<ObserverStore> Store()
    {
        var s = new ObserverStore(Path.Combine(_root, "test.db")); s.Initialize(); await s.SaveConnectionAsync(new(Chain.Tron, "https://example.org", "", RequestsPerSecond: 100, PollSeconds: 3, IndexLagSeconds: 5, OverlapSeconds: 30)); await s.AddAsync(_watch); return s;
    }
    [Fact]
    public async Task AddressModeUsesConfiguredAddressWithoutBulkBlockReadsAndAliasesShareQuery()
    {
        var store = await Store(); await store.AddAsync(_watch with { Id = "alias", Label = "alias" });
        var chain = new FakeChain(); var pages = new Pages(); var engine = new MonitorEngine(store, chain, pages);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)); var seen = new HashSet<string>();
        engine.Changed += s => { if (s.State == "按地址监听") seen.Add(s.Id); if (seen.Count == 2) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(stop.Token));
        Assert.Equal(0, chain.BulkReads); Assert.InRange(chain.Heads, 1, 2);
        Assert.Equal(1, pages.HistoricalCalls); Assert.InRange(pages.RecentCalls, 0, 1);
        Assert.Equal("address", pages.Last!.Config.Address); Assert.Equal(2, store.Notices().Count);
    }
    [Fact]
    public async Task StaleChainDataCompletesIndexWindowButDoesNotDeclareSilence()
    {
        var store = await Store(); var engine = new MonitorEngine(store, new FakeChain(stale: true), new Pages());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)); engine.Changed += s => { if (s.State == "补齐历史") stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(stop.Token));
        Assert.Empty(store.Notices()); Assert.Equal("来源数据滞后", Assert.Single(store.AddressQuality()).State);
    }
    [Fact]
    public async Task RecurringQueryShowsLastCompletedCoverageWithoutRepeatingInitialWarning()
    {
        var store = await Store(); var pages = new Pages(); var engine = new MonitorEngine(store, new FakeChain(), pages);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        MonitorSnapshot? updating = null;
        engine.Changed += snapshot =>
        {
            if (snapshot.State == "更新查询中") { updating = snapshot; stop.Cancel(); }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(stop.Token));
        Assert.NotNull(updating); Assert.StartsWith("更新中 · 上次覆盖 ", updating.Silence);
        Assert.Single(store.Notices()); Assert.Single(store.AddressQuality());
    }
    [Fact]
    public async Task RestartResumesPendingPageAndNoSilenceIsIssuedForPartialWindow()
    {
        var store = await Store(); var chain = new FakeChain(); var first = new Pages { Next = "p2" }; var engine = new MonitorEngine(store, chain, first);
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            engine.Changed += s => { if (s.State == "分页补扫") stop.Cancel(); };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(stop.Token));
        }
        Assert.Empty(store.Notices()); Assert.Equal("分页未完成", Assert.Single(store.AddressQuality()).State);
        var resumed = new Pages(); var second = new MonitorEngine(store, chain, resumed);
        using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(15)); second.Changed += s => { if (s.State == "按地址监听") finish.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.RunAsync(finish.Token));
        Assert.Equal("p2", resumed.LastHistorical!.Fingerprint);
        Assert.Equal(first.LastHistorical!.FromUtc, resumed.LastHistorical.FromUtc); Assert.Equal(first.LastHistorical.ToUtc, resumed.LastHistorical.ToUtc); Assert.Single(store.Notices());
    }
    private sealed class Pages : IAddressHistoryReader
    {
        public int HistoricalCalls, RecentCalls; public AddressWindow? Last, LastHistorical; public string? Next;
        public Task<AddressHistoryPage> ReadPageAsync(AddressWindow window, CancellationToken token)
        {
            Last = window;
            if (window.NewestFirst) Interlocked.Increment(ref RecentCalls);
            else { Interlocked.Increment(ref HistoricalCalls); LastHistorical = window; }
            return Task.FromResult(new AddressHistoryPage([], Next, Next == null ? 0 : 1));
        }
    }
    [Fact]
    public async Task DesktopLiveFloorBoundsHistoricalAndRecentAddressRequests()
    {
        var store = await Store(); var chain = new FakeChain();
        var floor = (await chain.ReadHeaderAsync(_watch, 143, default)).TimeUtc;
        store.BeginLiveSession(floor);
        var pages = new Pages(); var engine = new MonitorEngine(store, chain, pages);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        engine.Changed += state => { if (state.State == "按地址监听") stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(stop.Token));
        Assert.True(pages.HistoricalCalls > 0);
        Assert.True(pages.LastHistorical!.FromUtc >= floor);
        Assert.True(pages.Last!.FromUtc >= floor);
        Assert.Empty(store.Notices());
    }
    [Fact]
    public async Task EngineSharesReceiverAndCQueriesAcrossAliasesWithoutExpandingBeyondC()
    {
        var store = await Store(); await store.AddAsync(_watch with { Id = "alias" });
        // Model subscriptions that existed before the fixture transfers, so their new second-hop alerts are eligible.
        using (var c = new SqliteConnection($"Data Source={Path.Combine(_root, "test.db")}"))
        {
            c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE WatchNotificationStarts SET FromUtc=$since";
            cmd.Parameters.AddWithValue("$since", DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds()); cmd.ExecuteNonQuery();
        }
        var chain = new FakeChain(); var history = new FollowPages(); var engine = new MonitorEngine(store, chain, history);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12)); var run = engine.RunAsync(stop.Token);
        try
        {
            while ((!store.Alerts().Any(a => a.Direction == "二层转出") || history.ThirdHopCalls == 0) && !stop.IsCancellationRequested) await Task.Delay(25, stop.Token);
            Assert.Equal(2, store.Alerts().Count(a => a.Direction == "二层转出"));
            AssertSharedLaneCalls(history.RootHistorical, history.RootRecent);
            AssertSharedLaneCalls(history.BHistorical, history.BRecent);
            AssertSharedLaneCalls(history.CHistorical, history.CRecent);
            Assert.Equal(0, history.BeyondCCalls); Assert.Equal(0, chain.BulkReads);
            Assert.Equal(2, store.Configs().Count); Assert.All(store.FollowTargets(), t => Assert.Equal(1, t.Outgoing));
        }
        finally { await stop.CancelAsync(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run); }
    }
    [Fact]
    public async Task EngineAutomaticallyReadsCByDefaultAndNeverExpandsItsRecipient()
    {
        var store = await Store(); var c = TronAddress.FromHex("41" + new string('3', 40));
        var chain = new FakeChain(); var pages = new ExactCPages(c); var engine = new MonitorEngine(store, chain, pages);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15)); var run = engine.RunAsync(stop.Token);
        try
        {
            while (!store.FollowTargets().SelectMany(r => store.FollowPaths(r.Id)).Any(r => r.Observation.Contains("C发生转出")))
                await Task.Delay(25, stop.Token);
            AssertSharedLaneCalls(pages.BHistorical, pages.BRecent); AssertSharedLaneCalls(pages.CHistorical, pages.CRecent);
            Assert.Equal(0, pages.OtherCalls);
            Assert.Single(store.Configs()); Assert.Single(store.TaskParticipation()); Assert.Equal(0, chain.BulkReads);
        }
        finally { await stop.CancelAsync(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run); }
    }
    private static void AssertSharedLaneCalls(int historical, int recent)
    {
        // Both independent lanes may legitimately query a new scope once before either completes.
        Assert.InRange(historical, 0, 1); Assert.InRange(recent, 0, 1); Assert.InRange(historical + recent, 1, 2);
    }
    private sealed class ExactCPages(string c) : IAddressHistoryReader
    {
        private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        public int BHistorical, BRecent, CHistorical, CRecent, OtherCalls;
        public Task<AddressHistoryPage> ReadPageAsync(AddressWindow window, CancellationToken token)
        {
            var from = window.Config.Address;
            var (hash, to, height, time) = from switch
            {
                "address" => ("first", "receiver", 120L, _now - 90000),
                "receiver" => ("second", c, 130L, _now - 60000),
                _ when from == c => ("spent", TronAddress.FromHex("41" + new string('4', 40)), 140L, _now - 30000),
                _ => ("unexpected", "", 140L, _now - 30000)
            };
            if (from == "receiver") { if (window.NewestFirst) Interlocked.Increment(ref BRecent); else Interlocked.Increment(ref BHistorical); }
            else if (from == c) { if (window.NewestFirst) Interlocked.Increment(ref CRecent); else Interlocked.Increment(ref CHistorical); }
            else if (from != "address") Interlocked.Increment(ref OtherCalls);
            Transfer e = new($"{window.Config.Id}:{hash}:0", window.Config.Id, height, $"h{height}", hash, 0, from, to, "1000000", time, 0);
            return Task.FromResult(new AddressHistoryPage(time >= window.FromUtc && time <= window.ToUtc ? [e] : [], null, 1));
        }
    }
    private sealed class FollowPages : IAddressHistoryReader
    {
        private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        public int RootHistorical, RootRecent, BHistorical, BRecent, CHistorical, CRecent, BeyondCCalls;
        public int ThirdHopCalls => CHistorical + CRecent;
        public Task<AddressHistoryPage> ReadPageAsync(AddressWindow window, CancellationToken token)
        {
            var root = window.Config.Address == "address";
            if (window.Config.Address == "destination")
            {
                if (window.NewestFirst) Interlocked.Increment(ref CRecent); else Interlocked.Increment(ref CHistorical);
                return Task.FromResult(new AddressHistoryPage([], null, 0));
            }
            if (!root && window.Config.Address != "receiver")
            { Interlocked.Increment(ref BeyondCCalls); throw new InvalidDataException("C的后续地址不能继续扩展"); }
            if (root) { if (window.NewestFirst) Interlocked.Increment(ref RootRecent); else Interlocked.Increment(ref RootHistorical); }
            else if (window.Config.Address == "receiver") { if (window.NewestFirst) Interlocked.Increment(ref BRecent); else Interlocked.Increment(ref BHistorical); }
            var tx = root ? "first-hop" : "second-hop"; var height = root ? 120 : 130; var time = _now - (root ? 90000 : 60000);
            Transfer e = new($"{window.Config.Id}:{tx}:0", window.Config.Id, height, $"h{height}", tx, 0, root ? "address" : "receiver", root ? "receiver" : "destination", "1000000", time, 0);
            return Task.FromResult(new AddressHistoryPage(time >= window.FromUtc && time <= window.ToUtc ? [e] : [], null, 1));
        }
    }
    private sealed class FakeChain(bool stale = false) : IChainReader
    {
        private readonly long _now = DateTimeOffset.UtcNow.AddHours(stale ? -1 : 0).ToUnixTimeMilliseconds(); public int BulkReads, Heads;
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) { Heads++; return Task.FromResult(150L); }
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token) { BulkReads++; throw new InvalidOperationException("地址模式不能整块扫描"); }
        public Task<BlockHeader> ReadHeaderAsync(MonitorConfig config, long height, CancellationToken token) => Task.FromResult(new BlockHeader(height, $"h{height}", $"h{height - 1}", _now - (150 - height) * 3000));
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
