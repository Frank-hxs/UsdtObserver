using System.Net;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class EngineRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverEngineRecovery", Guid.NewGuid().ToString("N"));
    private readonly MonitorConfig _config = new("watch", "fixture", Chain.Tron, "https://example.org", "contract", "address", 6, 100, 1, 30);
    private ObserverStore Create()
    {
        var store = new ObserverStore(Path.Combine(_root, "test.db")); store.Initialize(); return store;
    }
    [Fact]
    public async Task ReorganizationAutomaticallyReplaysOnlyForkAndCorrectsOldNotice()
    {
        var store = Create(); await store.AddAsync(_config);
        var reader = new ForkReader(); var engine = new MonitorEngine(store, reader);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sawRecovery = false;
        engine.Changed += s =>
        {
            if (s.State == "重组校验") sawRecovery = true;
            if (s.State == "持续监控")
            {
                if (!reader.Fork) reader.Fork = true;
                else stop.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(stop.Token));
        Assert.True(sawRecovery); Assert.Equal("fork101", store.Position("watch").Hash);
        Assert.Contains(store.Recent(), e => e.Hash == "replacement"); Assert.DoesNotContain(store.Recent(), e => e.Hash == "old");
        Assert.Equal("已失效 · 链回滚", Assert.Single(store.Notices()).State);
        Assert.Equal(1, reader.BaseBlockReads);
    }
    [Fact]
    public async Task UpdatingCredentialBypassesOldRetryAfterWithoutRestart()
    {
        var store = Create(); await store.AddAsync(_config);
        var reader = new CredentialReader(); var engine = new MonitorEngine(store, reader);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var failure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Changed += s => { if (s.State == "自动恢复中") failure.TrySetResult(); if (s.State == "持续监控") stop.Cancel(); };
        var run = engine.RunAsync(stop.Token);
        await failure.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await store.SaveConnectionAsync(new(_config.Chain, _config.Endpoint, "fixture-updated-key"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(100, store.Position("watch").Height); Assert.Equal(1, reader.Failures); Assert.True(reader.Successes > 0);
    }
    [Fact]
    public async Task MalformedSourceDoesNotStopAnotherMonitor()
    {
        var store = Create(); await store.AddAsync(_config with { Id = "bad", Contract = "bad-contract" }); await store.AddAsync(_config);
        var reader = new IsolatedReader(); var engine = new MonitorEngine(store, reader);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sawFailure = false;
        engine.Changed += s => { if (s.Id == "bad" && s.State == "自动恢复中") sawFailure = true; if (s.Id == "watch" && s.State == "持续监控") stop.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(stop.Token));
        Assert.True(sawFailure); Assert.Equal(-1, store.Position("bad").Height); Assert.Equal(100, store.Position("watch").Height);
    }
    private sealed class ForkReader : IChainReader
    {
        private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        public bool Fork { get; set; }
        public int BaseBlockReads { get; private set; }
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) => Task.FromResult(102L);
        public Task<BlockHeader> ReadHeaderAsync(MonitorConfig config, long height, CancellationToken token) => Task.FromResult(new BlockHeader(height, Fork && height == 101 ? "fork101" : $"h{height}", $"h{height - 1}", _now - 40000));
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token)
        {
            if (height == 100) BaseBlockReads++;
            var isFork = Fork && height == 101;
            var time = _now - (height == 100 ? 120000 : isFork ? 20000 : 40000);
            var hash = isFork ? "fork101" : $"h{height}";
            var tx = height == 100 ? "first" : isFork ? "replacement" : "old";
            return Task.FromResult(new BlockBatch(height, hash, $"h{height - 1}", time,
                [new($"{config.Id}:{tx}:0", config.Id, height, hash, tx, 0, height == 100 || isFork ? "address" : "middle", height == 100 ? "middle" : "recipient", "1", time, 0)]));
        }
    }
    private sealed class CredentialReader : IChainReader
    {
        public int Failures { get; private set; }
        public int Successes { get; private set; }
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token)
        {
            if (config.ApiKey.Length == 0) { Failures++; throw new SourceRequestException(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(120)); }
            Successes++; return Task.FromResult(101L);
        }
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token) => Task.FromResult(new BlockBatch(height, "h100", "h99", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), []));
    }
    private sealed class IsolatedReader : IChainReader
    {
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) => Task.FromResult(101L);
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token) => config.Contract == "bad-contract" ? throw new KeyNotFoundException("incomplete JSON") : Task.FromResult(new BlockBatch(height, "h100", "h99", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), []));
    }
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
