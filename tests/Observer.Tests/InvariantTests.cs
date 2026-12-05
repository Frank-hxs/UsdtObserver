using System.Numerics;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class InvariantTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverTests", Guid.NewGuid().ToString("N"));
    private readonly MonitorConfig _config = new("test", "test", Chain.Ethereum, "https://example.org", "0x" + new string('a', 40), "0x" + new string('b', 40), 6, 100);
    private ObserverStore Create()
    {
        var store = new ObserverStore(Path.Combine(_root, "test.db")); store.Initialize(); store.AddAsync(_config).GetAwaiter().GetResult(); return store;
    }
    private BlockBatch Block(long height, string hash, string parent, long time, string amount = "1000001") =>
        new(height, hash, parent, time, [new($"test:tx{height}:0", "test", height, hash, $"tx{height}", 0, _config.Address, "0x" + new string('c', 40), amount, time)]);
    [Fact]
    public void Uint256RoundTripsWithoutPrecisionLoss()
    {
        var max = (BigInteger.Pow(2, 256) - 1).ToString(); Assert.Equal(max, Amount.Parse(max).ToString());
        Assert.Equal("1.000001", Amount.Format("1000001", 6)); Assert.Equal("0", Amount.Format("0", 18));
        Assert.Throws<FormatException>(() => Amount.Parse(BigInteger.Pow(2, 256).ToString()));
        Assert.Throws<FormatException>(() => Amount.Parse("-1"));
    }
    [Fact] public void IdenticalAddressesAreNotSimilarityFindings() => Assert.Equal(0, AddressRules.CommonSuffix("abc1234", "abc1234"));
    [Fact] public void SuffixRequiresConsecutiveCharacters() => Assert.Equal(4, AddressRules.CommonSuffix("aaa1234", "bbb1234"));
    [Theory]
    [InlineData(false, 500000, false)]
    [InlineData(true, 300999, false)]
    [InlineData(true, 301000, true)]
    public void SilenceRequiresCoverage(bool healthy, long boundary, bool expected) => Assert.Equal(expected, SilenceRule.IsEligible(1000, boundary, 300, healthy));
    [Fact]
    public void TronChecksumRoundTrip()
    {
        const string address = "TetherInvalid";
        Assert.Throws<FormatException>(() => TronAddress.ToHex(address));
        var hex = "41" + new string('1', 40); Assert.Equal(hex, TronAddress.ToHex(TronAddress.FromHex(hex)));
    }
    [Fact]
    public async Task CursorAndEventsCommitTogetherAndSurviveReopen()
    {
        var store = Create(); await store.CommitAsync(_config, Block(100, "hash", "parent", 1000), default);
        var reopened = new ObserverStore(Path.Combine(_root, "test.db"));
        Assert.Equal(100, reopened.Position("test").Height); Assert.Single(reopened.Recent());
        Assert.Equal("1.000001", reopened.Recent()[0].Amount);
    }
    [Fact]
    public async Task GapsAndParentMismatchCannotAdvanceCursor()
    {
        var store = Create(); await store.CommitAsync(_config, Block(100, "hash", "parent", 1000), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitAsync(_config, Block(102, "hash2", "hash", 2000), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitAsync(_config, Block(101, "hash2", "wrong", 2000), default));
        Assert.Equal(100, store.Position("test").Height); Assert.Single(store.Recent());
    }
    [Fact]
    public async Task InvalidEventRollsBackWholeBlock()
    {
        var store = Create(); var good = Block(100, "hash", "parent", 1000);
        var bad = good.Events[0] with { Key = "other", RawAmount = "-1" };
        await Assert.ThrowsAsync<FormatException>(() => store.CommitAsync(_config, good with { Events = [good.Events[0], bad] }, default));
        Assert.Equal(-1, store.Position("test").Height); Assert.Empty(store.Recent());
    }
    [Fact]
    public async Task PreCancelledWriteDoesNotChangeProgress()
    {
        var store = Create(); using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CommitAsync(_config, Block(100, "hash", "parent", 1000), cts.Token));
        Assert.Empty(store.Recent());
    }
    [Fact]
    public async Task OnlineBackupRestoresCommittedState()
    {
        var store = Create(); await store.CommitAsync(_config, Block(100, "hash", "parent", 1000), default);
        var backup = Path.Combine(_root, "backup.db"); await store.BackupAsync(backup);
        Assert.Single(new ObserverStore(backup).Recent());
    }
    [Fact]
    public async Task ResumeIntentIsPersistent()
    {
        var store = Create(); Assert.False(store.AutoStart); await store.SetAutoStartAsync(true);
        Assert.True(new ObserverStore(Path.Combine(_root, "test.db")).AutoStart);
    }
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
