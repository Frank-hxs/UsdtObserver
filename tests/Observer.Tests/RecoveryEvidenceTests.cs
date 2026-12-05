using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class RecoveryEvidenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverRecovery", Guid.NewGuid().ToString("N"));
    private const string A = "0x1111111111111111111111111111111111111111";
    private const string B = "0x222222222222222222222222222222222222abcd";
    private const string Similar = "0x333333333333333333333333333333333333abcd";
    private const string C = "0x4444444444444444444444444444444444444444";
    private string Database => Path.Combine(_root, "recovery.db");
    private readonly MonitorConfig _config = new("monitor", "fixture", Chain.Ethereum, "https://example.org", "0x" + new string('f', 40), A, 6, 100, 1, 30);
    private ObserverStore Create()
    {
        var store = new ObserverStore(Database); store.Initialize(); store.AddAsync(_config).GetAwaiter().GetResult(); return store;
    }
    private Transfer Event(long height, string tx, string sender, string recipient, long time, int order = 0, int ordinal = 0, string amount = "1000000", string? hash = null) =>
        new($"monitor:{tx}:{ordinal}", "monitor", height, hash ?? $"h{height}", tx, ordinal, sender, recipient, amount, time, order);
    private static BlockBatch Block(long height, long time, params Transfer[] events) => new(height, $"h{height}", $"h{height - 1}", time, events);
    private long Scalar(string sql)
    {
        using var c = new SqliteConnection($"Data Source={Database}"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task ClearingRiskAndSilenceResultsWaitsForNewActivityWithoutDeletingLedger()
    {
        var store = Create(); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await store.CommitAsync(_config, Block(100, now - 60000, Event(100, "root", A, B, now - 60000)), default);
        await store.CommitAsync(_config, Block(101, now - 20000, Event(101, "real", B, C, now - 20000), Event(101, "similar", Similar, C, now - 20000, 1)), default);
        await store.AnalyzeRisksAsync(_config, default); Assert.NotEmpty(store.Risks());
        Assert.True(await store.RecordSilenceAsync(_config, store.Position(_config.Id), true, default));
        var count = Scalar("SELECT COUNT(*) FROM Events");
        await store.ClearResultsAsync(DataClearScope.Risks | DataClearScope.Observations);
        await store.AnalyzeRisksAsync(_config, default);
        Assert.Empty(store.Risks()); Assert.Empty(store.Notices()); Assert.Equal(count, Scalar("SELECT COUNT(*) FROM Events"));
        Assert.False(await store.RecordSilenceAsync(_config, store.Position(_config.Id), true, default));
        var later = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000;
        await store.CommitAsync(_config, Block(102, later, Event(102, "new-root", A, B, later)), default);
        await store.CommitAsync(_config, Block(103, later + 40000, Event(103, "new-real", B, C, later + 40000), Event(103, "new-similar", Similar, C, later + 40000, 1)), default);
        await store.AnalyzeRisksAsync(_config, default); Assert.NotEmpty(store.Risks());
        Assert.True(await store.RecordSilenceAsync(_config, store.Position(_config.Id), true, default)); Assert.Single(store.Notices());
        store.ValidateIntegrity();
    }

    [Fact]
    public async Task ReorgPreservesAncestorArchivesForkAndInvalidatesNoticesAndRisk()
    {
        var store = Create();
        await store.CommitAsync(_config, Block(100, 1000, Event(100, "first", A, B, 1000)), default);
        await store.CommitAsync(_config, Block(101, 41000, Event(101, "real", B, C, 41000), Event(101, "similar", Similar, C, 41000, 1)), default);
        await store.AnalyzeRisksAsync(_config, default);
        Assert.True(await store.RecordSilenceAsync(_config, store.Position("monitor"), true, default));
        var ancestor = store.RecentBlocks("monitor").Single(b => b.Height == 100);
        await store.RollbackAsync("monitor", ancestor, "h101", default);
        Assert.Equal(100, store.Position("monitor").Height); Assert.Single(store.Recent());
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM OrphanedEvents"));
        Assert.Equal(1, Scalar("SELECT COUNT(DISTINCT ReorgId) FROM OrphanedEvents"));
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM OrphanedEvents WHERE ReorgId=(SELECT Id FROM ReorgAudit)"));
        Assert.Equal("已失效 · 链回滚", Assert.Single(store.Notices()).State);
        Assert.Equal("已失效 · 链回滚", Assert.Single(store.Risks()).State);
    }

    [Fact]
    public async Task SilenceNotificationIsPersistentAndDeduplicatedButCanBeCorrected()
    {
        var store = Create(); await store.CommitAsync(_config, Block(100, 1000), default); await store.CommitAsync(_config, Block(101, 41000), default);
        var position = store.Position("monitor");
        Assert.False(await store.RecordSilenceAsync(_config, position, false, default));
        Assert.True(await store.RecordSilenceAsync(_config, position, true, default));
        var reopened = new ObserverStore(Database);
        Assert.False(await reopened.RecordSilenceAsync(_config, position, true, default));
        await store.RollbackAsync("monitor", store.RecentBlocks("monitor").Single(b => b.Height == 100), "h101", default);
        await store.CommitAsync(_config, new(101, "fork101", "h100", 41000, []), default);
        Assert.False(await store.RecordSilenceAsync(_config, position, true, default));
        Assert.True(await store.RecordSilenceAsync(_config, store.Position("monitor"), true, default));
        Assert.Equal(2, store.Notices().Count);
        Assert.Single(store.Notices(), n => n.State == "有效");
    }

    [Fact]
    public async Task DuplicateKeyWithDifferentContentRollsBackEntireBlock()
    {
        var store = Create(); var original = Event(100, "first", A, B, 1000);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitAsync(_config, Block(100, 1000, original, original with { To = C }), default));
        Assert.Empty(store.Recent()); Assert.Empty(store.RecentBlocks("monitor")); Assert.Equal(-1, store.Position("monitor").Height);
    }

    [Fact]
    public async Task DuplicateWithIdenticalContentIsIdempotentWithinBlock()
    {
        var store = Create(); var e = Event(100, "first", A, B, 1000);
        await store.CommitAsync(_config, Block(100, 1000, e, e), default); Assert.Single(store.Recent());
    }

    [Fact]
    public async Task StaleRollbackCannotDestroyNewerProgress()
    {
        var store = Create(); await store.CommitAsync(_config, Block(100, 1000), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RollbackAsync("monitor", null, "stale", default));
        Assert.Equal(100, store.Position("monitor").Height); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM ReorgAudit"));
    }

    [Fact]
    public async Task BlockTimestampCannotBeForgedByEvent()
    {
        var store = Create();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitAsync(_config, Block(100, 1000, Event(100, "first", A, B, 999999)), default));
        Assert.Empty(store.RecentBlocks("monitor"));
    }

    [Theory]
    [InlineData(0, 1, 0, 0, true)]
    [InlineData(1, 0, 0, 0, false)]
    [InlineData(0, 0, 0, 1, true)]
    [InlineData(0, 0, 1, 0, false)]
    [InlineData(-1, -1, 0, 1, false)]
    public async Task SameBlockPathsRespectTransactionAndLogOrder(int firstTx, int secondTx, int firstLog, int secondLog, bool expected)
    {
        var store = Create();
        await store.CommitAsync(_config, Block(100, 1000, Event(100, "first", A, B, 1000, firstTx, firstLog), Event(100, "second", B, C, 1000, secondTx, secondLog)), default);
        Assert.Equal(expected ? 1 : 0, store.Paths().Count);
    }

    [Fact]
    public async Task RiskUsesBAndPersistsExplainableContextAcrossRestart()
    {
        var store = Create();
        await store.CommitAsync(_config, Block(100, 1000, Event(100, "first", A, B, 1000)), default);
        await store.CommitAsync(_config, Block(101, 2000, Event(101, "real", B, C, 2000), Event(101, "similar", Similar, C, 2000, 1)), default);
        await store.AnalyzeRisksAsync(_config, default); await store.AnalyzeRisksAsync(_config, default);
        var finding = Assert.Single(new ObserverStore(Database).Risks());
        Assert.Equal(B, finding.Reference); Assert.Equal(Similar, finding.Observed); Assert.Equal("较高关注", finding.Level);
        using var evidence = JsonDocument.Parse(finding.Evidence);
        Assert.Equal("observed-b-context-v1", evidence.RootElement.GetProperty("RuleVersion").GetString());
        Assert.True(evidence.RootElement.GetProperty("NearbySharedRecipient").GetBoolean());
        Assert.Equal("real", evidence.RootElement.GetProperty("ReferenceEvent").GetProperty("Hash").GetString());
    }

    [Fact]
    public async Task NewRiskContextCreatesHistoryInsteadOfOverwritingProof()
    {
        var store = Create();
        await store.CommitAsync(_config, Block(100, 1000, Event(100, "first", A, B, 1000), Event(100, "sample", Similar, A, 1000, 1)), default);
        await store.AnalyzeRisksAsync(_config, default);
        Assert.Equal("信息", Assert.Single(store.Risks()).Level);
        var firstId = store.Risks()[0].Id;
        await store.CommitAsync(_config, Block(101, 2000), default);
        await store.AnalyzeRisksAsync(_config, default);
        Assert.Equal(firstId, Assert.Single(store.Risks()).Id);
        await store.CommitAsync(_config, Block(102, 3000, Event(102, "real", B, C, 3000), Event(102, "similar", Similar, C, 3000, 1)), default);
        await store.AnalyzeRisksAsync(_config, default);
        Assert.Equal(2, store.Risks().Count);
        Assert.Contains(store.Risks(), r => r.Id == firstId && r.State == "已更新 · 历史证据" && r.Level == "信息");
        Assert.Single(store.Risks(), r => r.State == "有效" && r.Level == "较高关注");
    }

    [Fact]
    public async Task ForgedCoveredTimeCannotCreateSilenceNotification()
    {
        var store = Create(); await store.CommitAsync(_config, Block(100, 1000), default);
        var fake = store.Position("monitor") with { TimeUtc = 999999 };
        Assert.False(await store.RecordSilenceAsync(_config, fake, true, default)); Assert.Empty(store.Notices());
    }

    [Fact]
    public async Task ReorgInvalidatesPaginationSnapshotAndReloadsCanonicalEvents()
    {
        var store = Create();
        await store.CommitAsync(_config, Block(100, 1000, Event(100, "first", A, B, 1000)), default);
        await store.CommitAsync(_config, Block(101, 2000, Event(101, "old", B, C, 2000)), default);
        var oldPage = store.RecentPage();
        await store.RollbackAsync("monitor", store.RecentBlocks("monitor").Single(b => b.Height == 100), "h101", default);
        var replacement = Event(101, "replacement", B, A, 2000, hash: "fork101");
        await store.CommitAsync(_config, new(101, "fork101", "h100", 2000, [replacement]), default);
        var refreshed = store.RecentPage(oldPage.Rows[0].Id, oldPage.Revision);
        Assert.True(refreshed.CursorInvalidated); Assert.Equal(oldPage.Revision + 1, refreshed.Revision);
        Assert.Contains(refreshed.Rows, e => e.Hash == "replacement"); Assert.DoesNotContain(refreshed.Rows, e => e.Hash == "old");
    }

    [Fact]
    public async Task UnstartedObservationCanBeCorrectedButOldInFlightBatchCannotCommit()
    {
        var store = Create(); Assert.True(store.CanEditObservation("monitor"));
        await store.UpdateWatchAsync(_config with { Address = C });
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitAsync(_config, Block(100, 1000, Event(100, "old", A, B, 1000)), default));
        Assert.Equal(C, Assert.Single(store.Configs()).Address); Assert.Empty(store.Recent());
    }

    [Fact]
    public async Task ObservationScopeCannotChangeAfterDataExistsOrHasBeenArchived()
    {
        var store = Create(); await store.CommitAsync(_config, Block(100, 1000, Event(100, "first", A, B, 1000)), default);
        Assert.False(store.CanEditObservation("monitor"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpdateWatchAsync(_config with { Address = C }));
        await store.ResetAsync("monitor", default);
        Assert.False(store.CanEditObservation("monitor"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpdateWatchAsync(_config with { StartBlock = 500 }));
        await store.UpdateWatchAsync(_config with { ApiKey = "fixture-new-key", Label = "new label" });
        Assert.Equal("new label", Assert.Single(store.Configs()).Label);
    }

    [Fact]
    public void V1MigrationBacksUpAndPreservesUnknownOrder()
    {
        Directory.CreateDirectory(_root);
        using (var c = new SqliteConnection($"Data Source={Database}"))
        {
            c.Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Monitors(Id TEXT PRIMARY KEY,Config TEXT NOT NULL,Height INTEGER NOT NULL DEFAULT -1,Hash TEXT NOT NULL DEFAULT '',TimeUtc INTEGER NOT NULL DEFAULT 0,AnchorUtc INTEGER NOT NULL DEFAULT 0);
                CREATE TABLE Events(Id INTEGER PRIMARY KEY,EventKey TEXT NOT NULL UNIQUE,MonitorId TEXT NOT NULL,Height INTEGER NOT NULL,BlockHash TEXT NOT NULL,TxHash TEXT NOT NULL,Ordinal INTEGER NOT NULL,Sender TEXT NOT NULL,Recipient TEXT NOT NULL,Amount TEXT NOT NULL,TimeUtc INTEGER NOT NULL);
                INSERT INTO Monitors VALUES('monitor',$config,100,'h100',1000,1000);
                INSERT INTO Events VALUES(1,'key','monitor',100,'h100','tx',0,$a,$b,'1000000',1000);
                PRAGMA user_version=1;
                """;
            cmd.Parameters.AddWithValue("$config", JsonSerializer.Serialize(_config)); cmd.Parameters.AddWithValue("$a", A); cmd.Parameters.AddWithValue("$b", B); cmd.ExecuteNonQuery();
        }
        var store = new ObserverStore(Database); store.Initialize(); store.Initialize();
        Assert.Single(store.Recent()); Assert.Equal(-1, Scalar("SELECT TxIndex FROM Events")); Assert.Equal(13, Scalar("PRAGMA user_version"));
        Assert.Single(Directory.GetFiles(_root, "*.before-v2-*.db"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
