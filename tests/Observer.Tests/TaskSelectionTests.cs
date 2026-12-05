using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class TaskSelectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverTaskSelection", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "test.db");
    private readonly MonitorConfig _watch = new("watch", "任务一", Chain.Tron, "https://example.org", "contract", "address", 6, 100, 1, 30);
    private async Task<ObserverStore> Create(bool enabled = true)
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(_watch with { Enabled = enabled }); return store;
    }
    private async Task<(AddressScope Scope, AddressWindow Window)> Pending(ObserverStore store)
    {
        var scope = await store.EnsureAddressScopeAsync([_watch], default);
        await store.InitializeAddressBoundaryAsync(scope.Id, new(100, "h100", "h99", 1000), new Dictionary<string, long> { [_watch.Id] = 1000 }, default);
        var window = new AddressWindow(scope.Id, _watch with { Id = scope.DataId }, 1000, 41000, 150, "h150", null);
        await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new([new($"{scope.DataId}:tx:0", scope.DataId, 101, "h101", "tx", 0, _watch.Address, "recipient", "1", 2000)], "next", 1), default);
        return (scope, store.PendingAddressWindow(scope.Id, window.Config)!);
    }
    [Fact]
    public async Task CheckingAloneNeverEnablesCaptureAndStartAppliesOnlyCheckedTasks()
    {
        var store = await Create(false); await store.AddAsync(_watch with { Id = "other", Enabled = false });
        await store.SetTaskChecksAsync([_watch.Id], true);
        Assert.Empty(store.CaptureConfigs()); Assert.Equal(new("watch", true, false), store.TaskParticipation().Single(t => t.Id == "watch"));
        Assert.Equal(1, await store.StartCheckedTasksAsync()); Assert.True(store.AutoStart);
        Assert.Equal("watch", Assert.Single(store.Configs(), c => c.Enabled).Id);
        Assert.Single(store.CaptureConfigs()); Assert.False(store.Configs().Single(c => c.Id == "other").Enabled);
    }
    [Fact]
    public async Task RestartPreservesCheckedButNotYetStartedWithoutExpandingRunningSet()
    {
        var store = await Create(); await store.StartCheckedTasksAsync();
        await store.AddAsync(_watch with { Id = "waiting", Enabled = false }); await store.SetTaskChecksAsync(["waiting"], true);
        var reopened = new ObserverStore(Database); reopened.Initialize(); reopened.ValidateIntegrity();
        Assert.True(reopened.AutoStart); Assert.Equal(2, reopened.TaskParticipation().Count(t => t.Checked));
        Assert.Equal("watch", Assert.Single(reopened.Configs(), c => c.Enabled).Id);
    }
    [Fact]
    public async Task UncheckingLastTaskStopsAutoStartAndPreservesPendingWindowForResume()
    {
        var store = await Create(); await store.StartCheckedTasksAsync(); var (scope, window) = await Pending(store);
        await store.SetTaskChecksAsync([_watch.Id], false);
        Assert.False(store.AutoStart); Assert.Empty(store.CaptureConfigs());
        Assert.NotNull(store.PendingAddressWindow(scope.Id, window.Config));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitAddressPageAsync(window, new([], null, 0), default));
        Assert.Empty(store.Recent()); Assert.Equal(999, store.AddressScope(scope.Id).CoveredUtc);
        await store.SetTaskChecksAsync([_watch.Id], true); await store.StartCheckedTasksAsync();
        Assert.True(await store.CommitAddressPageAsync(window, new([], null, 0), default));
        Assert.Single(store.Recent()); Assert.Equal(41000, store.AddressScope(scope.Id).CoveredUtc); store.ValidateIntegrity();
    }
    [Fact]
    public async Task SharedAddressKeepsOtherAliasActiveAndDoesNotDiscardStagedPages()
    {
        var store = await Create(); var (scope, window) = await Pending(store);
        var alias = _watch with { Id = "alias" }; await store.AddAsync(alias); await store.EnsureAddressScopeAsync([_watch, alias], default);
        await store.StartCheckedTasksAsync(); await store.SetTaskChecksAsync([_watch.Id], false);
        Assert.True(store.AutoStart); Assert.Equal("alias", Assert.Single(store.WatchesForCapture(scope.DataId)).Id);
        Assert.True(await store.CommitAddressPageAsync(window, new([], null, 0), default)); Assert.Single(store.Recent());
        Assert.Equal(2, store.Configs().Count); Assert.Single(store.CaptureConfigs());
    }
    [Fact]
    public async Task EmptySelectionDoesNotStartAndDoesNotDestroySavedConfigurations()
    {
        var store = await Create(); await store.StartCheckedTasksAsync(); await store.SetTaskChecksAsync([_watch.Id], false);
        Assert.Equal(0, await store.StartCheckedTasksAsync()); Assert.False(store.AutoStart); Assert.Empty(store.CaptureConfigs()); Assert.Single(store.Configs());
    }
    [Fact]
    public async Task InvalidBulkOrCancelledChangesRollBackAllSelectionsAndRunFlags()
    {
        var store = await Create(); await store.StartCheckedTasksAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetTaskChecksAsync([_watch.Id, "missing"], false));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SetTaskChecksAsync([_watch.Id], false, new(true)));
        Assert.Equal(new("watch", true, true), Assert.Single(store.TaskParticipation())); Assert.True(store.AutoStart); store.ValidateIntegrity();
    }
    [Fact]
    public async Task SingleStartFromGlobalPauseDoesNotStartOtherCheckedTasks()
    {
        var store = await Create(); await store.AddAsync(_watch with { Id = "target", Enabled = false });
        await store.SetAutoStartAsync(false); await store.SetSingleTaskRunningAsync("target", true, false);
        Assert.Equal(2, store.TaskParticipation().Count(t => t.Checked)); Assert.True(store.AutoStart);
        Assert.Equal("target", Assert.Single(store.Configs(), c => c.Enabled).Id);
    }
    [Fact]
    public async Task SingleStartPreservesRunningTasksButDoesNotStartPendingChecks()
    {
        var store = await Create(); await store.StartCheckedTasksAsync();
        await store.AddAsync(_watch with { Id = "target", Enabled = false }); await store.AddAsync(_watch with { Id = "waiting", Enabled = false });
        await store.SetTaskChecksAsync(["waiting"], true); await store.SetSingleTaskRunningAsync("target", true, true);
        Assert.Equal(new[] { "target", "watch" }, store.Configs().Where(c => c.Enabled).Select(c => c.Id).Order());
        await store.SetSingleTaskRunningAsync("target", false, true);
        Assert.Equal(new("target", true, false), store.TaskParticipation().Single(t => t.Id == "target"));
        Assert.Equal(3, await store.StartCheckedTasksAsync());
    }
    [Fact]
    public async Task OnlyCheckStopsOthersButDoesNotStartNewTarget()
    {
        var store = await Create(); await store.StartCheckedTasksAsync(); await store.AddAsync(_watch with { Id = "target", Enabled = false });
        await store.SetOnlyTaskCheckedAsync("target");
        Assert.Equal("target", Assert.Single(store.TaskParticipation(), t => t.Checked).Id);
        Assert.Empty(store.CaptureConfigs()); Assert.False(store.AutoStart);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetOnlyTaskCheckedAsync("missing"));
        Assert.Equal("target", Assert.Single(store.TaskParticipation(), t => t.Checked).Id);
    }
    [Fact]
    public async Task UncheckedTaskHistoryRemainsSearchableAndPendingAlertsCannotPopUp()
    {
        var store = await Create(); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000;
        await store.CommitAsync(_watch, new(100, "h100", "h99", now,
            [new("e", _watch.Id, 100, "h100", "tx", 0, _watch.Address, "recipient", "15673397", now)]), default);
        Assert.Single(store.Alerts()); var position = store.Position(_watch.Id);
        await store.SetTaskChecksAsync([_watch.Id], false);
        Assert.Single(store.SearchTransactions(new(WatchId: _watch.Id)).Rows);
        Assert.Single(store.SearchTransactions(new(WatchId: "@active")).Rows);
        Assert.Empty(await store.TakePendingAlertsAsync()); Assert.Single(store.Alerts()); Assert.Equal(position, store.Position(_watch.Id));
    }
    [Fact]
    public async Task DeletedTasksCannotBeResurrectedAndDeletingLastEnabledTaskClearsAutoStart()
    {
        var store = await Create(); await store.AddAsync(_watch with { Id = "idle", Enabled = false }); await store.StartCheckedTasksAsync();
        await store.RemoveWatchAsync(_watch.Id); Assert.False(store.AutoStart);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetTaskChecksAsync([_watch.Id], true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetSingleTaskRunningAsync(_watch.Id, true, true));
        Assert.Equal("idle", Assert.Single(store.Configs()).Id); store.ValidateIntegrity();
    }
    [Fact]
    public async Task VersionFiveMigrationBacksUpAndPreservesExistingEnabledIntent()
    {
        var store = await Create(); await store.AddAsync(_watch with { Id = "idle", Enabled = false });
        using (var c = new SqliteConnection($"Data Source={Database}"))
        {
            c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "DROP TABLE CObservations; ALTER TABLE TransferAlerts DROP COLUMN Kind; DROP TABLE FollowLinks; DROP TABLE FollowCursors; DROP INDEX ix_events_sender_id; ALTER TABLE TransferAlerts DROP COLUMN FirstHash; ALTER TABLE TransferAlerts DROP COLUMN RootAddress; DROP TABLE WatchSelections; PRAGMA user_version=5"; cmd.ExecuteNonQuery();
        }
        store.Initialize(); store.Initialize(); store.ValidateIntegrity();
        Assert.Equal(new("watch", true, true), store.TaskParticipation().Single(t => t.Id == "watch"));
        Assert.Equal(new("idle", false, false), store.TaskParticipation().Single(t => t.Id == "idle"));
        Assert.Single(Directory.GetFiles(_root, "*.before-v6-*.db"));
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
