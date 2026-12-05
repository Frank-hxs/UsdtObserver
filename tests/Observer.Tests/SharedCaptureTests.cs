using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class SharedCaptureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverSharedCapture", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "test.db");
    private static string Address(int index) => "0x" + index.ToString("x40");
    private static MonitorConfig Watch(int index, long start = 100, string contract = "contract") => new($"watch{index}", $"观察{index}", Chain.Ethereum, "", contract, Address(index), 6, start, 1, 30);
    private async Task<ObserverStore> Create()
    {
        var store = new ObserverStore(Database); store.Initialize();
        await store.SaveConnectionAsync(new(Chain.Ethereum, "https://example.org", "fixture-unique-api-key-only-once", 102, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        return store;
    }
    private long Scalar(string sql)
    {
        using var c = new SqliteConnection($"Data Source={Database}"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; return (long)cmd.ExecuteScalar()!;
    }
    private static async Task RunUntilFollowing(ObserverStore store, CountingReader reader, int watchCount)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20)); var following = new HashSet<string>();
        var engine = new MonitorEngine(store, reader);
        engine.Changed += s => { if (s.State == "持续监控") following.Add(s.Id); if (following.Count == watchCount) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(stop.Token));
        Assert.Equal(watchCount, following.Count);
    }
    [Fact]
    public async Task TwentyFiveAddressesShareOneHeadOneBlockAndOnePersistedEvent()
    {
        var store = await Create();
        for (var i = 1; i <= 25; i++) await store.AddAsync(Watch(i));
        var reader = new CountingReader(101); await RunUntilFollowing(store, reader, 25);
        Assert.Equal(1, reader.HeadCalls); Assert.Equal(1, reader.Reads[100]);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM Events")); Assert.Single(store.CaptureConfigs());
        Assert.All(store.Configs(), c => { Assert.Equal(100, store.Position(c.Id).Height); Assert.Equal("fixture-unique-api-key-only-once", c.ApiKey); });
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM NodeConnections"));
        using var c = new SqliteConnection($"Data Source={Database}"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT Config FROM Monitors";
        using var r = cmd.ExecuteReader(); while (r.Read()) Assert.DoesNotContain("fixture-unique-api-key-only-once", r.GetString(0));
    }
    [Fact]
    public async Task LiveBlockMonitorReadsOnlyBlocksAtOrAfterLaunch()
    {
        var store = await Create();
        var watch = Watch(1, 10);
        await store.AddAsync(watch);
        var reader = new CountingReader(104);
        var first = await reader.ReadHeaderAsync(watch, 102, default);
        store.BeginLiveSession(first.TimeUtc);
        await RunUntilFollowing(store, reader, 1);
        Assert.Equal(new long[] { 102, 103 }, reader.Reads.Keys.OrderBy(h => h));
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM ScannedBlocks"));
        Assert.True(store.Position(watch.Id).AnchorUtc >= first.TimeUtc);
    }
    [Fact]
    public async Task DifferentContractsShareHeadButKeepSeparateEvents()
    {
        var store = await Create(); await store.AddAsync(Watch(1)); await store.AddAsync(Watch(2, contract: "other-contract"));
        var reader = new CountingReader(101); await RunUntilFollowing(store, reader, 2);
        Assert.Equal(1, reader.HeadCalls); Assert.Equal(2, reader.Reads[100]);
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM Events")); Assert.Equal(2, store.CaptureConfigs().Count);
    }
    [Fact]
    public async Task NodeRateLimitIsSharedAcrossContractsInsteadOfRetryingEachOne()
    {
        var store = await Create(); await store.AddAsync(Watch(1)); await store.AddAsync(Watch(2, contract: "other-contract"));
        var reader = new LimitedReader(); var engine = new MonitorEngine(store, reader);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10)); var reported = new HashSet<string>();
        engine.Changed += s => { reported.Add(s.Id); if (reported.Count == 2) stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(stop.Token));
        Assert.Equal(1, reader.HeadCalls); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Events"));
    }
    [Fact]
    public async Task EarlierWatchFillsOnlyMissingBlockAndReusesCanonicalCache()
    {
        var store = await Create(); await store.AddAsync(Watch(1)); var reader = new CountingReader(102);
        await RunUntilFollowing(store, reader, 1);
        await store.AddAsync(Watch(2, 99));
        await RunUntilFollowing(store, reader, 2);
        Assert.Equal(1, reader.Reads[99]); Assert.Equal(1, reader.Reads[100]); Assert.Equal(1, reader.Reads[101]);
        Assert.Equal(3, Scalar("SELECT COUNT(*) FROM Events"));
        Assert.Equal(101, store.Position("watch1").Height); Assert.Equal(101, store.Position("watch2").Height);
    }
    [Fact]
    public async Task GlobalCredentialUpdateReachesEveryWatchWithoutPerAddressCopies()
    {
        var store = await Create(); await store.AddAsync(Watch(1)); await store.AddAsync(Watch(2));
        await store.SaveConnectionAsync(new(Chain.Ethereum, "https://replacement.example.org", "fixture-rotated-key"));
        Assert.All(store.Configs(), c => { Assert.Equal("fixture-rotated-key", c.ApiKey); Assert.Equal("https://replacement.example.org", c.Endpoint); });
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM NodeConnections"));
    }
    [Fact]
    public async Task SharedDataKeepsIndependentSilenceAnchorsForEachAddress()
    {
        var store = await Create(); var a = Watch(1); var b = Watch(2); await store.AddAsync(a); await store.AddAsync(b);
        Transfer E(long h, long time) => new($"tx{h}", a.Id, h, $"h{h}", $"tx{h}", 0, a.Address, b.Address, "1", time, 0);
        await store.CommitAsync(a, new(100, "h100", "h99", 1000, [E(100, 1000)]), default);
        await store.CommitAsync(a, new(101, "h101", "h100", 41000, [E(101, 41000)]), default);
        Assert.False(await store.RecordSilenceAsync(a, store.Position(a.Id), true, default));
        Assert.True(await store.RecordSilenceAsync(b, store.Position(b.Id), true, default));
        Assert.Equal(b.Id, Assert.Single(store.Notices()).Monitor);
    }
    [Fact]
    public void LegacyDuplicateWatchEventsAreConsolidatedDuringMigration()
    {
        Directory.CreateDirectory(_root);
        using (var c = new SqliteConnection($"Data Source={Database}"))
        {
            c.Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Monitors(Id TEXT PRIMARY KEY,Config TEXT NOT NULL,Height INTEGER NOT NULL DEFAULT -1,Hash TEXT NOT NULL DEFAULT '',TimeUtc INTEGER NOT NULL DEFAULT 0,AnchorUtc INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE Events(Id INTEGER PRIMARY KEY,EventKey TEXT NOT NULL UNIQUE,MonitorId TEXT NOT NULL,Height INTEGER NOT NULL,BlockHash TEXT NOT NULL,TxHash TEXT NOT NULL,Ordinal INTEGER NOT NULL,Sender TEXT NOT NULL,Recipient TEXT NOT NULL,Amount TEXT NOT NULL,TimeUtc INTEGER NOT NULL);
                INSERT INTO Monitors VALUES('watch1',$one,100,'h100',1000,1000),('watch2',$two,100,'h100',1000,1000);
                INSERT INTO Events VALUES(1,'watch1:tx:0','watch1',100,'h100','tx',0,$a,$b,'1',1000),(2,'watch2:tx:0','watch2',100,'h100','tx',0,$a,$b,'1',1000);
                PRAGMA user_version=1;
                """;
            cmd.Parameters.AddWithValue("$one", JsonSerializer.Serialize(Watch(1) with { Endpoint = "https://example.org", ApiKey = "fixture-legacy-key" }));
            cmd.Parameters.AddWithValue("$two", JsonSerializer.Serialize(Watch(2) with { Endpoint = "https://example.org", ApiKey = "fixture-legacy-key" }));
            cmd.Parameters.AddWithValue("$a", Address(1)); cmd.Parameters.AddWithValue("$b", Address(2)); cmd.ExecuteNonQuery();
        }
        var store = new ObserverStore(Database); store.Initialize();
        Assert.Equal(2, store.Configs().Count); Assert.Single(store.CaptureConfigs()); Assert.Single(store.Recent());
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM Events")); Assert.Equal(1, Scalar("SELECT COUNT(*) FROM NodeConnections"));
        Assert.All(store.Configs(), c => Assert.Equal("fixture-legacy-key", c.ApiKey));
    }
    private sealed class CountingReader(long head) : IChainReader
    {
        private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        public int HeadCalls { get; private set; }
        public Dictionary<long, int> Reads { get; } = [];
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) { HeadCalls++; return Task.FromResult(head); }
        public Task<BlockHeader> ReadHeaderAsync(MonitorConfig config, long height, CancellationToken token) => Task.FromResult(new BlockHeader(height, $"h{height}", $"h{height - 1}", _now - (102 - height) * 1000));
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token)
        {
            Reads[height] = Reads.GetValueOrDefault(height) + 1; var time = _now - (102 - height) * 1000;
            return Task.FromResult(new BlockBatch(height, $"h{height}", $"h{height - 1}", time,
                [new($"{config.Id}:tx{height}:0", config.Id, height, $"h{height}", $"tx{height}", 0, Address(1), Address(2), "1", time, 0)]));
        }
    }
    private sealed class LimitedReader : IChainReader
    {
        public int HeadCalls { get; private set; }
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token)
        {
            HeadCalls++; throw new SourceRequestException(System.Net.HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(120));
        }
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token) => throw new InvalidOperationException("限流时不得继续读取区块");
    }
    public void Dispose()
    {
        SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
