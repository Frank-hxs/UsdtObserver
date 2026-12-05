using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class AutomationTests
{
    [Fact] public void VerificationUsesRequestedRuntime() => Assert.Equal(9, Environment.Version.Major);
    [Fact]
    public async Task EngineAutonomouslyScansWithoutManualNextBlock()
    {
        var root = Path.Combine(Path.GetTempPath(), "ObserverEngineTests", Guid.NewGuid().ToString("N"));
        var store = new ObserverStore(Path.Combine(root, "test.db")); store.Initialize();
        var c = new MonitorConfig("a", "test", Chain.Tron, "https://example.org", "contract", "address", 6, 100, 20);
        await store.AddAsync(c);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var engine = new MonitorEngine(store, new Reader());
        var sawFollowing = false;
        engine.Changed += s => { if (s.State == "持续监控") { sawFollowing = true; stop.Cancel(); } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RunAsync(stop.Token));
        Assert.True(sawFollowing); Assert.Equal(130, store.Position("a").Height);
    }
    private sealed class Reader : IChainReader
    {
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) => Task.FromResult(150L);
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token) => Task.FromResult(new BlockBatch(height, $"hash{height}", $"hash{height - 1}", DateTimeOffset.UtcNow.AddSeconds(-150 + height).ToUnixTimeMilliseconds(), []));
    }
}
