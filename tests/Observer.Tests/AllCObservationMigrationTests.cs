using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class AllCObservationMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverAllCUpgrade", Guid.NewGuid().ToString("N"));
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private string Database => Path.Combine(_root, "test.db");
    private static string Address(int value) => TronAddress.FromHex("41" + value.ToString("x40"));
    private static string C => Address(100);
    private MonitorConfig A => new("a", "自有A", Chain.Tron, "https://example.org", "contract", Address(1), 6, 100, 1);
    private FollowOptions Options => new(WindowMinutes: 17, MaxPending: 20, TargetsPerRound: 8, PollSeconds: 60);
    private long Deadline => _now + 301000;
    private static Transfer Event(string data, string hash, string from, string to, long height, long time) =>
        new($"{data}:{hash}:0", data, height, $"h{height}", hash, 0, from, to, "1000000", time, 0);

    private async Task<(ObserverStore Store, FollowWork[] Bs)> SeedAsync(int recipients = 1)
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(A);
        await store.SaveFollowSettingsAsync(Options);
        var first = Enumerable.Range(0, recipients).Select(i => Event(A.Id, "first-" + i, A.Address, Address(i + 2), 100, _now)).ToArray();
        await store.CommitAsync(A, new(100, "h100", "h99", _now, first), default);
        await store.DiscoverFollowLinksAsync(default, _now);
        var work = new List<FollowWork>();
        while (work.Count < recipients)
        {
            var next = store.FollowWork(_now); Assert.NotEmpty(next);
            foreach (var b in next)
            {
                await CompleteAsync(store, b, _now + 2000, Event(b.Config.Id, "second-" + b.Config.Address, b.Config.Address, C, 101, _now + 1000));
                await store.ScheduleAddressAsync(b.ScopeId, Deadline + 1000, default); work.Add(b);
            }
        }
        return (store, work.ToArray());
    }
    private static async Task CompleteAsync(ObserverStore store, FollowWork work, long end, params Transfer[] events)
    {
        var scope = store.AddressScope(work.ScopeId);
        var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, end, 400, "h400", null);
        await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new(events, null, events.Length), default);
    }
    private long Scalar(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Database}"); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = sql; return (long)cmd.ExecuteScalar()!;
    }
    private void Execute(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Database}"); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }
    private void SetLegacyVersionTen(string legacyAddress)
    {
        using var db = new SqliteConnection($"Data Source={Database}"); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE Settings SET Value=json_set(Value,'$.AutoCAddress',$address) WHERE Key='FollowOptions'; PRAGMA user_version=10;";
        cmd.Parameters.AddWithValue("$address", legacyAddress); cmd.ExecuteNonQuery();
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("numeric")]
    [InlineData("former-exclusion")]
    [InlineData("invalid-checksum")]
    public async Task VersionTenLegacyAddressIsRemovedWithoutChangingLedgerJobsOrOtherPolicy(string kind)
    {
        var (store, bs) = await SeedAsync(); await store.SetAutoStartAsync(true); var b = Assert.Single(bs);
        var scope = store.AddressScope(b.ScopeId);
        var window = new AddressWindow(scope.Id, b.Config, scope.StartUtc, _now + 5000, 400, "h400", null);
        await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([Event(b.Config.Id, "staged-second", b.Config.Address, C, 102, _now + 3000)], "page-2", 1), default);
        var position = store.Position(A.Id); var pending = store.PendingAddressWindow(b.ScopeId, b.Config);
        var cursor = Scalar("SELECT LastEventId FROM FollowCursors WHERE WatchId='a'");
        var events = Scalar("SELECT COUNT(*) FROM Events"); var staged = Scalar("SELECT COUNT(*) FROM AddressStaging");
        var participation = store.TaskParticipation().ToArray();
        var legacy = kind switch
        {
            "empty" => "", "numeric" => "1234564444454664664646", "former-exclusion" => C,
            _ => C[..^1] + (C[^1] == '1' ? "2" : "1")
        };
        SetLegacyVersionTen(legacy);

        store.Initialize(); store.Initialize(); store.ValidateIntegrity();

        Assert.Equal(13, Scalar("PRAGMA user_version")); Assert.Equal(Options, store.FollowSettings());
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM Settings WHERE Key='FollowOptions' AND json_type(Value,'$.AutoCAddress') IS NOT NULL"));
        Assert.Equal(position, store.Position(A.Id)); Assert.Equal(pending, store.PendingAddressWindow(b.ScopeId, b.Config));
        Assert.Equal(cursor, Scalar("SELECT LastEventId FROM FollowCursors WHERE WatchId='a'"));
        Assert.Equal(events, Scalar("SELECT COUNT(*) FROM Events")); Assert.Equal(staged, Scalar("SELECT COUNT(*) FROM AddressStaging"));
        Assert.Equal(participation, store.TaskParticipation()); Assert.True(store.AutoStart);
        var backup = Assert.Single(Directory.GetFiles(_root, "*.before-v11-*.db"));
        using (var backupDb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        {
            backupDb.Open(); using var query = backupDb.CreateCommand(); query.CommandText = "PRAGMA user_version";
            Assert.Equal(10L, query.ExecuteScalar()); query.CommandText = "SELECT COUNT(*) FROM Events"; Assert.Equal(events, query.ExecuteScalar());
        }
        var reopened = new ObserverStore(Database); reopened.Initialize(); Assert.Equal(Options, reopened.FollowSettings());
        await reopened.EvaluateCObservationsAsync(default, _now + 6000);
        Assert.Equal(C, Assert.Single(reopened.AutomaticCWork(_now + 6000)).Config.Address);
        Assert.Single(reopened.Configs()); Assert.Single(reopened.TaskParticipation());
        Assert.DoesNotContain(reopened.FollowPaths(Assert.Single(reopened.FollowTargets()).Id), p => p.Observation.Contains("未启用") || p.Observation.Contains("排除"));
    }

    [Fact]
    public async Task FormerExcludedCasesAreReadmittedThroughCapacityInsteadOfBypassingTheLimit()
    {
        var (store, bs) = await SeedAsync(12); await store.EvaluateCObservationsAsync(default, _now + 3000);
        Assert.Equal(12, Scalar("SELECT COUNT(*) FROM CObservations"));
        await store.SaveFollowSettingsAsync(Options with { MaxPending = 10 });
        Execute("UPDATE CObservations SET State='Excluded'"); SetLegacyVersionTen(C);
        var events = Scalar("SELECT COUNT(*) FROM Events");

        store.Initialize(); store.ValidateIntegrity();

        Assert.Equal(12, Scalar("SELECT COUNT(*) FROM CObservations WHERE State='Invalidated'"));
        Assert.Empty(store.AutomaticCWork(_now + 3000));
        await store.EvaluateCObservationsAsync(default, _now + 3001);
        Assert.Equal(10, store.FollowSummary().CPending); Assert.True(store.FollowSummary().CAtCapacity);
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM CObservations WHERE State='Invalidated'"));
        var c = Assert.Single(store.AutomaticCWork(_now + 3001)); Assert.Equal(C, c.Config.Address);
        await CompleteAsync(store, c, Deadline);
        foreach (var b in bs) await CompleteAsync(store, b, Deadline);
        await store.EvaluateCObservationsAsync(default, Deadline);
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM CObservations WHERE State='Quiet'"));
        await store.EvaluateCObservationsAsync(default, Deadline + 1);
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM CObservations WHERE State='Quiet'"));
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM CObservations WHERE State='Invalidated'")); // Expired candidates are not newly followed.
        Assert.Equal(events, Scalar("SELECT COUNT(*) FROM Events")); Assert.Equal(12, store.FollowTargets().Count);
        Assert.Single(store.Configs()); Assert.Single(store.TaskParticipation()); store.ValidateIntegrity();
    }

    [Fact]
    public async Task MigratingOldAddressDoesNotEnableDisabledFollowTracking()
    {
        var (store, _) = await SeedAsync(); await store.SaveFollowSettingsAsync(Options with { Enabled = false });
        SetLegacyVersionTen("1234564444454664664646");

        store.Initialize(); await store.EvaluateCObservationsAsync(default, Deadline);

        Assert.Equal(Options with { Enabled = false }, store.FollowSettings());
        Assert.Empty(store.AutomaticCWork(Deadline)); Assert.Empty(store.FollowWork(Deadline));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM CObservations")); Assert.Single(store.Configs());
    }

    [Fact]
    public async Task SavingNormalFollowPolicyPreservesAnAutomaticQuietNoticeWithoutAnExplicitCTask()
    {
        var (store, bs) = await SeedAsync(); await store.EvaluateCObservationsAsync(default, _now + 3000);
        var c = Assert.Single(store.AutomaticCWork(_now + 3000)); await CompleteAsync(store, c, Deadline);
        await CompleteAsync(store, Assert.Single(bs), Deadline); await store.EvaluateCObservationsAsync(default, Deadline);

        await store.SaveFollowSettingsAsync(Options with { WindowMinutes = 23 });

        Assert.Contains(await store.TakePendingAlertsAsync(), a => a.IsPriorityObservation);
        Assert.Single(store.Configs()); Assert.Single(store.TaskParticipation());
    }

    [Fact]
    public async Task CanceledPolicySaveLeavesThePreviousSettingsUntouched()
    {
        var (store, _) = await SeedAsync(); using var cancellation = new CancellationTokenSource(); cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveFollowSettingsAsync(Options with { Enabled = false }, cancellation.Token));

        Assert.Equal(Options, store.FollowSettings());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
