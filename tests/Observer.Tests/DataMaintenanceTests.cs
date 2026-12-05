using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class DataMaintenanceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverCleanup", Guid.NewGuid().ToString("N"));
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000;
    private string Database => Path.Combine(_root, "test.db");
    private MonitorConfig A => new("a", "fixture", Chain.Tron, "https://example.org", "contract", "AAAA", 6, 100, 1);
    private static Transfer Event(string data, string hash, string from, string to, long height, long time) => new($"{data}:{hash}:0", data, height, $"h{height}", hash, 0, from, to, "1000000", time, 0);
    private long Scalar(string sql)
    {
        using var c = new SqliteConnection($"Data Source={Database}"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; return (long)cmd.ExecuteScalar()!;
    }
    private void Execute(string sql)
    {
        using var c = new SqliteConnection($"Data Source={Database}"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }
    private async Task<(ObserverStore Store, FollowWork B, FollowWork C, AddressWindow Pending)> Create()
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(A);
        await store.SetAutoStartAsync(true);
        await store.CommitAsync(A, new(100, "h100", "h99", _now, [Event(A.Id, "first", A.Address, "BBBB", 100, _now)]), default);
        await store.DiscoverFollowLinksAsync(default, _now); var b = Assert.Single(store.FollowWork(_now));
        await Complete(store, b, _now + 2000, Event(b.Config.Id, "second", "BBBB", "CCCC", 101, _now + 1000));
        await store.EvaluateCObservationsAsync(default, _now + 2001); var c = Assert.Single(store.AutomaticCWork(_now + 2001));
        var scope = store.AddressScope(c.ScopeId); var pending = new AddressWindow(c.ScopeId, c.Config, scope.StartUtc, _now + 301000, 400, "h400", null);
        await store.BeginAddressWindowAsync(pending, default);
        await store.CommitAddressPageAsync(pending, new([], "page2", 0), default);
        return (store, b, c, store.PendingAddressWindow(c.ScopeId, c.Config)!);
    }
    private static async Task Complete(ObserverStore store, FollowWork work, long end, params Transfer[] events)
    {
        var scope = store.AddressScope(work.ScopeId); var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, end, 400, "h400", null);
        await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new(events, null, events.Length), default);
    }
    [Fact]
    public async Task TrackingClearRemovesHiddenJobsAndLinkedAlertsButPreservesLedgerTasksAndIntent()
    {
        var (store, _, _, pending) = await Create(); var events = Scalar("SELECT COUNT(*) FROM Events"); var configurations = store.Configs().ToArray();
        var before = store.PreviewCleanup(DataClearScope.Tracking); Assert.Equal(1, before.FollowLinks); Assert.Equal(1, before.CObservations);
        var result = await store.ClearResultsAsync(DataClearScope.Tracking);
        Assert.Equal(before, result); Assert.Equal(events, Scalar("SELECT COUNT(*) FROM Events")); Assert.Equal(configurations, store.Configs()); Assert.True(store.AutoStart);
        Assert.Empty(store.FollowTargets()); Assert.Empty(store.FollowWork()); Assert.Empty(store.AutomaticCWork());
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM AddressJobs")); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM AddressStaging"));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM AddressScopes")); Assert.DoesNotContain(store.Alerts(), a => a.FirstHash.Length > 0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitAddressPageAsync(pending, new([], null, 0), default));
        await store.DiscoverFollowLinksAsync(default, _now + 3000); Assert.Empty(store.FollowTargets());
        var reopened = new ObserverStore(Database); reopened.Initialize(); await reopened.DiscoverFollowLinksAsync(default, _now + 3001); Assert.Empty(reopened.FollowTargets());
        await reopened.AddAsync(A with { Id = "new-alias" }); await reopened.DiscoverFollowLinksAsync(default, _now + 3002); Assert.Empty(reopened.FollowTargets());
        await reopened.CommitAsync(A, new(101, "h101", "h100", _now + 10000, [Event(A.Id, "new-first", A.Address, "DDDD", 101, _now + 10000)]), default);
        await reopened.DiscoverFollowLinksAsync(default, _now + 10001); Assert.All(reopened.FollowTargets(), r => Assert.Equal("new-first", r.FirstHash));
        Assert.Equal(2, reopened.FollowTargets().Count); reopened.ValidateIntegrity();
    }
    [Fact]
    public async Task TrackingClearPreservesExplicitCQueryAndCoverage()
    {
        var (store, _, c, pending) = await Create(); var manual = A with { Id = "manual", Address = "CCCC", StartBlock = 101 };
        await store.AddAsync(manual); var scope = await store.EnsureAddressScopeAsync([manual], default);
        await store.ClearResultsAsync(DataClearScope.Tracking); Assert.Equal(c.ScopeId, scope.Id);
        Assert.NotNull(store.PendingAddressWindow(c.ScopeId, c.Config));
        await store.CommitAddressPageAsync(pending, new([], null, 0), default);
        Assert.Equal(pending.ToUtc, store.AddressScope(scope.Id).CoveredUtc); Assert.Equal(2, store.Configs().Count); store.ValidateIntegrity();
    }
    [Fact]
    public async Task NotificationClearDoesNotReplayRootFollowOrRuleNoticesDuringOverlap()
    {
        var (store, b, c, pending) = await Create();
        await store.CommitAddressPageAsync(pending, new([], null, 0), default); await Complete(store, b, _now + 301000);
        await store.EvaluateCObservationsAsync(default, _now + 301001); Assert.Contains(store.Alerts(), a => a.IsPriorityObservation);
        var oldEventCount = Scalar("SELECT COUNT(*) FROM Events"); await store.ClearResultsAsync(DataClearScope.Notifications);
        Assert.Empty(store.Alerts()); Assert.Empty(await store.TakePendingAlertsAsync()); Assert.True(Scalar("SELECT COUNT(*) FROM ClearedAlertKeys") > 0);
        await store.QueueCachedFollowAlertsAsync(default); await store.EvaluateCObservationsAsync(default, _now + 301002); Assert.Empty(store.Alerts());
        var rootScope = await store.EnsureAddressScopeAsync([A], default);
        await store.InitializeAddressBoundaryAsync(rootScope.Id, new(100, "h100", "h99", _now), new Dictionary<string, long> { [A.Id] = _now }, default);
        await Complete(store, new(rootScope.Id, b.Config with { Address = A.Address, StartBlock = 100 }, _now + 2000), _now + 2000, Event(b.Config.Id, "first", A.Address, "BBBB", 100, _now));
        Assert.Empty(store.Alerts()); Assert.Equal(oldEventCount, Scalar("SELECT COUNT(*) FROM Events"));
        await store.CommitAsync(A, new(101, "h101", "h100", _now + 10000, [Event(A.Id, "new", A.Address, "DDDD", 101, _now + 10000)]), default);
        Assert.Contains(store.Alerts(), a => a.Hash == "new"); Assert.Single(store.FollowTargets()); store.ValidateIntegrity();
    }
    [Fact]
    public async Task ClearIsAtomicOnFailureAndCancellationAndRejectsInvalidScopes()
    {
        var (store, _, _, _) = await Create(); var before = store.PreviewCleanup(DataClearScope.AllResults);
        Execute("CREATE TRIGGER fail_cleanup BEFORE DELETE ON FollowLinks BEGIN SELECT RAISE(ABORT,'fixture failure'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => store.ClearResultsAsync(DataClearScope.AllResults));
        Assert.Equal(before, store.PreviewCleanup(DataClearScope.AllResults)); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Settings WHERE Key='FollowClearedBeforeUtc'"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ClearResultsAsync(DataClearScope.Tracking, new(true)));
        Assert.Equal(before, store.PreviewCleanup(DataClearScope.AllResults));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ClearResultsAsync((DataClearScope)16));
        Execute("DROP TRIGGER fail_cleanup;"); await store.ClearResultsAsync(DataClearScope.AllResults);
        Assert.Equal(0, store.PreviewCleanup(DataClearScope.AllResults).Total); Assert.True(Scalar("SELECT COUNT(*) FROM Events") > 0); store.ValidateIntegrity();
    }
    [Fact]
    public async Task MinuteWindowsSupportFiveMinutesAndKeepExistingDeadlines()
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(A); await store.SaveFollowSettingsAsync(new(WindowMinutes: 5));
        await store.CommitAsync(A, new(100, "h100", "h99", _now, [Event(A.Id, "first", A.Address, "BBBB", 100, _now)]), default);
        await store.DiscoverFollowLinksAsync(default, _now); Assert.Equal(_now + 300000, Assert.Single(store.FollowWork(_now)).UntilUtc);
        await store.SaveFollowSettingsAsync(new(WindowMinutes: 10));
        await store.CommitAsync(A, new(101, "h101", "h100", _now + 1000, [Event(A.Id, "second", A.Address, "DDDD", 101, _now + 1000)]), default);
        await store.DiscoverFollowLinksAsync(default, _now + 1001);
        Assert.Equal(_now + 300000, store.FollowWork(_now + 1001).Single(w => w.Config.Address == "BBBB").UntilUtc);
        Assert.Equal(_now + 601000, store.FollowWork(_now + 1001).Single(w => w.Config.Address == "DDDD").UntilUtc);
        await Assert.ThrowsAsync<FormatException>(() => store.SaveFollowSettingsAsync(new(WindowMinutes: 0)));
        await Assert.ThrowsAsync<FormatException>(() => store.SaveFollowSettingsAsync(new(WindowMinutes: 10081)));
    }
    [Theory]
    [InlineData(1, 60)]
    [InlineData(24, 1440)]
    [InlineData(168, 10080)]
    public async Task LegacyHoursConvertWithoutChangingDurationAndSaveInMinutes(int hours, int expected)
    {
        var store = new ObserverStore(Database); store.Initialize();
        Execute($"INSERT INTO Settings VALUES('FollowOptions','{{\"WindowHours\":{hours}}}')");
        Assert.Equal(expected, store.FollowSettings().WindowMinutes); await store.SaveFollowSettingsAsync(store.FollowSettings());
        Assert.Equal(expected, store.FollowSettings().WindowMinutes);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Settings WHERE Key='FollowOptions' AND json_extract(Value,'$.WindowHours') IS NOT NULL"));
        Assert.Equal(expected, Scalar("SELECT json_extract(Value,'$.WindowMinutes') FROM Settings WHERE Key='FollowOptions'"));
    }
    [Fact]
    public void ExplicitMinutesTakePrecedenceOverLegacyHours()
    {
        var store = new ObserverStore(Database); store.Initialize();
        Execute("INSERT INTO Settings VALUES('FollowOptions','{\"WindowHours\":24,\"WindowMinutes\":7}')");
        Assert.Equal(7, store.FollowSettings().WindowMinutes);
    }
    [Fact]
    public async Task VersionEightMigrationBacksUpLedgerAndAddsCleanupDeduplication()
    {
        var (store, _, _, _) = await Create(); var count = Scalar("SELECT COUNT(*) FROM Events");
        Execute("DROP TABLE ClearedAlertKeys; PRAGMA user_version=8;");
        store.Initialize(); store.Initialize(); store.ValidateIntegrity();
        Assert.Equal(13, Scalar("PRAGMA user_version")); Assert.Equal(count, Scalar("SELECT COUNT(*) FROM Events"));
        Assert.Single(Directory.GetFiles(_root, "*.before-v9-*.db")); Assert.Single(store.FollowTargets());
        await store.ClearResultsAsync(DataClearScope.Notifications); Assert.Empty(store.Alerts());
    }
    [Fact]
    public async Task CompletedBackupReleasesTargetSoItCanBeRenamedAndVerified()
    {
        var (store, _, _, _) = await Create(); var count = Scalar("SELECT COUNT(*) FROM Events");
        var pending = Path.Combine(_root, "backup.pending"); var completed = Path.Combine(_root, "backup.db");
        await store.BackupAsync(pending); File.Move(pending, completed);
        using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = completed, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); backup.Open();
        using var query = backup.CreateCommand(); query.CommandText = "PRAGMA quick_check"; Assert.Equal("ok", query.ExecuteScalar());
        query.CommandText = "SELECT COUNT(*) FROM Events"; Assert.Equal(count, (long)query.ExecuteScalar()!);
        Assert.Equal(count, Scalar("SELECT COUNT(*) FROM Events"));
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
