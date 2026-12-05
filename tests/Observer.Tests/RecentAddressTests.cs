using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class RecentAddressTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverRecentAddress", Guid.NewGuid().ToString("N"));
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private string Database => Path.Combine(_root, "test.db");
    private long Started => _now - 86400000L;
    private static string Address(char hex) => TronAddress.FromHex("41" + new string(hex, 40));
    private MonitorConfig Watch => new("watch", "近期优先验证", Chain.Tron, "https://example.org", "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", Address('1'), 6, 100, 1, 30);

    private async Task<(ObserverStore Store, AddressScope Scope, AddressWindow History, AddressWindow Recent)> Create()
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(Watch);
        var scope = await store.EnsureAddressScopeAsync([Watch], default);
        await store.InitializeAddressBoundaryAsync(scope.Id, new(100, "h100", "h99", Started), new Dictionary<string, long> { [Watch.Id] = Started }, default);
        using (var c = Open())
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE WatchNotificationStarts SET FromUtc=$time";
            cmd.Parameters.AddWithValue("$time", Started); cmd.ExecuteNonQuery();
        }
        var config = Watch with { Id = scope.DataId };
        var history = new AddressWindow(scope.Id, config, Started, Started + 60000, 1000, "h1000", null);
        await store.BeginAddressWindowAsync(history, default);
        await store.CommitAddressPageAsync(history, new([Event(history, "old-staged", Started + 1000, 101)], "history-page-2", 1), default);
        var recent = new AddressWindow(scope.Id, config, _now - 300000, _now, 2000, "h2000", null,
            PolicyStamp: store.AddressQueryStamp(config), NewestFirst: true);
        return (store, store.AddressScope(scope.Id), history, recent);
    }

    private static Transfer Event(AddressWindow w, string hash, long time, long height = 1900, string? to = null, string amount = "1000000") =>
        new($"{w.Config.Id}:{hash}:0", w.Config.Id, height, $"h{height}", hash, 0, w.Config.Address, to ?? Address('2'), amount, time, 0);

    private SqliteConnection Open()
    {
        var c = new SqliteConnection($"Data Source={Database}"); c.Open(); return c;
    }
    private long Count(string table)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM " + table; return (long)cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task RecentPartialPagePublishesConfirmedEventsAndAlertsWithoutTouchingHistoricalJob()
    {
        var (store, scope, history, recent) = await Create();
        var pendingBefore = store.PendingAddressWindow(scope.Id, history.Config)!;
        var e = Event(recent, "recent", _now - 1000);
        await store.CommitRecentPageAsync(recent, new([e], "more-recent-pages", 1), default);

        Assert.Equal("recent", Assert.Single(store.Recent()).Hash);
        Assert.Equal("recent", Assert.Single(await store.TakePendingAlertsAsync()).Hash);
        Assert.Equal(scope.CoveredUtc, store.AddressScope(scope.Id).CoveredUtc);
        Assert.Equal(scope.BoundaryHeight, store.AddressScope(scope.Id).BoundaryHeight);
        Assert.Equal(pendingBefore, store.PendingAddressWindow(scope.Id, history.Config));
        Assert.Equal(1, Count("AddressStaging"));
        var state = store.RecentAddress(scope.Id); Assert.Equal("Partial", state.State); Assert.Equal(0, state.CoveredUtc);
        Assert.Empty(store.Notices()); store.ValidateIntegrity();
    }

    [Fact]
    public async Task CompleteRecentWindowProvesOnlyItsOwnRangeAndLeavesHistoricalGapOpen()
    {
        var (store, scope, history, recent) = await Create();
        await store.CommitRecentPageAsync(recent, new([Event(recent, "newest", _now - 1000)], null, 1), default);
        var state = store.RecentAddress(scope.Id);
        Assert.Equal("Complete", state.State); Assert.Equal(recent.FromUtc, state.FromUtc); Assert.Equal(recent.ToUtc, state.CoveredUtc);
        Assert.Equal(recent.BoundaryHeight, state.BoundaryHeight); Assert.True(state.LastCompleteUtc > 0);
        Assert.Equal(scope.CoveredUtc, store.AddressScope(scope.Id).CoveredUtc);
        Assert.NotNull(store.PendingAddressWindow(scope.Id, history.Config));
        Assert.False(await store.RecordSilenceAsync(Watch, store.Position(Watch.Id), true, default));
        Assert.Empty(store.Notices());
    }

    [Fact]
    public async Task CompleteOverlappingRangesMergeButDisjointRangesNeverInventCoverage()
    {
        var (store, scope, _, recent) = await Create();
        await store.CommitRecentPageAsync(recent, new([], null, 0), default);
        var overlap = recent with { FromUtc = _now - 60000, ToUtc = _now + 60000, BoundaryHeight = 2001, BoundaryHash = "h2001" };
        await store.CommitRecentPageAsync(overlap, new([], null, 0), default);
        var merged = store.RecentAddress(scope.Id);
        Assert.Equal(recent.FromUtc, merged.FromUtc); Assert.Equal(overlap.ToUtc, merged.CoveredUtc);

        var disjoint = recent with { FromUtc = _now + 120000, ToUtc = _now + 180000, BoundaryHeight = 2002, BoundaryHash = "h2002" };
        await store.CommitRecentPageAsync(disjoint, new([], null, 0), default);
        var isolated = store.RecentAddress(scope.Id);
        Assert.Equal(disjoint.FromUtc, isolated.FromUtc); Assert.Equal(disjoint.ToUtc, isolated.CoveredUtc);
        Assert.True(isolated.FromUtc > overlap.ToUtc);
    }

    [Fact]
    public async Task PartialProbePreservesPreviousCompleteRangeButCannotClaimNewCoverage()
    {
        var (store, scope, _, recent) = await Create();
        await store.CommitRecentPageAsync(recent, new([], null, 0), default);
        var complete = store.RecentAddress(scope.Id);
        var partial = recent with { FromUtc = _now - 60000, ToUtc = _now + 60000, BoundaryHeight = 2001, BoundaryHash = "h2001" };
        await store.CommitRecentPageAsync(partial, new([Event(partial, "new-partial", _now + 1000)], "more", 1), default);
        var current = store.RecentAddress(scope.Id);
        Assert.Equal("Partial", current.State); Assert.Equal(complete.FromUtc, current.FromUtc); Assert.Equal(complete.CoveredUtc, current.CoveredUtc);
        Assert.Equal(complete.LastCompleteUtc, current.LastCompleteUtc);
        Assert.Equal(scope.CoveredUtc, store.AddressScope(scope.Id).CoveredUtc);
    }

    [Fact]
    public async Task StaleSourceCanPublishPositiveEvidenceButNeverProveRecentCoverage()
    {
        var (store, scope, _, recent) = await Create();
        var stale = recent with { SourceFresh = false }; var e = Event(stale, "verified-but-source-stale", _now - 1000);
        await store.CommitRecentPageAsync(stale, new([e], null, 1), default);
        var state = store.RecentAddress(scope.Id);
        Assert.Equal("SourceStale", state.State); Assert.NotEmpty(state.Error);
        Assert.Equal(0, state.LastCompleteUtc); Assert.Equal(0, state.CoveredUtc);
        Assert.Equal("verified-but-source-stale", Assert.Single(store.Recent()).Hash);
        Assert.Equal(scope.CoveredUtc, store.AddressScope(scope.Id).CoveredUtc); Assert.Empty(store.Notices());
        await store.CommitRecentPageAsync(recent, new([e], null, 1), default);
        Assert.Equal("Complete", store.RecentAddress(scope.Id).State); Assert.Empty(store.RecentAddress(scope.Id).Error);
        Assert.Equal(recent.ToUtc, store.RecentAddress(scope.Id).CoveredUtc); Assert.Single(store.Recent());
    }

    [Fact]
    public async Task RepeatedProbeAndLaterHistoricalCatchupDeduplicateEventsAndNotifications()
    {
        var (store, scope, history, recent) = await Create();
        var e = Event(recent, "recent", _now - 1000);
        await store.CommitRecentPageAsync(recent, new([e], null, 1), default);
        await store.CommitRecentPageAsync(recent, new([e], null, 1), default);
        Assert.Single(store.Recent()); Assert.Single(store.Alerts(), a => a.Hash == "recent");

        await store.CommitAddressPageAsync(store.PendingAddressWindow(scope.Id, history.Config)!, new([], null, 0), default);
        var catchup = history with { ToUtc = recent.ToUtc, BoundaryHeight = recent.BoundaryHeight, BoundaryHash = recent.BoundaryHash };
        await store.BeginAddressWindowAsync(catchup, default);
        await store.CommitAddressPageAsync(catchup, new([e], null, 1), default);
        Assert.Equal(2, store.Recent().Count); Assert.Single(store.Alerts(), a => a.Hash == "recent");
        Assert.Equal(recent.ToUtc, store.AddressScope(scope.Id).CoveredUtc); store.ValidateIntegrity();
    }

    [Fact]
    public async Task ConflictingRecentEvidenceRollsBackOtherEventsAndRecentStateAtomically()
    {
        var (store, scope, history, recent) = await Create();
        var e = Event(recent, "recent", _now - 1000); await store.CommitRecentPageAsync(recent, new([e], null, 1), default);
        var before = store.RecentAddress(scope.Id); var pending = store.PendingAddressWindow(scope.Id, history.Config);
        var conflict = e with { RawAmount = "2" };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitRecentPageAsync(recent,
            new([Event(recent, "must-roll-back", _now - 2000), conflict], null, 2), default));
        Assert.Single(store.Recent()); Assert.Equal(before, store.RecentAddress(scope.Id));
        Assert.Equal(pending, store.PendingAddressWindow(scope.Id, history.Config)); Assert.Equal(1, Count("AddressStaging"));
    }

    [Fact]
    public async Task RecentEvidenceCannotConflictWithUnpublishedHistoricalStaging()
    {
        var (store, scope, history, recent) = await Create();
        var expanded = history with { ToUtc = recent.ToUtc, BoundaryHeight = recent.BoundaryHeight, BoundaryHash = recent.BoundaryHash };
        var e = Event(recent, "shared-unpublished", _now - 1000);
        await store.BeginAddressWindowAsync(expanded, default);
        await store.CommitAddressPageAsync(expanded, new([e], "pending-history", 1), default);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitRecentPageAsync(recent, new([e with { RawAmount = "2" }], null, 1), default));
        Assert.Empty(store.Recent()); Assert.Equal("pending-history", store.PendingAddressWindow(scope.Id, history.Config)!.Fingerprint);
        Assert.Equal(1, Count("AddressStaging")); Assert.Equal(0, store.RecentAddress(scope.Id).CoveredUtc);
    }

    [Fact]
    public async Task MatchingHistoricalStagingDoesNotBlockRecentPublicationOrDuplicateLaterCommit()
    {
        var (store, scope, history, recent) = await Create();
        var expanded = history with { ToUtc = recent.ToUtc, BoundaryHeight = recent.BoundaryHeight, BoundaryHash = recent.BoundaryHash };
        var e = Event(recent, "same-unpublished", _now - 1000);
        await store.BeginAddressWindowAsync(expanded, default);
        await store.CommitAddressPageAsync(expanded, new([e], "pending-history", 1), default);
        await store.CommitRecentPageAsync(recent, new([e], null, 1), default);
        Assert.Equal("same-unpublished", Assert.Single(store.Recent()).Hash);
        await store.CommitAddressPageAsync(store.PendingAddressWindow(scope.Id, history.Config)!, new([], null, 0), default);
        Assert.Single(store.Recent()); Assert.Single(store.Alerts(), a => a.Hash == "same-unpublished");
        Assert.Equal(recent.ToUtc, store.AddressScope(scope.Id).CoveredUtc);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("remove")]
    public async Task StoppedOrRemovedSubscriptionRejectsLateRecentResult(string action)
    {
        var (store, scope, _, recent) = await Create();
        if (action == "pause") await store.SetSingleTaskRunningAsync(Watch.Id, false, false);
        else await store.RemoveWatchAsync(Watch.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitRecentPageAsync(recent,
            new([Event(recent, "stale", _now - 1000)], null, 1), default));
        Assert.Empty(store.Recent()); Assert.Equal(0, store.RecentAddress(scope.Id).CoveredUtc);
    }

    [Fact]
    public async Task CancelledRecentCommitPublishesNothingAndKeepsHistoricalCursor()
    {
        var (store, scope, history, recent) = await Create(); var pending = store.PendingAddressWindow(scope.Id, history.Config);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CommitRecentPageAsync(recent,
            new([Event(recent, "cancelled", _now - 1000)], null, 1), new(true)));
        Assert.Empty(store.Recent()); Assert.Equal(pending, store.PendingAddressWindow(scope.Id, history.Config));
        Assert.Equal(0, store.RecentAddress(scope.Id).CoveredUtc);
    }

    [Theory]
    [InlineData("index-lag")]
    [InlineData("endpoint")]
    [InlineData("credential")]
    public async Task ChangedQueryPolicyRejectsThePreviousRecentWindow(string change)
    {
        var (store, scope, _, recent) = await Create();
        var previous = recent with { PolicyStamp = store.AddressQueryStamp(recent.Config) };
        var node = new NodeConnection(Watch.Chain, change == "endpoint" ? "https://another.example.org" : Watch.Endpoint,
            change == "credential" ? "rotated-fixture-key" : "", IndexLagSeconds: change == "index-lag" ? 60 : 30, OverlapSeconds: 120);
        await store.SaveConnectionAsync(node);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitRecentPageAsync(previous,
            new([Event(previous, "stale-policy", _now - 1000)], null, 1), default));
        Assert.Empty(store.Recent()); Assert.Equal(0, store.RecentAddress(scope.Id).CoveredUtc);
        var config = recent.Config with { Endpoint = node.Endpoint, ApiKey = node.ApiKey };
        var current = recent with { Config = config, PolicyStamp = store.AddressQueryStamp(config) };
        await store.CommitRecentPageAsync(current, new([Event(current, "current-policy", _now - 1000)], null, 1), default);
        Assert.Equal("current-policy", Assert.Single(store.Recent()).Hash);
    }

    [Fact]
    public async Task PartialAfterPolicyChangeCannotRelabelOldCompleteCoverage()
    {
        var (store, scope, _, recent) = await Create();
        await store.CommitRecentPageAsync(recent, new([], null, 0), default);
        await store.SaveConnectionAsync(new(Watch.Chain, Watch.Endpoint, "", IndexLagSeconds: 60, OverlapSeconds: 120));
        var partial = recent with
        {
            FromUtc = _now - 60000, ToUtc = _now + 60000, BoundaryHeight = 2001, BoundaryHash = "h2001",
            PolicyStamp = store.AddressQueryStamp(recent.Config)
        };
        await store.CommitRecentPageAsync(partial, new([Event(partial, "new-policy-partial", _now + 1000)], "more", 1), default);
        var changed = store.RecentAddress(scope.Id);
        Assert.Equal("Partial", changed.State); Assert.Equal(0, changed.LastCompleteUtc); Assert.Equal(0, changed.CoveredUtc);
        var completed = partial with { FromUtc = _now - 30000, ToUtc = _now + 120000, BoundaryHeight = 2002, BoundaryHash = "h2002" };
        await store.CommitRecentPageAsync(completed, new([], null, 0), default);
        Assert.Equal(completed.FromUtc, store.RecentAddress(scope.Id).FromUtc);
        Assert.Equal(completed.ToUtc, store.RecentAddress(scope.Id).CoveredUtc);
    }

    [Fact]
    public async Task SchedulingUnderNewPolicyCannotCarryPreviousCoverageForward()
    {
        var (store, scope, _, recent) = await Create();
        await store.CommitRecentPageAsync(recent, new([], null, 0), default);
        await store.SaveConnectionAsync(new(Watch.Chain, Watch.Endpoint, "", IndexLagSeconds: 60, OverlapSeconds: 120));
        var stamp = store.AddressQueryStamp(recent.Config);
        await store.ScheduleRecentAddressAsync(scope.Id, _now + 10000, default, "Waiting", "fixture failure", stamp);
        var scheduled = store.RecentAddress(scope.Id);
        Assert.Equal(0, scheduled.CoveredUtc); Assert.Equal(0, scheduled.LastCompleteUtc); Assert.Equal(stamp, scheduled.ConnectionStamp);
        var current = recent with { FromUtc = _now - 30000, ToUtc = _now + 60000, BoundaryHeight = 2001, BoundaryHash = "h2001", PolicyStamp = stamp };
        await store.CommitRecentPageAsync(current, new([], null, 0), default);
        Assert.Equal(current.FromUtc, store.RecentAddress(scope.Id).FromUtc);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "unexpected-fingerprint")]
    public async Task RecentCommitRequiresNewestFirstUnpagedWindow(bool newestFirst, string? fingerprint)
    {
        var (store, scope, _, recent) = await Create();
        var invalid = recent with { NewestFirst = newestFirst, Fingerprint = fingerprint };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitRecentPageAsync(invalid, new([], null, 0), default));
        Assert.Empty(store.Recent()); Assert.Equal(scope.CoveredUtc, store.AddressScope(scope.Id).CoveredUtc);
    }

    [Fact]
    public async Task TrackingCleanupPreservesExplicitRootRecentCoverageAndRemovesHiddenRecentScopes()
    {
        var (store, scope, history, recent) = await Create();
        await store.CommitRecentPageAsync(recent, new([Event(recent, "a-to-b", _now - 1000)], null, 1), default);
        await store.DiscoverFollowLinksAsync(default, _now);
        var b = Assert.Single(store.FollowWork(_now)); var bScope = store.AddressScope(b.ScopeId);
        var bRecent = new AddressWindow(b.ScopeId, b.Config, bScope.StartUtc, _now, 2000, "h2000", null,
            PolicyStamp: store.AddressQueryStamp(b.Config), NewestFirst: true);
        await store.CommitRecentPageAsync(bRecent, new([Event(bRecent, "b-to-c", _now - 500, 1901, Address('3'))], null, 1), default);
        await store.EvaluateCObservationsAsync(default, _now);
        var c = Assert.Single(store.AutomaticCWork(_now)); var cScope = store.AddressScope(c.ScopeId);
        var cRecent = new AddressWindow(c.ScopeId, c.Config, cScope.StartUtc, _now, 2000, "h2000", null,
            PolicyStamp: store.AddressQueryStamp(c.Config), NewestFirst: true);
        await store.CommitRecentPageAsync(cRecent, new([], null, 0), default);
        var rootRecent = store.RecentAddress(scope.Id); Assert.Equal(3, Count("RecentAddressScopes"));

        await store.ClearResultsAsync(DataClearScope.Tracking);
        Assert.Equal(rootRecent, store.RecentAddress(scope.Id)); Assert.Equal(1, Count("RecentAddressScopes"));
        Assert.Equal(0, store.RecentAddress(b.ScopeId).CoveredUtc); Assert.Equal(0, store.RecentAddress(c.ScopeId).CoveredUtc);
        Assert.NotNull(store.PendingAddressWindow(scope.Id, history.Config)); Assert.Empty(store.FollowTargets()); store.ValidateIntegrity();
    }

    [Fact]
    public async Task FiveMinuteQuietNeedsCompleteRecentProofForBothBAndCWithoutInventingHistoricalCoverage()
    {
        var (store, rootScope, history, recent) = await Create();
        await store.CommitRecentPageAsync(recent, new([Event(recent, "a-to-b", _now - 1000)], null, 1), default);
        await store.DiscoverFollowLinksAsync(default, _now);
        var b = Assert.Single(store.FollowWork(_now)); var bScope = store.AddressScope(b.ScopeId);
        var bRecent = new AddressWindow(b.ScopeId, b.Config, bScope.StartUtc, _now, 2000, "h2000", null,
            PolicyStamp: store.AddressQueryStamp(b.Config), NewestFirst: true);
        await store.CommitRecentPageAsync(bRecent, new([Event(bRecent, "b-to-c", _now - 500, 1901, Address('3'))], "more", 1), default);
        await store.EvaluateCObservationsAsync(default, _now);
        var c = Assert.Single(store.AutomaticCWork(_now)); var cScope = store.AddressScope(c.ScopeId);
        var deadline = _now - 500 + 300000;
        var cRecent = new AddressWindow(c.ScopeId, c.Config, cScope.StartUtc, deadline, 3000, "h3000", null,
            PolicyStamp: store.AddressQueryStamp(c.Config), NewestFirst: true);
        var bFinish = bRecent with { ToUtc = deadline, BoundaryHeight = 3000, BoundaryHash = "h3000" };
        await store.CommitRecentPageAsync(cRecent, new([], "more", 1), default);
        await store.CommitRecentPageAsync(bFinish, new([], "more", 1), default);
        await store.EvaluateCObservationsAsync(default, deadline + 1);
        Assert.DoesNotContain(store.Alerts(), a => a.IsPriorityObservation);

        await store.CommitRecentPageAsync(bFinish, new([], null, 0), default);
        await store.EvaluateCObservationsAsync(default, deadline + 1);
        Assert.DoesNotContain(store.Alerts(), a => a.IsPriorityObservation);
        await store.CommitRecentPageAsync(cRecent with { SourceFresh = false }, new([], null, 0), default);
        await store.EvaluateCObservationsAsync(default, deadline + 1);
        Assert.DoesNotContain(store.Alerts(), a => a.IsPriorityObservation);
        await store.CommitRecentPageAsync(cRecent, new([], null, 0), default);
        await store.EvaluateCObservationsAsync(default, deadline + 1);
        Assert.Contains(store.Alerts(), a => a.IsPriorityObservation);
        Assert.Contains("5分钟未见", Assert.Single(store.FollowPaths(Assert.Single(store.FollowTargets()).Id)).Observation);
        Assert.Equal(bScope.CoveredUtc, store.AddressScope(b.ScopeId).CoveredUtc);
        Assert.Equal(cScope.CoveredUtc, store.AddressScope(c.ScopeId).CoveredUtc);
        Assert.NotNull(store.PendingAddressWindow(rootScope.Id, history.Config));

        var incomplete = bFinish with { ToUtc = deadline + 10000, BoundaryHeight = 3001, BoundaryHash = "h3001" };
        await store.CommitRecentPageAsync(incomplete, new([], "more", 1), default);
        await store.EvaluateCObservationsAsync(default, deadline + 10001);
        Assert.DoesNotContain(await store.TakePendingAlertsAsync(), a => a.IsPriorityObservation);
        Assert.Contains(store.Alerts(), a => a.IsPriorityObservation && a.State.Contains("失效")); store.ValidateIntegrity();
    }

    [Fact]
    public async Task ReorganizationRevokesRecentProofAndRejectsInflightOldRevision()
    {
        var (store, scope, _, recent) = await Create();
        await store.CommitRecentPageAsync(recent, new([Event(recent, "before-reorg", _now - 1000)], null, 1), default);
        await store.InvalidateAddressCaptureAsync(scope.DataId, default);
        Assert.Equal(0, store.RecentAddress(scope.Id).CoveredUtc); Assert.Empty(store.Recent());
        await store.InitializeAddressBoundaryAsync(scope.Id, new(100, "h100", "h99", Started), new Dictionary<string, long> { [Watch.Id] = Started }, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitRecentPageAsync(recent,
            new([Event(recent, "stale-after-reorg", _now - 500)], null, 1), default));
        var renewed = recent with { Revision = store.CanonicalRevision() };
        await store.CommitRecentPageAsync(renewed, new([Event(renewed, "after-reorg", _now - 1000)], null, 1), default);
        Assert.Equal("after-reorg", Assert.Single(store.Recent()).Hash); Assert.Equal("Complete", store.RecentAddress(scope.Id).State);
        store.ValidateIntegrity();
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
