using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class AutomaticCObservationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverAutomaticC", Guid.NewGuid().ToString("N"));
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static string Address(char hex) => TronAddress.FromHex("41" + new string(hex, 40));
    private static string C => Address('3');
    private static string D => Address('4');
    private MonitorConfig A => new("a", "自有A", Chain.Tron, "https://example.org", "contract", Address('1'), 6, 100, 1);
    private long Deadline => _now + 301000;
    private string Db => Path.Combine(_root, "test.db");
    private static Transfer Event(string data, string hash, string from, string to, long height, long time) =>
        new($"{data}:{hash}:0", data, height, $"h{height}", hash, 0, from, to, "1000000", time, 0);
    private async Task<(ObserverStore Store, FollowWork B)> Create(bool alias = false)
    {
        var store = new ObserverStore(Db); store.Initialize(); await store.AddAsync(A);
        if (alias) await store.AddAsync(A with { Id = "alias" });
        await store.CommitAsync(A, new(100, "h100", "h99", _now, [Event("a", "first", A.Address, Address('2'), 100, _now)]), default);
        await store.DiscoverFollowLinksAsync(default, _now);
        var b = Assert.Single(store.FollowWork(_now));
        await Complete(store, b, _now + 2000, Event(b.Config.Id, "second", Address('2'), C, 101, _now + 1000));
        await store.EvaluateCObservationsAsync(default, _now + 2001);
        return (store, b);
    }
    private static async Task Complete(ObserverStore store, FollowWork work, long to, params Transfer[] events)
    {
        var scope = store.AddressScope(work.ScopeId);
        var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, to, 400, "h400", null);
        await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new(events, null, events.Length), default);
    }
    private static FollowPathRow Row(ObserverStore store) => Assert.Single(store.FollowPaths(store.FollowTargets()[0].Id), r => r.SecondHash == "second");
    private long Count(string table)
    {
        using var db = new SqliteConnection($"Data Source={Db}"); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM " + table; return (long)cmd.ExecuteScalar()!;
    }
    [Fact]
    public async Task EveryRecipientAutomaticallyObservesWithoutCreatingWorkbenchTasksOrBindings()
    {
        var (store, b) = await Create(); var c = Assert.Single(store.AutomaticCWork(_now + 2001));
        Assert.Equal(C, c.Config.Address); Assert.Equal(101, c.Config.StartBlock); Assert.Equal(Deadline, c.UntilUtc);
        Assert.Equal(_now + 1000, store.AddressScope(c.ScopeId).StartUtc);
        Assert.Single(store.Configs()); Assert.Single(store.TaskParticipation()); Assert.Equal(1, Count("CaptureBindings")); Assert.Equal(0, Count("AddressBindings"));
        await Complete(store, c, Deadline); await store.EvaluateCObservationsAsync(default, Deadline);
        Assert.DoesNotContain("5分钟未见", Row(store).Observation); // B still has incomplete coverage.
        await Complete(store, b, Deadline); await store.EvaluateCObservationsAsync(default, Deadline);
        Assert.Contains("5分钟未见", Row(store).Observation); Assert.Empty(store.AutomaticCWork(Deadline));
        Assert.Contains(store.Alerts(), a => a.Kind == "CObservation" && a.IsPriorityObservation);
        Assert.NotEmpty(Row(store).CCoverage); Assert.Empty(Row(store).CError); store.ValidateIntegrity();
    }
    [Fact]
    public async Task DefaultSettingsCreateAutomaticObservationWithoutAnyAddressConfiguration()
    {
        var (store, _) = await Create();
        Assert.Equal(new FollowOptions(), store.FollowSettings());
        Assert.Equal(C, Assert.Single(store.AutomaticCWork(_now + 3000)).Config.Address);
        Assert.Equal(1, Count("CObservations")); Assert.Contains("观察中", Row(store).Observation);
        Assert.Single(store.Configs()); Assert.Single(store.TaskParticipation());
    }
    [Fact]
    public async Task DefaultAutomaticObservationAndCustomPolicyPersistAcrossRestart()
    {
        var (store, _) = await Create();
        var policy = new FollowOptions(WindowMinutes: 17, MaxPending: 20, TargetsPerRound: 2, PollSeconds: 60);
        await store.SaveFollowSettingsAsync(policy);
        var reopened = new ObserverStore(Db); reopened.Initialize(); Assert.Equal(policy, reopened.FollowSettings());
        Assert.Single(reopened.AutomaticCWork(_now + 3000));
        Assert.Single(reopened.Configs()); Assert.Single(reopened.TaskParticipation());
    }
    [Fact]
    public async Task AliasesAndRepeatedReceiptsShareOneHiddenScopeWithIndependentWindows()
    {
        var (store, b) = await Create(alias: true);
        await Complete(store, b, _now + 20000, Event(b.Config.Id, "repeat", Address('2'), C, 102, _now + 10000));
        await store.EvaluateCObservationsAsync(default, _now + 20001);
        var c = Assert.Single(store.AutomaticCWork(_now + 20001)); Assert.Equal(_now + 310000, c.UntilUtc);
        Assert.Equal(4, Count("CObservations")); Assert.Equal(2, store.Configs().Count); Assert.Equal(2, Count("AddressScopes"));
        Assert.Equal(_now + 1000, store.AddressScope(c.ScopeId).StartUtc);
    }
    [Theory]
    [InlineData("disable")]
    [InlineData("pause")]
    [InlineData("remove")]
    public async Task ChangingEligibilityRejectsInflightPagesAndPreservesCheckpoint(string action)
    {
        var (store, _) = await Create(); var c = Assert.Single(store.AutomaticCWork(_now + 3000)); var scope = store.AddressScope(c.ScopeId);
        var window = new AddressWindow(c.ScopeId, c.Config, scope.StartUtc, Deadline, 400, "h400", null);
        await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([], "page-2", 0), default);
        var pending = store.PendingAddressWindow(c.ScopeId, c.Config)!;
        switch (action)
        {
            case "disable": await store.SaveFollowSettingsAsync(new(Enabled: false)); break;
            case "pause": await store.SetSingleTaskRunningAsync(A.Id, false, false); break;
            case "remove": await store.RemoveWatchAsync(A.Id); break;
        }
        Assert.Empty(store.AutomaticCWork(_now + 3000));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitAddressPageAsync(pending, new([], null, 0), default));
        Assert.Equal(scope.CoveredUtc, store.AddressScope(c.ScopeId).CoveredUtc); Assert.Equal("page-2", store.PendingAddressWindow(c.ScopeId, c.Config)!.Fingerprint);
        if (action == "remove") return;
        await store.SaveFollowSettingsAsync(new()); await store.SetSingleTaskRunningAsync(A.Id, true, false);
        Assert.Single(store.AutomaticCWork(_now + 3000));
        await store.CommitAddressPageAsync(pending, new([], null, 0), default); Assert.Equal(Deadline, store.AddressScope(c.ScopeId).CoveredUtc);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DiversionOrCOutflowEndsHiddenQueryAndKeepsReason(bool diversion)
    {
        var (store, b) = await Create(); var c = Assert.Single(store.AutomaticCWork(_now + 3000));
        var target = diversion ? b : c;
        await Complete(store, target, Deadline, Event(b.Config.Id, "reason", target.Config.Address, D, 150, _now + 100000));
        await store.EvaluateCObservationsAsync(default, Deadline);
        Assert.Contains(diversion ? "已放弃" : "C发生转出", Row(store).Observation); Assert.Equal("reason", Row(store).ReasonHash);
        Assert.DoesNotContain(store.AutomaticCWork(Deadline), w => w.ScopeId == c.ScopeId);
        Assert.Empty(store.AutomaticCWork(Deadline)); // C→D is not expanded; B diversion stops the whole first-hop chain.
        if (diversion) Assert.Empty(store.FollowWork(Deadline));
        Assert.Single(store.Configs());
    }
    [Fact]
    public async Task ActiveManualCReusesSubscriptionAndRemovingItPreservesHiddenPendingPage()
    {
        var (store, _) = await Create(); var auto = Assert.Single(store.AutomaticCWork(_now + 3000));
        var manual = A with { Id = "manual-c", Address = C, StartBlock = 101 };
        await store.AddAsync(manual); var scope = await store.EnsureAddressScopeAsync([manual], default);
        Assert.Equal(auto.ScopeId, scope.Id); Assert.Empty(store.AutomaticCWork(_now + 3000));
        var window = new AddressWindow(scope.Id, auto.Config, scope.StartUtc, Deadline, 400, "h400", null);
        await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new([], "p2", 0), default);
        await store.RemoveWatchAsync(manual.Id);
        var pending = store.PendingAddressWindow(scope.Id, auto.Config); Assert.NotNull(pending); Assert.Equal("p2", pending.Fingerprint);
        Assert.Single(store.AutomaticCWork(_now + 3000)); await store.CommitAddressPageAsync(pending, new([], null, 0), default);
        Assert.Single(store.Configs()); store.ValidateIntegrity();
    }
    [Fact]
    public async Task HiddenScopeErrorsRemainVisibleInPathDetailsAndBlockQuiet()
    {
        var (store, b) = await Create(); var c = Assert.Single(store.AutomaticCWork(_now + 3000));
        await Complete(store, b, Deadline); await store.AddressFailureAsync(c.ScopeId, "HTTP 429 · 配额退避", Deadline + 10000, default);
        await store.EvaluateCObservationsAsync(default, Deadline);
        Assert.Contains("429", Row(store).CError); Assert.DoesNotContain("5分钟未见", Row(store).Observation);
        Assert.Empty(store.AutomaticCWork(Deadline)); Assert.Single(store.AutomaticCWork(Deadline + 10001));
    }
    [Fact]
    public async Task PausingExplicitCMonitorFallsBackToAutomaticObservationFromTheLiveParent()
    {
        var (store, _) = await Create();
        await store.AddAsync(A with { Id = "manual-c", Address = C });
        await store.EvaluateCObservationsAsync(default, _now + 3000);
        Assert.Equal(1, Count("CObservations")); Assert.Empty(store.AutomaticCWork(_now + 3000));
        await store.SetSingleTaskRunningAsync("manual-c", false, false);
        await store.EvaluateCObservationsAsync(default, _now + 3001);
        Assert.Equal(C, Assert.Single(store.AutomaticCWork(_now + 3001)).Config.Address);
        Assert.Contains("观察中", Row(store).Observation); Assert.Equal(2, store.Configs().Count);
    }
    [Fact]
    public async Task DisablingFollowSuppressesThePendingQuietNotice()
    {
        var (store, b) = await Create(); var c = Assert.Single(store.AutomaticCWork(_now + 3000));
        await Complete(store, c, Deadline); await Complete(store, b, Deadline);
        await store.EvaluateCObservationsAsync(default, Deadline);
        Assert.Contains(store.Alerts(), a => a.IsPriorityObservation);
        await store.SaveFollowSettingsAsync(new(Enabled: false));
        Assert.DoesNotContain(await store.TakePendingAlertsAsync(), a => a.IsPriorityObservation);
        await store.EvaluateCObservationsAsync(default, Deadline + 1);
        Assert.Empty(store.AutomaticCWork(Deadline + 1));
        Assert.DoesNotContain(await store.TakePendingAlertsAsync(), a => a.IsPriorityObservation);
        Assert.Contains(store.Alerts(), a => a.Kind == "CObservation" && a.State.Contains("停止"));
    }
    [Fact]
    public async Task DifferentRecipientsShareBudgetAndRespectPerRoundLimit()
    {
        var (store, _) = await Create();
        var otherB = Address('5'); var otherC = Address('6');
        await store.CommitAsync(A, new(101, "h101", "h100", _now + 10,
            [Event("a", "first-other", A.Address, otherB, 101, _now + 10)]), default);
        await store.DiscoverFollowLinksAsync(default, _now + 2000);
        var b = store.FollowWork(_now + 2000).Single(w => w.Config.Address == otherB);
        await Complete(store, b, _now + 2000, Event(b.Config.Id, "second-other", otherB, otherC, 102, _now + 1000));
        await store.EvaluateCObservationsAsync(default, _now + 3000);
        Assert.Equal(2, store.AutomaticCWork(_now + 3000).Count);
        await store.SaveFollowSettingsAsync(new(TargetsPerRound: 1));
        var first = Assert.Single(store.AutomaticCWork(_now + 3000));
        await store.ScheduleAddressAsync(first.ScopeId, Deadline, default);
        var second = Assert.Single(store.AutomaticCWork(_now + 3000));
        Assert.NotEqual(first.ScopeId, second.ScopeId); Assert.Single(store.Configs());
    }
    [Fact]
    public async Task CQueueCapacityPausesAdmissionAndResumesWithoutSkippingReceipts()
    {
        var (store, firstB) = await Create();
        var recipients = Enumerable.Range(10, 12).Select(i => TronAddress.FromHex("41" + i.ToString("x40"))).ToArray();
        await store.CommitAsync(A, new(101, "h101", "h100", _now + 10,
            recipients.Select((address, i) => Event("a", "root-" + i, A.Address, address, 101, _now + 10)).ToArray()), default);
        await store.DiscoverFollowLinksAsync(default, _now + 2000);
        await store.SaveFollowSettingsAsync(new(TargetsPerRound: 8));
        for (var round = 0; round < 3; round++)
            foreach (var work in store.FollowWork(_now + 2000))
            {
                if (recipients.Contains(work.Config.Address))
                    await Complete(store, work, _now + 2000, Event(work.Config.Id, "payment-" + work.Config.Address, work.Config.Address, C, 102, _now + 1000));
                await store.ScheduleAddressAsync(work.ScopeId, Deadline, default);
            }
        Assert.All(recipients, address => Assert.Equal(1, store.FollowTargets(address: address).Single().Outgoing));
        await store.SaveFollowSettingsAsync(new(MaxPending: 10, TargetsPerRound: 8));
        await store.EvaluateCObservationsAsync(default, _now + 3000);
        Assert.Equal(10, Count("CObservations")); Assert.True(store.FollowSummary().CAtCapacity);
        Assert.Equal(10, store.FollowSummary().CPending); Assert.Single(store.Configs());
        await store.EvaluateCObservationsAsync(default, _now + 3001); Assert.Equal(10, Count("CObservations"));
        Assert.Single(store.AutomaticCWork(_now + 3000));
        await Complete(store, firstB, _now + 6000, Event(firstB.Config.Id, "release-slot", firstB.Config.Address, D, 150, _now + 5000));
        await store.EvaluateCObservationsAsync(default, _now + 6001);
        Assert.Equal(11, Count("CObservations")); Assert.Equal(10, store.FollowSummary().CPending);
    }
    [Fact]
    public async Task BBranchingStopsBothRecipientsAndCannotBeRevivedByReplayOrManualPriority()
    {
        var (store, b) = await Create(alias: true); var c = Assert.Single(store.AutomaticCWork(_now + 3000));
        var before = store.AddressScope(c.ScopeId);
        AddressWindow pending = new(c.ScopeId, c.Config, before.StartUtc, Deadline, 400, "h400", null);
        await store.BeginAddressWindowAsync(pending, default); await store.CommitAddressPageAsync(pending, new([], "p2", 1), default);
        var inflight = store.PendingAddressWindow(c.ScopeId, c.Config)!;

        await Complete(store, b, _now + 5000, Event(b.Config.Id, "branch", b.Config.Address, D, 150, _now + 4000));

        Assert.All(store.FollowTargets(), row => Assert.Contains("已放弃", row.State));
        Assert.All(store.FollowTargets().SelectMany(row => store.FollowPaths(row.Id)), row => { Assert.Contains("已放弃", row.Observation); Assert.Equal("branch", row.ReasonHash); Assert.Equal(D, row.ReasonAddress); });
        Assert.Empty(store.FollowWork(_now + 5001)); Assert.Empty(store.AutomaticCWork(_now + 5001));
        Assert.Empty(await store.ObservationCloseoutWorkAsync(_now + 5001));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitAddressPageAsync(inflight, new([], null, 0), default));
        await store.DiscoverFollowLinksAsync(default, _now + 5001);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnsureFollowForTransferAsync(A.Id, "first"));
        Assert.All(store.FollowTargets(), row => Assert.Contains("已放弃", row.State)); Assert.Equal(3, Count("Events"));
        var reopened = new ObserverStore(Db); reopened.Initialize(); await reopened.DiscoverFollowLinksAsync(default, _now + 6000);
        Assert.All(reopened.FollowTargets(), row => Assert.Contains("已放弃", row.State));
    }

    [Fact]
    public async Task ANewFirstHopAfterC1RetainsItsOwnC2WhileTheOlderChainIsAbandoned()
    {
        var (store, b) = await Create();
        var newFirst = Event(A.Id, "new-first", A.Address, b.Config.Address, 101, _now + 1000) with { TxIndex = 1 };
        await store.CommitAsync(A, new(101, "h101", "h100", _now + 1000, [newFirst]), default);
        await store.DiscoverFollowLinksAsync(default, _now + 1001);
        await Complete(store, b, _now + 3000, Event(b.Config.Id, "new-second", b.Config.Address, D, 102, _now + 2000));
        await store.EvaluateCObservationsAsync(default, _now + 3001);

        var old = store.FollowTargets().Single(r => r.FirstHash == "first");
        var fresh = store.FollowTargets().Single(r => r.FirstHash == "new-first");
        Assert.Contains("已放弃", old.State); Assert.DoesNotContain("已放弃", fresh.State);
        Assert.All(store.FollowPaths(old.Id), p => Assert.Contains("已放弃", p.Observation));
        Assert.Contains(store.FollowPaths(fresh.Id), p => p.C == D && p.SecondHash == "new-second" && !p.Observation.Contains("已放弃"));
        Assert.Equal(D, Assert.Single(store.AutomaticCWork(_now + 3001)).Config.Address);
        Assert.Single(store.FollowWork(_now + 3001));
    }

    [Fact]
    public async Task LegacyDivertedObservationsMigrateToStoppedChainsAndPreserveEvidence()
    {
        var (store, _) = await Create(alias: true); var events = Count("Events");
        using (var db = new SqliteConnection($"Data Source={Db}"))
        {
            db.Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE CObservations SET State='Diverted',ReasonHash='old-branch',ReasonAddress=$address; PRAGMA user_version=12;";
            cmd.Parameters.AddWithValue("$address", D); cmd.ExecuteNonQuery();
        }
        store.Initialize(); store.Initialize(); store.ValidateIntegrity();
        Assert.All(store.FollowTargets(), row => { Assert.Contains("已放弃", row.State); Assert.Contains("old-branch", row.Error); });
        Assert.All(store.FollowTargets().SelectMany(t => store.FollowPaths(t.Id)), p => { Assert.Contains("已放弃", p.Observation); Assert.Equal("old-branch", p.ReasonHash); });
        Assert.Equal(2, Count("CObservations")); Assert.Equal(events, Count("Events"));
        Assert.Empty(store.FollowWork(_now + 3000)); Assert.Empty(store.AutomaticCWork(_now + 3000));
        Assert.Single(Directory.GetFiles(_root, "*.before-v13-*.db"));
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
