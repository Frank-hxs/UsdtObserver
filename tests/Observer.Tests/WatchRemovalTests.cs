using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class WatchRemovalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverWatchRemoval", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "test.db");
    private readonly MonitorConfig _watch = new("watch", "fixture", Chain.Tron, "https://example.org", "contract", "address", 6, 100, 1, 30);
    private async Task<(ObserverStore Store, AddressScope Scope, AddressWindow Window)> Create()
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(_watch); await store.SetAutoStartAsync(true);
        var scope = await store.EnsureAddressScopeAsync([_watch], default);
        await store.InitializeAddressBoundaryAsync(scope.Id, new(100, "h100", "h99", 1000), new Dictionary<string, long> { [_watch.Id] = 1000 }, default);
        var window = new AddressWindow(scope.Id, _watch with { Id = scope.DataId }, 1000, 41000, 150, "h150", null);
        await store.BeginAddressWindowAsync(window, default);
        return (store, scope, window);
    }
    private static Transfer Event(AddressWindow w, string hash) => new($"{w.Config.Id}:{hash}:0", w.Config.Id, 101, "h101", hash, 0, w.Config.Address, "recipient", "1", 2000);
    [Fact]
    public async Task RemovingAliasPreservesOtherSubscriptionAndSharedPendingWindow()
    {
        var (store, scope, window) = await Create(); var alias = _watch with { Id = "alias" }; await store.AddAsync(alias);
        await store.EnsureAddressScopeAsync([_watch, alias], default);
        await store.CommitAddressPageAsync(window, new([Event(window, "one")], "next", 1), default);
        Assert.True(await store.RemoveWatchAsync(_watch.Id));
        Assert.Equal("alias", Assert.Single(store.Configs()).Id); Assert.True(store.AutoStart);
        var pending = store.PendingAddressWindow(scope.Id, window.Config)!; Assert.Equal("next", pending.Fingerprint);
        Assert.True(await store.CommitAddressPageAsync(pending, new([], null, 0), default)); Assert.Single(store.Recent());
        var reopened = new ObserverStore(Database); reopened.Initialize(); reopened.ValidateIntegrity();
        Assert.Equal("alias", Assert.Single(reopened.Configs()).Id);
    }
    [Fact]
    public async Task LastSubscriberRemovalKeepsEvidenceAndNodeButDiscardsUnfinishedPage()
    {
        var (store, scope, window) = await Create(); await store.CommitAddressPageAsync(window, new([Event(window, "committed")], null, 1), default);
        var position = store.Position(_watch.Id); await store.RecordSilenceAsync(_watch, position, true, default);
        var notices = store.Notices().Count; var node = store.Connection(Chain.Tron);
        var next = window with { ToUtc = 81000 }; await store.BeginAddressWindowAsync(next, default);
        await store.CommitAddressPageAsync(next, new([Event(window, "partial")], "next", 1), default);
        Assert.True(await store.RemoveWatchAsync(_watch.Id));
        Assert.Empty(store.Configs()); Assert.Empty(store.CaptureConfigs()); Assert.Empty(store.AddressQuality()); Assert.False(store.AutoStart);
        Assert.Single(store.Recent()); Assert.Equal(notices, store.Notices().Count); Assert.Equal(node, store.Connection(Chain.Tron));
        Assert.Null(store.PendingAddressWindow(scope.Id, window.Config)); Assert.Equal("Retired", store.AddressScope(scope.Id).State);
        Assert.Equal(0, Count("AddressStaging")); store.ValidateIntegrity();
    }
    [Fact]
    public async Task RemovingOneAddressDoesNotCancelAnotherAddressOnSameAsset()
    {
        var (store, scope, window) = await Create(); var other = _watch with { Id = "other", Address = "other-address" }; await store.AddAsync(other);
        var otherScope = await store.EnsureAddressScopeAsync([other], default);
        await store.InitializeAddressBoundaryAsync(otherScope.Id, new(100, "h100", "h99", 1000), new Dictionary<string, long> { [other.Id] = 1000 }, default);
        var otherWindow = window with { ScopeId = otherScope.Id, Config = window.Config with { Address = other.Address } };
        await store.BeginAddressWindowAsync(otherWindow, default);
        await store.RemoveWatchAsync(_watch.Id);
        Assert.NotNull(store.PendingAddressWindow(otherScope.Id, otherWindow.Config)); Assert.Null(store.PendingAddressWindow(scope.Id, window.Config));
        Assert.True(await store.CommitAddressPageAsync(otherWindow, new([], null, 0), default)); Assert.True(store.AutoStart);
    }
    [Fact]
    public async Task StaleQueriesAndEditsCannotRestoreRemovedTaskOrCreateNewNotices()
    {
        var (store, scope, window) = await Create(); await store.CommitAddressPageAsync(window, new([], null, 0), default);
        var position = store.Position(_watch.Id); var next = window with { ToUtc = 81000 }; await store.BeginAddressWindowAsync(next, default);
        await store.RemoveWatchAsync(_watch.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnsureAddressScopeAsync([_watch], default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.BeginAddressWindowAsync(next, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitAddressPageAsync(next, new([], null, 0), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpdateWatchAsync(_watch));
        Assert.False(await store.RecordSilenceAsync(_watch, position, true, default));
        await store.AnalyzeRisksAsync(_watch, default);
        Assert.Empty(store.Notices()); Assert.Equal(0, Count("AddressBindings")); Assert.Empty(store.Configs()); store.ValidateIntegrity();
    }
    [Fact]
    public async Task CancellationAndRepeatedRemovalAreSafeAndInternalCaptureCannotBeRemoved()
    {
        var (store, scope, _) = await Create();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RemoveWatchAsync(_watch.Id, new CancellationToken(true)));
        Assert.Single(store.Configs()); Assert.False(await store.RemoveWatchAsync(scope.DataId)); Assert.True(store.AutoStart);
        Assert.True(await store.RemoveWatchAsync(_watch.Id)); Assert.False(await store.RemoveWatchAsync(_watch.Id)); store.ValidateIntegrity();
    }
    [Fact]
    public async Task NewlyAddedTaskReusesHistoryWithoutRestoringOldSubscription()
    {
        var (store, scope, window) = await Create(); await store.CommitAddressPageAsync(window, new([Event(window, "one")], null, 1), default);
        await store.RemoveWatchAsync(_watch.Id); var fresh = _watch with { Id = "fresh" }; await store.AddAsync(fresh);
        var newScope = await store.EnsureAddressScopeAsync([fresh], default);
        Assert.Equal(scope.Id, newScope.Id); Assert.Single(store.Recent()); Assert.Equal("fresh", Assert.Single(store.Configs()).Id);
        store.ValidateIntegrity();
    }
    private long Count(string table)
    {
        using var db = new SqliteConnection($"Data Source={Database}"); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)cmd.ExecuteScalar()!;
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
