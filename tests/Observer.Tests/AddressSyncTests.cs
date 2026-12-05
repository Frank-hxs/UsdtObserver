using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class AddressSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverAddressSync", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "test.db");
    private readonly MonitorConfig _watch = new("watch", "地址监听", Chain.Tron, "https://example.org", "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", TronAddress.FromHex("41" + new string('1', 40)), 6, 100, 1, 30);
    private async Task<(ObserverStore Store, AddressScope Scope, AddressWindow Window)> Create()
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(_watch);
        var scope = await store.EnsureAddressScopeAsync([_watch], default);
        await store.InitializeAddressBoundaryAsync(scope.Id, new(100, "h100", "h99", 1000), new Dictionary<string, long> { [_watch.Id] = 1000 }, default);
        var config = _watch with { Id = scope.DataId };
        return (store, store.AddressScope(scope.Id), new(scope.Id, config, 1000, 41000, 150, "h150", null));
    }
    private static Transfer Event(AddressWindow w, string tx, long time = 2000) => new($"{w.Config.Id}:{tx}:0", w.Config.Id, 101, "h101", tx, 0, w.Config.Address, TronAddress.FromHex("41" + new string('2', 40)), "1", time);
    [Fact]
    public async Task SilencePeriodCanChangeWithoutRescanningButStaleRuleCannotWriteNotice()
    {
        var (store, _, window) = await Create(); await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([], null, 0), default);
        var position = store.Position(_watch.Id); var changed = _watch with { SilenceSeconds = 60, Label = "新名称" };
        await store.UpdateWatchAsync(changed); Assert.Equal(position, store.Position(_watch.Id));
        Assert.False(await store.RecordSilenceAsync(_watch, position, true, default));
        Assert.Equal(60, Assert.Single(store.Configs()).SilenceSeconds);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpdateWatchAsync(changed with { Address = "different-address" }));
    }
    [Fact]
    public async Task PartialPagesSurviveRestartWithoutAdvancingCoverageOrPublishingEvents()
    {
        var (store, scope, window) = await Create(); await store.BeginAddressWindowAsync(window, default);
        Assert.False(await store.CommitAddressPageAsync(window, new([Event(window, "one")], "p2", 1), default));
        Assert.Equal(999, store.AddressScope(scope.Id).CoveredUtc); Assert.Empty(store.Recent());
        var reopened = new ObserverStore(Database); var resume = reopened.PendingAddressWindow(scope.Id, window.Config)!;
        Assert.Equal("p2", resume.Fingerprint); Assert.Equal(window.FromUtc, resume.FromUtc); Assert.Equal(window.ToUtc, resume.ToUtc);
        Assert.True(await reopened.CommitAddressPageAsync(resume, new([Event(window, "two", 5000)], null, 1), default));
        Assert.Equal(41000, reopened.AddressScope(scope.Id).CoveredUtc); Assert.Equal(2, reopened.Recent().Count); Assert.Null(reopened.PendingAddressWindow(scope.Id, window.Config));
    }
    [Fact]
    public async Task LiveSessionDropsOfflinePageButPreservesPublishedEvidence()
    {
        var (store, scope, window) = await Create();
        await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([Event(window, "published")], null, 1), default);
        var pending = window with { FromUtc = 41001, ToUtc = 47000 };
        await store.BeginAddressWindowAsync(pending, default);
        await store.CommitAddressPageAsync(pending, new([Event(pending, "partial", 42000)], "offline-page", 1), default);
        var reopened = new ObserverStore(Database);
        reopened.BeginLiveSession(50000);
        Assert.Null(reopened.PendingAddressWindow(scope.Id, window.Config));
        var bounded = await reopened.RestrictAddressSessionAsync(reopened.AddressScope(scope.Id), default);
        Assert.Equal(50000, bounded.StartUtc);
        Assert.Equal(49999, bounded.CoveredUtc);
        Assert.Equal(0, bounded.LastSuccessUtc);
        Assert.Equal(0, reopened.Position(_watch.Id).AnchorUtc);
        Assert.Equal("published", Assert.Single(reopened.Recent()).Hash);
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.BeginAddressWindowAsync(pending, default));
        var live = window with { FromUtc = 50000, ToUtc = 55000 };
        await reopened.BeginAddressWindowAsync(live, default);
        await reopened.CommitAddressPageAsync(live, new([], "current-page", 0), default);
        await reopened.RestrictAddressSessionAsync(scope, default);
        Assert.Equal("current-page", reopened.PendingAddressWindow(scope.Id, window.Config)!.Fingerprint);
    }
    [Fact]
    public async Task RepeatingCursorCannotPublishPartialEventsOrAdvanceCheckpoint()
    {
        var (store, scope, window) = await Create(); await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([Event(window, "one")], "same", 1), default);
        var next = store.PendingAddressWindow(scope.Id, window.Config)!;
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitAddressPageAsync(next, new([Event(window, "two")], "same", 1), default));
        Assert.Equal(999, store.AddressScope(scope.Id).CoveredUtc); Assert.Empty(store.Recent());
    }
    [Fact]
    public async Task NewPendingWindowAndFailureBothBlockSilenceEvenWithHealthyArgument()
    {
        var (store, scope, window) = await Create(); await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([], null, 0), default);
        var position = store.Position(_watch.Id); Assert.True(SilenceRule.IsEligible(position.AnchorUtc, position.TimeUtc, 30, true));
        var next = window with { ToUtc = 81000, BoundaryHeight = 160, BoundaryHash = "h160" };
        await store.BeginAddressWindowAsync(next, default);
        Assert.False(await store.RecordSilenceAsync(_watch, position, true, default));
        await store.AddressFailureAsync(scope.Id, "429", DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds(), default);
        Assert.False(await store.RecordSilenceAsync(_watch, position, true, default)); Assert.Empty(store.Notices());
    }
    [Fact]
    public async Task LateIndexedOutflowCorrectsPreviouslyIssuedSilenceNotice()
    {
        var (store, scope, window) = await Create(); await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([], null, 0), default);
        Assert.True(await store.RecordSilenceAsync(_watch, store.Position(_watch.Id), true, default));
        var overlap = window with { ToUtc = 81000, BoundaryHeight = 160, BoundaryHash = "h160" };
        await store.BeginAddressWindowAsync(overlap, default);
        await store.CommitAddressPageAsync(overlap, new([Event(overlap, "late", 20000)], null, 1), default);
        Assert.Equal("已失效 · 索引迟到事件", Assert.Single(store.Notices()).State);
        Assert.Equal(20000, store.Position(_watch.Id).AnchorUtc);
    }
    [Fact]
    public async Task ReorganizationArchivesEventsAndRevokesCoverageAndNotices()
    {
        var (store, scope, window) = await Create(); await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([Event(window, "one")], null, 1), default);
        Assert.True(await store.RecordSilenceAsync(_watch, store.Position(_watch.Id), true, default));
        await store.InvalidateAddressCaptureAsync(scope.DataId, default);
        Assert.Empty(store.Recent()); Assert.Equal(0, store.AddressScope(scope.Id).CoveredUtc); Assert.Equal("已失效 · 确认边界改变", Assert.Single(store.Notices()).State);
    }
    [Fact]
    public async Task OverlapDeduplicatesEventsAndConflictingPageRollsBack()
    {
        var (store, _, window) = await Create(); await store.BeginAddressWindowAsync(window, default);
        var e = Event(window, "one"); await store.CommitAddressPageAsync(window, new([e], null, 1), default);
        await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new([e], null, 1), default); Assert.Single(store.Recent());
        await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([e], "p2", 1), default);
        var resume = store.PendingAddressWindow(window.ScopeId, window.Config)!;
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitAddressPageAsync(resume, new([e with { RawAmount = "2" }], null, 1), default));
        Assert.Single(store.Recent()); Assert.NotNull(store.PendingAddressWindow(window.ScopeId, window.Config));
    }
    [Fact]
    public async Task WindowCannotBeBoundToAnotherAddressOrAdvanceOnCancellation()
    {
        var (store, _, window) = await Create();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.BeginAddressWindowAsync(window with { Config = window.Config with { Address = "other" } }, default));
        await store.BeginAddressWindowAsync(window, default);
        using var stop = new CancellationTokenSource(); stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CommitAddressPageAsync(window, new([Event(window, "one")], null, 1), stop.Token));
        Assert.Empty(store.Recent()); Assert.Equal(999, store.AddressScope(window.ScopeId).CoveredUtc);
    }
    [Fact]
    public async Task QualityPanelReportsFailureAndIncompletePaginationAccurately()
    {
        var (store, scope, window) = await Create(); await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([], "p2", 0), default);
        var row = Assert.Single(store.AddressQuality()); Assert.Equal("分页未完成", row.State); Assert.Equal(1, row.PendingPages); Assert.Equal("尚未完成", row.LastSuccess);
        await store.AddressFailureAsync(scope.Id, "fixture-limit", DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds(), default);
        row = Assert.Single(store.AddressQuality()); Assert.Equal("等待恢复", row.State); Assert.Equal("fixture-limit", row.LastError);
    }
    [Fact]
    public async Task QueryPolicyChangeCannotCommitOldPendingPage()
    {
        var (store, _, window) = await Create(); await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([], "p2", 0), default);
        var resumed = store.PendingAddressWindow(window.ScopeId, window.Config)!;
        await store.SaveConnectionAsync(new(_watch.Chain, _watch.Endpoint, "", IndexLagSeconds: 60, OverlapSeconds: 120));
        Assert.Null(store.PendingAddressWindow(window.ScopeId, window.Config));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitAddressPageAsync(resumed, new([], null, 0), default));
        Assert.Equal(999, store.AddressScope(window.ScopeId).CoveredUtc);
    }
    [Fact]
    public async Task EventSeenByAnotherAddressCorrectsAffectedSendersOldNotice()
    {
        var (store, _, window) = await Create(); await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new([], null, 0), default);
        Assert.True(await store.RecordSilenceAsync(_watch, store.Position(_watch.Id), true, default));
        var b = _watch with { Id = "recipient", Address = TronAddress.FromHex("41" + new string('2', 40)) }; await store.AddAsync(b);
        var scope = await store.EnsureAddressScopeAsync([b], default);
        await store.InitializeAddressBoundaryAsync(scope.Id, new(100, "h100", "h99", 1000), new Dictionary<string, long> { [b.Id] = 1000 }, default);
        var recipientWindow = window with { ScopeId = scope.Id, Config = window.Config with { Address = b.Address } };
        await store.BeginAddressWindowAsync(recipientWindow, default);
        await store.CommitAddressPageAsync(recipientWindow, new([Event(window, "late", 20000)], null, 1), default);
        Assert.Equal("已失效 · 索引迟到事件", Assert.Single(store.Notices()).State);
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
