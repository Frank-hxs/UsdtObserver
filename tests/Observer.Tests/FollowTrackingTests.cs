using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class FollowTrackingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverFollow", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "test.db");
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly MonitorConfig _watch = new("root", "A 钱包", Chain.Tron, "https://example.org", "contract", "AAAA", 6, 100, 1);
    private static Transfer Event(string data, string tx, string from, string to, long height, long time, int index = 0, int ordinal = 0, string amount = "1000000") => new($"{data}:{tx}:{ordinal}", data, height, $"h{height}", tx, ordinal, from, to, amount, time, index);
    private async Task<ObserverStore> Create(bool seed = true)
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(_watch);
        if (seed) await store.CommitAsync(_watch, new(100, "h100", "h99", _now, [Event(_watch.Id, "first", "AAAA", "BBBB", 100, _now)]), default);
        return store;
    }
    private async Task Complete(ObserverStore store, FollowWork work, long to, params Transfer[] events)
    {
        var scope = store.AddressScope(work.ScopeId);
        var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, to, 200, "h200", null);
        await store.BeginAddressWindowAsync(window, default); Assert.True(await store.CommitAddressPageAsync(window, new(events, null, events.Length), default));
    }
    [Fact]
    public async Task ConfirmedOutflowAutomaticallyCreatesBWithoutCreatingUserMonitor()
    {
        var store = await Create(); await store.DiscoverFollowLinksAsync(default, _now);
        var work = Assert.Single(store.FollowWork(_now)); Assert.Equal("BBBB", work.Config.Address); Assert.Equal(_now + 86400000L, work.UntilUtc);
        Assert.Single(store.Configs()); Assert.Equal("root", Assert.Single(store.TaskParticipation()).Id);
        var row = Assert.Single(store.FollowTargets()); Assert.Equal("AAAA", row.A); Assert.Equal("BBBB", row.B); Assert.Equal(0, row.Outgoing); Assert.Contains("等待首次", row.State);
        await store.DiscoverFollowLinksAsync(default, _now); Assert.Single(store.FollowTargets()); store.ValidateIntegrity();
    }
    [Fact]
    public async Task BToCIsTrackedPublishedAndNotifiedWithoutRecursivelyTrackingC()
    {
        var store = await Create(); await store.DiscoverFollowLinksAsync(default, _now); var work = Assert.Single(store.FollowWork(_now));
        await Complete(store, work, _now + 5000, Event(work.Config.Id, "second", "BBBB", "CCCC", 101, _now + 1000));
        var target = Assert.Single(store.FollowTargets()); Assert.Equal(1, target.Outgoing); var path = Assert.Single(store.FollowPaths(target.Id));
        Assert.Equal("CCCC", path.C); Assert.Equal("first", path.FirstHash); Assert.Equal("second", path.SecondHash);
        var alert = Assert.Single(store.Alerts(), a => a.Direction == "二层转出"); Assert.Equal("root", alert.WatchId); Assert.Equal("first", alert.FirstHash); Assert.Equal("AAAA", alert.RootAddress);
        await store.DiscoverFollowLinksAsync(default, _now + 5000); Assert.DoesNotContain(store.FollowWork(_now + 5000), w => w.Config.Address == "CCCC");
        await store.QueueCachedFollowAlertsAsync(default); Assert.Single(store.Alerts(), a => a.Direction == "二层转出");
    }
    [Fact]
    public async Task PartialBPagesCannotPublishPathsOrAlertsAndResumeAfterRestart()
    {
        var store = await Create(); await store.DiscoverFollowLinksAsync(default, _now); var work = Assert.Single(store.FollowWork(_now)); var scope = store.AddressScope(work.ScopeId);
        var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, _now + 5000, 200, "h200", null);
        await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([Event(work.Config.Id, "second", "BBBB", "CCCC", 101, _now + 1000)], "p2", 1), default);
        Assert.Empty(store.FollowPaths(Assert.Single(store.FollowTargets()).Id)); Assert.DoesNotContain(store.Alerts(), a => a.Direction == "二层转出");
        var reopened = new ObserverStore(Database); reopened.Initialize(); var pending = reopened.PendingAddressWindow(scope.Id, work.Config)!;
        Assert.Equal("p2", pending.Fingerprint); await reopened.CommitAddressPageAsync(pending, new([], null, 0), default);
        Assert.Single(reopened.FollowPaths(Assert.Single(reopened.FollowTargets()).Id)); Assert.Single(reopened.Alerts(), a => a.Direction == "二层转出");
    }
    [Fact]
    public async Task DuplicateBAndMultipleParentsShareOneQueryButKeepSeparateEvidence()
    {
        var store = await Create(); var alias = _watch with { Id = "alias" }; await store.AddAsync(alias); await store.DiscoverFollowLinksAsync(default, _now);
        Assert.Equal(2, store.FollowTargets().Count); var work = Assert.Single(store.FollowWork(_now));
        await Complete(store, work, _now + 5000, Event(work.Config.Id, "second", "BBBB", "CCCC", 101, _now + 1000));
        Assert.Equal(2, store.Alerts().Count(a => a.Direction == "二层转出"));
        await store.SetTaskChecksAsync([_watch.Id], false); Assert.Single(store.FollowWork(_now + 5000));
        await store.RemoveWatchAsync("alias"); Assert.Empty(store.FollowWork(_now + 5000));
    }
    [Fact]
    public async Task ParentStopRejectsStaleBResponsesAndRetainsProgressForResume()
    {
        var store = await Create(); await store.DiscoverFollowLinksAsync(default, _now); var work = Assert.Single(store.FollowWork(_now)); var scope = store.AddressScope(work.ScopeId);
        var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, _now + 5000, 200, "h200", null); await store.BeginAddressWindowAsync(window, default);
        await store.SetTaskChecksAsync([_watch.Id], false); Assert.Empty(store.FollowWork(_now));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitAddressPageAsync(window, new([], null, 0), default));
        Assert.NotNull(store.PendingAddressWindow(scope.Id, work.Config)); await store.SetTaskChecksAsync([_watch.Id], true); Assert.Empty(store.FollowWork(_now));
        await store.StartCheckedTasksAsync(); Assert.True(await store.CommitAddressPageAsync(window, new([], null, 0), default));
    }
    [Fact]
    public async Task IgnoresIncomingZeroSelfTransferPriorTransfersAndUnknownSameBlockOrder()
    {
        var store = await Create(false);
        await store.CommitAsync(_watch, new(100, "h100", "h99", _now,
            [Event("root", "first", "AAAA", "BBBB", 100, _now), Event("root", "incoming", "XXXX", "AAAA", 100, _now, 1), Event("root", "zero", "AAAA", "ZZZZ", 100, _now, 2, amount: "0"), Event("root", "self", "AAAA", "AAAA", 100, _now, 3)]), default);
        await store.DiscoverFollowLinksAsync(default, _now); var work = Assert.Single(store.FollowWork(_now));
        await Complete(store, work, _now + 5000,
            Event(work.Config.Id, "unknown", "BBBB", "CCCC", 100, _now, -1), Event(work.Config.Id, "earlier", "BBBB", "CCCC", 100, _now, 0),
            Event(work.Config.Id, "later", "BBBB", "CCCC", 100, _now, 1), Event(work.Config.Id, "self-b", "BBBB", "BBBB", 101, _now + 1000), Event(work.Config.Id, "zero-b", "BBBB", "CCCC", 101, _now + 1000, amount: "0"));
        Assert.Equal("later", Assert.Single(store.FollowPaths(Assert.Single(store.FollowTargets()).Id)).SecondHash);
    }
    [Fact]
    public async Task WindowEndsAtConfiguredBoundaryAndCompletionNeverMeansGlobalNoTransfers()
    {
        var store = await Create(); await store.SaveFollowSettingsAsync(new(WindowMinutes: 60)); await store.DiscoverFollowLinksAsync(default, _now);
        var work = Assert.Single(store.FollowWork(_now)); Assert.Equal(_now + 3600000, work.UntilUtc);
        await Complete(store, work, work.UntilUtc, Event(work.Config.Id, "after-window", "BBBB", "CCCC", 101, work.UntilUtc));
        Assert.Empty(store.FollowWork(_now + 3600000)); Assert.Contains("窗口完成", Assert.Single(store.FollowTargets()).State);
        Assert.Equal(1, Assert.Single(store.FollowTargets()).Outgoing);
    }
    [Fact]
    public async Task DisablingFollowStopsQueriesAndSuppressesPendingFollowAlerts()
    {
        var store = await Create(); await store.DiscoverFollowLinksAsync(default, _now); var work = Assert.Single(store.FollowWork(_now));
        await Complete(store, work, _now + 5000, Event(work.Config.Id, "second", "BBBB", "CCCC", 101, _now + 1000));
        await store.SaveFollowSettingsAsync(new(Enabled: false)); Assert.Empty(store.FollowWork(_now + 5000));
        Assert.DoesNotContain(await store.TakePendingAlertsAsync(), a => a.Direction == "二层转出");
        await store.SaveFollowSettingsAsync(new()); Assert.Single(store.FollowWork(_now + 5000)); Assert.Single(store.FollowTargets());
    }
    [Fact]
    public async Task ReorgInvalidatesBothPathEvidenceAndAlertsAndCanRediscover()
    {
        var store = await Create(); await store.DiscoverFollowLinksAsync(default, _now); var work = Assert.Single(store.FollowWork(_now));
        await Complete(store, work, _now + 5000, Event(work.Config.Id, "second", "BBBB", "CCCC", 101, _now + 1000));
        await store.InvalidateAddressCaptureAsync(work.Config.Id, default);
        Assert.Empty(store.FollowPaths(Assert.Single(store.FollowTargets()).Id)); Assert.Empty(store.FollowWork(_now));
        Assert.All(store.Alerts(), a => Assert.Contains("失效", a.State)); store.ValidateIntegrity();
        await store.CommitAsync(_watch, new(100, "h100", "h99", _now, [Event("root", "first", "AAAA", "BBBB", 100, _now)]), default);
        await store.DiscoverFollowLinksAsync(default, _now); Assert.Single(store.FollowWork(_now)); Assert.DoesNotContain("失效", Assert.Single(store.FollowTargets()).State);
    }
    [Fact]
    public async Task ExplicitlyMonitoredBReusesItsRootQueryWithoutConcurrentFollowWork()
    {
        var store = await Create(); await store.DiscoverFollowLinksAsync(default, _now);
        await store.AddAsync(_watch with { Id = "b-task", Address = "BBBB" }); Assert.Empty(store.FollowWork(_now));
        await store.SetTaskChecksAsync(["b-task"], false); Assert.Single(store.FollowWork(_now));
    }
    [Fact]
    public async Task BackpressureDoesNotSkipDiscoveryAndRoundBudgetLimitsRequests()
    {
        var store = await Create(false); await store.SaveFollowSettingsAsync(new(MaxPending: 10, TargetsPerRound: 2));
        await store.CommitAsync(_watch, new(100, "h100", "h99", _now, Enumerable.Range(0, 12).Select(i => Event("root", $"first{i}", "AAAA", $"BBBB{i}", 100, _now, i)).ToArray()), default);
        await store.DiscoverFollowLinksAsync(default, _now); Assert.Equal(10, store.FollowSummary().Targets); Assert.Equal(1, store.FollowSummary().DiscoveryLimited); Assert.Equal(2, store.FollowWork(_now).Count);
        await store.SaveFollowSettingsAsync(new(MaxPending: 20, TargetsPerRound: 2)); await store.DiscoverFollowLinksAsync(default, _now);
        Assert.Equal(12, store.FollowSummary().Targets); Assert.Equal(0, store.FollowSummary().DiscoveryLimited);
    }
    [Fact]
    public async Task CancellationOptionsAndManualPriorityAreValidated()
    {
        var store = await Create(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.DiscoverFollowLinksAsync(new(true), _now)); Assert.Empty(store.FollowTargets());
        await Assert.ThrowsAsync<FormatException>(() => store.SaveFollowSettingsAsync(new(TargetsPerRound: 99)));
        await store.EnsureFollowForTransferAsync(_watch.Id, "first"); Assert.Single(store.FollowWork(_now));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnsureFollowForTransferAsync(_watch.Id, "missing"));
        Assert.Single(store.FollowTargets()); store.ValidateIntegrity();
    }
    [Fact]
    public async Task FairSchedulingAdvancesPastRecentlyPolledTargetsAndManualTargetGetsPriority()
    {
        var store = await Create(false); await store.SaveFollowSettingsAsync(new(TargetsPerRound: 2));
        await store.CommitAsync(_watch, new(100, "h100", "h99", _now, Enumerable.Range(0, 5).Select(i => Event("root", $"first{i}", "AAAA", $"BBBB{i}", 100, _now, i)).ToArray()), default);
        await store.DiscoverFollowLinksAsync(default, _now); var first = store.FollowWork(_now);
        foreach (var work in first) await store.ScheduleAddressAsync(work.ScopeId, _now + 30000, default);
        Assert.Empty(first.Select(w => w.ScopeId).Intersect(store.FollowWork(_now).Select(w => w.ScopeId)));
        await store.EnsureFollowForTransferAsync("root", "first4"); Assert.Equal("BBBB4", store.FollowWork(_now)[0].Config.Address);
    }
    [Fact]
    public async Task RemovingManualBSubscriptionPreservesAnActiveParentsSharedPendingFollowPage()
    {
        var store = await Create(); await store.DiscoverFollowLinksAsync(default, _now); var work = Assert.Single(store.FollowWork(_now));
        var bWatch = _watch with { Id = "b-watch", Address = "BBBB" }; await store.AddAsync(bWatch); await store.EnsureAddressScopeAsync([bWatch], default);
        var scope = store.AddressScope(work.ScopeId); var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, _now + 5000, 200, "h200", null);
        await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new([], "p2", 0), default);
        await store.RemoveWatchAsync(bWatch.Id); var pending = store.PendingAddressWindow(scope.Id, work.Config)!; Assert.Equal("p2", pending.Fingerprint);
        Assert.True(await store.CommitAddressPageAsync(pending, new([], null, 0), default)); store.ValidateIntegrity();
    }
    [Fact]
    public async Task ManualTransferSelectionMatchesTheChosenRecipientInsideMultiTransferTransaction()
    {
        var store = await Create(false);
        var b = TronAddress.FromHex("41" + new string('2', 40)); var other = TronAddress.FromHex("41" + new string('3', 40));
        await store.CommitAsync(_watch, new(100, "h100", "h99", _now,
            [Event("root", "multi", "AAAA", other, 100, _now, ordinal: 0), Event("root", "multi", "AAAA", b, 100, _now, ordinal: 1)]), default);
        await store.EnsureFollowForTransferAsync("root", "multi", recipient: b);
        Assert.Equal(b, Assert.Single(store.FollowTargets()).B);
        await store.EnsureFollowForAddressAsync("root", b); Assert.Single(store.FollowTargets());
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
