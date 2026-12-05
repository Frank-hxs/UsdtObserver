using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class ConfigurableCObservationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverCObservationDuration", Guid.NewGuid().ToString("N"));
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private string Database => Path.Combine(_root, "test.db");
    private static string Address(int value) => TronAddress.FromHex("41" + value.ToString("x40"));
    private static string B => Address(2);
    private static string C => Address(3);
    private static string D => Address(4);
    private MonitorConfig A => new("a", "自有A", Chain.Tron, "https://example.org", "contract", Address(1), 6, 100, 1);
    private long Started => _now + 1000;
    private static Transfer Event(string data, string hash, string from, string to, long height, long time) =>
        new($"{data}:{hash}:0", data, height, $"h{height}", hash, 0, from, to, "1000000", time, 0);

    private async Task<(ObserverStore Store, FollowWork B, FollowWork C)> CreateAsync(int minutes = 2, int firstHopMinutes = 1440)
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(A);
        await store.SaveFollowSettingsAsync(new(WindowMinutes: firstHopMinutes, CObservationMinutes: minutes));
        await store.CommitAsync(A, new(100, "h100", "h99", _now, [Event(A.Id, "first", A.Address, B, 100, _now)]), default);
        await store.DiscoverFollowLinksAsync(default, _now); var b = Assert.Single(store.FollowWork(_now));
        await CompleteAsync(store, b, _now + 2000, Event(b.Config.Id, "second", B, C, 101, Started));
        await store.EvaluateCObservationsAsync(default, _now + 2001);
        return (store, b, Assert.Single(store.AutomaticCWork(_now + 2001)));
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
    private string State(string hash = "second")
    {
        using var db = new SqliteConnection($"Data Source={Database}"); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT State FROM CObservations WHERE SecondHash=$hash"; cmd.Parameters.AddWithValue("$hash", hash);
        return Assert.IsType<string>(cmd.ExecuteScalar());
    }
    private FollowPathRow Row(ObserverStore store, string hash = "second") =>
        Assert.Single(store.FollowPaths(Assert.Single(store.FollowTargets()).Id), p => p.SecondHash == hash);
    private void Execute(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Database}"); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }

    [Fact]
    public void DefaultAndOldSettingsWithoutTheNewPropertyUseFiveMinutes()
    {
        Assert.Equal(5, new FollowOptions().CObservationMinutes);
        var store = new ObserverStore(Database); store.Initialize();
        Execute("INSERT INTO Settings(Key,Value) VALUES('FollowOptions','{\"Enabled\":true,\"WindowMinutes\":17,\"MaxPending\":20,\"TargetsPerRound\":2,\"PollSeconds\":60}'); PRAGMA user_version=11;");

        store.Initialize();

        Assert.Equal(new FollowOptions(WindowMinutes: 17, MaxPending: 20, TargetsPerRound: 2, PollSeconds: 60), store.FollowSettings());
        Assert.Equal(5, new ObserverStore(Database).FollowSettings().CObservationMinutes);
        store.ValidateIntegrity();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(1440)]
    public async Task ValidObservationDurationPersistsAcrossRestart(int minutes)
    {
        var store = new ObserverStore(Database); store.Initialize();
        var options = new FollowOptions(WindowMinutes: 17, CObservationMinutes: minutes);

        await store.SaveFollowSettingsAsync(options);

        Assert.Equal(options, store.FollowSettings()); Assert.Equal(options, new ObserverStore(Database).FollowSettings());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1441)]
    [InlineData(int.MaxValue)]
    public async Task InvalidObservationDurationIsRejectedWithoutReplacingSavedSettings(int minutes)
    {
        var store = new ObserverStore(Database); store.Initialize(); var saved = new FollowOptions(CObservationMinutes: 17);
        await store.SaveFollowSettingsAsync(saved);

        await Assert.ThrowsAsync<FormatException>(() => store.SaveFollowSettingsAsync(saved with { CObservationMinutes = minutes }));

        Assert.Equal(saved, store.FollowSettings());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(30)]
    [InlineData(1440)]
    public async Task EachReceiptUsesItsConfiguredShortOrLongWindow(int minutes)
    {
        var (store, _, c) = await CreateAsync(minutes);

        Assert.Equal(Started + minutes * 60000L, Scalar("SELECT DeadlineUtc FROM CObservations WHERE SecondHash='second'"));
        Assert.Equal(Started + minutes * 60000L, c.UntilUtc); Assert.Equal("Pending", State());
        Assert.Single(store.Configs()); Assert.Single(store.TaskParticipation());
    }

    [Fact]
    public async Task SavingANewDurationOnlyAffectsNewReceiptsAndKeepsExistingDeadlinesFixed()
    {
        var (store, b, _) = await CreateAsync(2); var originalDeadline = Started + 120000;

        await store.SaveFollowSettingsAsync(store.FollowSettings() with { CObservationMinutes = 7 });
        await CompleteAsync(store, b, _now + 4000, Event(b.Config.Id, "second-new", B, C, 102, _now + 3000));
        await store.EvaluateCObservationsAsync(default, _now + 4001);

        Assert.Equal(originalDeadline, Scalar("SELECT DeadlineUtc FROM CObservations WHERE SecondHash='second'"));
        Assert.Equal(_now + 3000 + 420000, Scalar("SELECT DeadlineUtc FROM CObservations WHERE SecondHash='second-new'"));
        await store.SaveFollowSettingsAsync(store.FollowSettings() with { CObservationMinutes = 1 });
        var reopened = new ObserverStore(Database); reopened.Initialize(); await reopened.EvaluateCObservationsAsync(default, _now + 5000);
        Assert.Equal(originalDeadline, Scalar("SELECT DeadlineUtc FROM CObservations WHERE SecondHash='second'"));
        Assert.Equal(_now + 423000, Assert.Single(reopened.AutomaticCWork(_now + 5000)).UntilUtc);
        Assert.Equal(2, reopened.FollowPaths(Assert.Single(reopened.FollowTargets()).Id).Count);
    }

    [Fact]
    public async Task ReachingTheExactDeadlineCompletesOnlyWithFullCoverageAndAlertsOnce()
    {
        var (store, b, c) = await CreateAsync(2, firstHopMinutes: 1); var deadline = Started + 120000;
        await CompleteAsync(store, b, deadline); await CompleteAsync(store, c, deadline);

        await store.EvaluateCObservationsAsync(default, deadline - 1);
        Assert.Equal("Pending", State()); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation'"));
        await store.EvaluateCObservationsAsync(default, deadline);

        Assert.Equal("Quiet", State()); Assert.Equal(0, store.FollowSummary().CPending);
        Assert.Contains("2分钟未见C转出", Row(store).Observation);
        Assert.Empty(store.AutomaticCWork(deadline)); Assert.Empty(store.FollowWork(deadline));
        Assert.Empty(store.AutomaticCWork(deadline, recent: true)); Assert.Empty(store.FollowWork(deadline, recent: true));
        Assert.Contains(await store.TakePendingAlertsAsync(), a => a.Hash == "second" && a.IsPriorityObservation);
        await store.EvaluateCObservationsAsync(default, deadline + 1); await store.EvaluateCObservationsAsync(default, deadline + 2);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation' AND TxHash='second'"));
        Assert.DoesNotContain(await store.TakePendingAlertsAsync(), a => a.Hash == "second" && a.IsPriorityObservation);
    }

    [Fact]
    public async Task ExpiredWindowWaitsForBothSidesThenCompletesAutomaticallyAfterBackfill()
    {
        var (store, b, c) = await CreateAsync(2, firstHopMinutes: 1); var deadline = Started + 120000;
        await store.EvaluateCObservationsAsync(default, deadline);
        Assert.Equal("AwaitingCoverage", State()); Assert.Equal(1, store.FollowSummary().CPending);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation'"));
        Assert.NotEmpty(Row(store).BCoverage); Assert.NotEmpty(Row(store).CCoverage); Assert.NotEmpty(Row(store).Progress);

        await CompleteAsync(store, c, deadline); await store.EvaluateCObservationsAsync(default, deadline + 1);
        Assert.Equal("AwaitingCoverage", State()); Assert.Empty(store.AutomaticCWork(deadline + 1));
        Assert.Equal(b.ScopeId, Assert.Single(store.FollowWork(deadline + 1)).ScopeId);
        await CompleteAsync(store, b, deadline); await store.EvaluateCObservationsAsync(default, deadline + 2);

        Assert.Equal("Quiet", State()); Assert.Equal(0, store.FollowSummary().CPending);
        Assert.Empty(store.AutomaticCWork(deadline + 2)); Assert.Empty(store.FollowWork(deadline + 2));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation' AND TxHash='second' AND State='Active'"));
    }

    [Theory]
    [InlineData("B")]
    [InlineData("C")]
    public async Task SourceErrorAfterExpiryIsVisibleAndCannotProduceQuiet(string side)
    {
        var (store, b, c) = await CreateAsync(2); var deadline = Started + 120000;
        await CompleteAsync(store, b, deadline); await CompleteAsync(store, c, deadline);
        var target = side == "B" ? b : c;
        await store.AddressFailureAsync(target.ScopeId, "HTTP 429 · 配额退避", deadline + 10000, default);

        await store.EvaluateCObservationsAsync(default, deadline);

        Assert.Equal("AwaitingCoverage", State()); Assert.Equal(1, store.FollowSummary().CPending);
        Assert.Contains("429", side == "B" ? Row(store).BError : Row(store).CError);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation'"));
    }

    [Fact]
    public async Task UnfinishedPageAfterExpiryCannotBeTreatedAsAnEmptyCompleteWindow()
    {
        var (store, b, c) = await CreateAsync(2); var deadline = Started + 120000;
        await CompleteAsync(store, b, deadline);
        var scope = store.AddressScope(c.ScopeId);
        var window = new AddressWindow(scope.Id, c.Config, scope.StartUtc, deadline, 400, "h400", null);
        await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new([], "page-2", 0), default);

        await store.EvaluateCObservationsAsync(default, deadline);

        Assert.Equal("AwaitingCoverage", State()); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation'"));
        var pending = store.PendingAddressWindow(c.ScopeId, c.Config)!; await store.CommitAddressPageAsync(pending, new([], null, 0), default);
        await store.EvaluateCObservationsAsync(default, deadline + 1);
        Assert.Equal("Quiet", State()); Assert.Empty(store.AutomaticCWork(deadline + 1));
    }

    [Theory]
    [InlineData("B", -1, "Abandoned")]
    [InlineData("B", 0, "Abandoned")]
    [InlineData("B", 1, "Quiet")]
    [InlineData("C", -1, "CSpent")]
    [InlineData("C", 0, "CSpent")]
    [InlineData("C", 1, "Quiet")]
    public async Task OnlyTransfersInsideTheFixedInclusiveWindowAffectTheResult(string side, int offset, string expected)
    {
        var (store, b, c) = await CreateAsync(2); var deadline = Started + 120000;
        var evidence = Event(b.Config.Id, "boundary", side == "B" ? B : C, D, 150, deadline + offset);
        await CompleteAsync(store, b, deadline + 1, side == "B" ? [evidence] : []);
        if (expected != "Abandoned") await CompleteAsync(store, c, deadline + 1, side == "C" ? [evidence] : []);

        await store.EvaluateCObservationsAsync(default, deadline + 2);

        Assert.Equal(expected, State());
        Assert.Equal(expected == "Quiet" ? "" : "boundary", Row(store).ReasonHash);
    }

    [Theory]
    [InlineData("B", "Abandoned")]
    [InlineData("C", "CSpent")]
    public async Task LateIndexedInWindowEvidenceCorrectsQuietButPostWindowActivityDoesNot(string side, string corrected)
    {
        var (store, b, c) = await CreateAsync(2); var deadline = Started + 120000;
        await CompleteAsync(store, b, deadline); await CompleteAsync(store, c, deadline);
        await store.EvaluateCObservationsAsync(default, deadline); Assert.Equal("Quiet", State());
        if (side == "C")
        {
            // A finished hidden C subscription correctly stops collecting. An independent
            // explicit audit task can still discover late indexed evidence and correct it.
            var audit = A with { Id = "audit-c", Address = C, StartBlock = c.Config.StartBlock };
            await store.AddAsync(audit); await store.EnsureAddressScopeAsync([audit], default);
        }
        var target = side == "B" ? b : c;
        await CompleteAsync(store, target, deadline + 3000, Event(b.Config.Id, "after-window", target.Config.Address, D, 200, deadline + 1000));
        await store.EvaluateCObservationsAsync(default, deadline + 3001);
        Assert.Equal("Quiet", State()); Assert.Empty(Row(store).ReasonHash);

        await CompleteAsync(store, target, deadline + 3000, Event(b.Config.Id, "late-in-window", target.Config.Address, D, 150, deadline - 1000));
        await store.EvaluateCObservationsAsync(default, deadline + 3002);

        Assert.Equal(corrected, State()); Assert.Equal("late-in-window", Row(store).ReasonHash);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation' AND TxHash='second' AND State='Invalidated'"));
        Assert.DoesNotContain(await store.TakePendingAlertsAsync(), a => a.Hash == "second" && a.IsPriorityObservation);
        Assert.DoesNotContain(store.AutomaticCWork(deadline + 3002), w => w.ScopeId == c.ScopeId);
    }

    [Fact]
    public async Task DelayedBackfillCreatesAnActivePriorityResultAtItsComputationTime()
    {
        var (store, b, c) = await CreateAsync(2); var deadline = Started + 120000;
        await store.EvaluateCObservationsAsync(default, deadline); Assert.Equal("AwaitingCoverage", State());
        var computed = deadline + 700000;
        await CompleteAsync(store, b, deadline); await CompleteAsync(store, c, deadline);

        await store.EvaluateCObservationsAsync(default, computed);

        Assert.Equal("Quiet", State());
        Assert.Equal(computed, Scalar("SELECT TimeUtc FROM TransferAlerts WHERE Kind='CObservation' AND TxHash='second'"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation' AND TxHash='second' AND State='Active'"));
        Assert.Contains(store.Alerts(includeHistorical: false), a => a.Hash == "second" && a.IsPriorityObservation);
        Assert.Contains(await store.TakePendingAlertsAsync(), a => a.Hash == "second" && a.IsPriorityObservation);
        await store.EvaluateCObservationsAsync(default, computed + 1);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation' AND TxHash='second'"));
    }

    [Fact]
    public async Task BackfillRetentionExpiryEndsTheObservationWithoutClaimingQuietOrSchedulingMoreWork()
    {
        var (store, b, _) = await CreateAsync(2, firstHopMinutes: 1); var deadline = Started + 120000;
        await CompleteAsync(store, b, _now + 60000); // Its independent original first-hop window is complete.
        var expired = deadline + 86400001;

        await store.EvaluateCObservationsAsync(default, expired);

        Assert.Equal("Incomplete", State()); Assert.Contains("补查超期", Row(store).Observation);
        Assert.Equal(0, store.FollowSummary().CPending); Assert.Empty(store.AutomaticCWork(expired));
        Assert.Empty(store.FollowWork(expired)); Assert.Empty(await store.ObservationCloseoutWorkAsync(expired));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation' AND EventKey LIKE '%:Quiet'"));
        var oldWindow = new AddressWindow(b.ScopeId, b.Config, Started, deadline, 400, "h400", null,
            PolicyStamp: store.AddressQueryStamp(b.Config), NewestFirst: true, Revision: store.CanonicalRevision());
        var id = Scalar("SELECT Id FROM CObservations WHERE SecondHash='second'");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => store.CommitObservationPageAsync(id, oldWindow, new([], null, 0), default));
    }

    [Fact]
    public async Task PostWindowBActivityCreatesItsOwnReceiptWithoutExtendingThePreviousWindow()
    {
        var (store, b, c) = await CreateAsync(2); var deadline = Started + 120000;
        await CompleteAsync(store, b, deadline + 30000, Event(b.Config.Id, "outside-payment", B, D, 150, deadline + 30000));

        await store.EvaluateCObservationsAsync(default, deadline + 30001);

        Assert.Equal("AwaitingCoverage", State()); Assert.Equal(deadline, Scalar("SELECT DeadlineUtc FROM CObservations WHERE SecondHash='second'"));
        Assert.Equal(deadline, Assert.Single(store.AutomaticCWork(deadline + 30001), w => w.ScopeId == c.ScopeId).UntilUtc);
        var id = Scalar("SELECT Id FROM CObservations WHERE SecondHash='second'");
        var closeout = await store.ObservationCloseoutWorkAsync(deadline + 30001);
        var original = closeout.Where(w => w.ObservationIds.Contains(id)).ToArray(); Assert.NotEmpty(original);
        Assert.All(original, w => { Assert.Equal(Started, w.FromUtc); Assert.Equal(deadline, w.UntilUtc); });
        Assert.Equal(deadline + 150000, Scalar("SELECT DeadlineUtc FROM CObservations WHERE SecondHash='outside-payment'"));
    }

    [Fact]
    public async Task ALongObservationRecoveredAfterTwentyFiveHoursStillGetsItsOriginalCloseoutWindow()
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(A);
        await store.SaveFollowSettingsAsync(new(WindowMinutes: 10080, CObservationMinutes: 1440));
        var recovered = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var started = recovered - 25 * 3600000L; var firstTime = started - 1000;
        await store.CommitAsync(A, new(100, "h100", "h99", firstTime, [Event(A.Id, "first", A.Address, B, 100, firstTime)]), default);
        await store.DiscoverFollowLinksAsync(default, firstTime); var b = Assert.Single(store.FollowWork(firstTime));
        await CompleteAsync(store, b, started + 1000, Event(b.Config.Id, "second", B, C, 101, started));
        await store.EvaluateCObservationsAsync(default, started + 1001); // It was admitted while live, before going offline.

        await store.EvaluateCObservationsAsync(default, recovered);

        Assert.Equal("AwaitingCoverage", State()); Assert.Equal(started + 86400000L, Scalar("SELECT DeadlineUtc FROM CObservations WHERE SecondHash='second'"));
        Assert.Equal(1, store.FollowSummary().CPending);
        var closeout = await store.ObservationCloseoutWorkAsync(recovered); Assert.NotEmpty(closeout);
        Assert.All(closeout, w => { Assert.Equal(started, w.FromUtc); Assert.Equal(started + 86400000L, w.UntilUtc); });
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation' AND EventKey LIKE '%:Quiet'"));
    }

    [Fact]
    public async Task AnExpiredPaymentFirstDiscoveredOfflineDoesNotCreateANewObservation()
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(A);
        var old = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 600000;
        await store.CommitAsync(A, new(100, "h100", "h99", old, [Event(A.Id, "first", A.Address, B, 100, old)]), default);
        await store.DiscoverFollowLinksAsync(default, old); var b = Assert.Single(store.FollowWork(old));
        await CompleteAsync(store, b, old + 2000, Event(b.Config.Id, "expired", B, C, 101, old + 1000));
        await store.EvaluateCObservationsAsync(default);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM CObservations")); Assert.Empty(store.AutomaticCWork());
        Assert.Contains("已过观察期", Assert.Single(store.FollowPaths(Assert.Single(store.FollowTargets()).Id)).Observation);
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM Events"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
