using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class TransferAlertTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverTransferAlerts", Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "test.db");
    private readonly MonitorConfig _watch = new("watch", "提醒钱包", Chain.Tron, "https://example.org", "contract", "address", 6, 100, 1, 30);
    private async Task<(ObserverStore Store, AddressWindow Window)> Create(long? time = null)
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(_watch);
        var scope = await store.EnsureAddressScopeAsync([_watch], default); var now = time ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await store.InitializeAddressBoundaryAsync(scope.Id, new(100, "h100", "h99", now), new Dictionary<string, long> { [_watch.Id] = now }, default);
        var window = new AddressWindow(scope.Id, _watch with { Id = scope.DataId }, now, now + 10000, 150, "h150", null);
        await store.BeginAddressWindowAsync(window, default); return (store, window);
    }
    private static Transfer Event(AddressWindow w, int ordinal = 0, bool incoming = false) => new($"{w.Config.Id}:tx:{ordinal}", w.Config.Id, 101, "h101", "tx", ordinal,
        incoming ? "other" : "address", incoming ? "address" : "other", "15673397", w.FromUtc + 1000);
    [Fact]
    public async Task OnlyCompletePublicationCreatesAlertsAndOverlapRestartDoNotRepeatDelivery()
    {
        var (store, window) = await Create();
        await store.CommitAddressPageAsync(window, new([Event(window)], "p2", 1), default); Assert.Empty(store.Alerts());
        var next = store.PendingAddressWindow(window.ScopeId, window.Config)!;
        await store.CommitAddressPageAsync(next, new([Event(window, 1, true)], null, 1), default);
        Assert.Equal(2, store.Alerts().Count); Assert.Equal(2, (await store.TakePendingAlertsAsync()).Count); Assert.Equal(2, store.UnreadAlertCount());
        var overlap = window with { ToUtc = window.ToUtc + 1000 }; await store.BeginAddressWindowAsync(overlap, default);
        await store.CommitAddressPageAsync(overlap, new([Event(window)], null, 1), default);
        var reopened = new ObserverStore(Database); reopened.Initialize(); Assert.Empty(await reopened.TakePendingAlertsAsync()); Assert.Equal(2, reopened.Alerts().Count);
        await reopened.MarkAlertsReadAsync(reopened.Alerts()[0].Id); Assert.Equal(1, reopened.UnreadAlertCount()); await reopened.MarkAlertsReadAsync(); Assert.Equal(0, reopened.UnreadAlertCount());
        Assert.Contains(reopened.Alerts(), r => r.Direction == "转入"); Assert.Contains(reopened.Alerts(), r => r.Direction == "转出"); Assert.All(reopened.Alerts(), r => Assert.Equal("15.673397", r.Amount));
    }
    [Fact]
    public async Task PreexistingHistoryIsNotPushedAndOfflineBackfillIsRecordedQuietly()
    {
        var old = DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeMilliseconds(); var (store, window) = await Create(old);
        await store.CommitAddressPageAsync(window, new([Event(window)], null, 1), default); Assert.Empty(store.Alerts());
        using (var c = new SqliteConnection($"Data Source={Database}")) { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE WatchNotificationStarts SET FromUtc=$old"; cmd.Parameters.AddWithValue("$old", old); cmd.ExecuteNonQuery(); }
        await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new([Event(window)], null, 1), default);
        Assert.Equal("历史补查", Assert.Single(store.Alerts()).State); Assert.Empty(await store.TakePendingAlertsAsync()); Assert.Equal(1, store.UnreadAlertCount());
        Assert.Empty(store.Alerts(includeHistorical: false)); Assert.Equal(0, store.UnreadAlertCount(includeHistorical: false));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var recent = new AddressWindow(window.ScopeId, window.Config, now - 300000, now, 200, "h200", null,
            PolicyStamp: store.AddressQueryStamp(window.Config), NewestFirst: true);
        Transfer newest = new($"{window.Config.Id}:newest:0", window.Config.Id, 190, "h190", "newest", 0, "address", "receiver", "1", now - 1000);
        await store.CommitRecentPageAsync(recent, new([newest], null, 1), default);
        Assert.Equal("newest", Assert.Single(store.Alerts(includeHistorical: false)).Hash);
        Assert.Equal(2, store.Alerts().Count); Assert.Equal("newest", store.Alerts()[0].Hash);
        Assert.Equal(1, store.UnreadAlertCount(includeHistorical: false));
    }
    [Fact]
    public async Task ReorganizationWithdrawsSavedAlertsInsteadOfSendingFalsePendingNotifications()
    {
        var (store, window) = await Create(); await store.CommitAddressPageAsync(window, new([Event(window)], null, 1), default);
        await store.InvalidateAddressCaptureAsync(window.Config.Id, default);
        Assert.Contains("已失效", Assert.Single(store.Alerts()).State); Assert.Empty(await store.TakePendingAlertsAsync()); store.ValidateIntegrity();
    }
    [Fact]
    public async Task DeletedTaskDoesNotDispatchPendingAndUserPreferencesSurviveRestart()
    {
        var (store, window) = await Create(); await store.CommitAddressPageAsync(window, new([Event(window)], null, 1), default);
        await store.RemoveWatchAsync(_watch.Id); Assert.Empty(await store.TakePendingAlertsAsync()); Assert.Equal("任务已停止", Assert.Single(store.Alerts()).State);
        await store.SaveNotificationSettingsAsync(new(false, false)); var reopened = new ObserverStore(Database);
        Assert.Equal(new NotificationPreferences(false, false), reopened.NotificationSettings());
    }
    [Fact]
    public async Task MarkingReadBeforeDesktopDispatchSuppressesUnnecessaryPopup()
    {
        var (store, window) = await Create(); await store.CommitAddressPageAsync(window, new([Event(window)], null, 1), default);
        await store.MarkAlertsReadAsync(); Assert.Empty(await store.TakePendingAlertsAsync()); Assert.False(Assert.Single(store.Alerts()).Unread);
    }
    [Fact]
    public async Task QueuedDesktopBatchRechecksCurrentStateWithoutChangingDeliveryMarkers()
    {
        var (store, window) = await Create();
        await store.CommitAddressPageAsync(window, new(Enumerable.Range(0, 4).Select(i => Event(window, i)).ToArray(), null, 1), default);
        var queued = await store.TakePendingAlertsAsync(); Assert.Equal(4, queued.Count);
        var before = DeliveryMarkers();
        await store.MarkAlertsReadAsync(queued[0].Id);
        Execute("UPDATE TransferAlerts SET State='Invalidated' WHERE Id=$id", ("$id", queued[1].Id));
        Execute("UPDATE TransferAlerts SET State='Historical' WHERE Id=$id", ("$id", queued[2].Id));

        var current = store.GetDeliverableAlerts(queued.Select(r => r.Id).Append(long.MaxValue).ToArray());

        Assert.Equal(queued[3].Id, Assert.Single(current).Id);
        Assert.Equal(before, DeliveryMarkers());
        Assert.Empty(await store.TakePendingAlertsAsync());
    }
    [Fact]
    public async Task QueuedDesktopBatchExcludesDeletedOrUnboundWatch()
    {
        var (store, window) = await Create();
        await store.CommitAddressPageAsync(window, new([Event(window)], null, 1), default);
        var queued = Assert.Single(await store.TakePendingAlertsAsync());
        Assert.Single(store.GetDeliverableAlerts([queued.Id]));
        Execute("DELETE FROM CaptureBindings WHERE WatchId=$watch", ("$watch", _watch.Id));
        Assert.Empty(store.GetDeliverableAlerts([queued.Id]));
        await store.RemoveWatchAsync(_watch.Id);
        Assert.Empty(store.GetDeliverableAlerts([queued.Id]));
    }
    [Fact]
    public async Task RevokedQuietObservationDoesNotHideStillValidCoalescedTransfer()
    {
        var (store, window) = await Create();
        await store.CommitAddressPageAsync(window, new([Event(window), Event(window, 1)], null, 1), default);
        var quietId = store.Alerts().Min(r => r.Id);
        Execute("UPDATE TransferAlerts SET Kind='CObservation',EventKey='cobs:test:Quiet',Direction='重点观察 · 已完成 · 5分钟未见C转出' WHERE Id=$id", ("$id", quietId));
        var queued = await store.TakePendingAlertsAsync();
        Assert.True(queued[0].IsPriorityObservation);
        Assert.Equal(2, store.GetDeliverableAlerts([quietId, queued[1].Id, quietId]).Count);

        Execute("UPDATE TransferAlerts SET State='Invalidated' WHERE Id=$id", ("$id", quietId));

        var current = Assert.Single(store.GetDeliverableAlerts(queued.Select(r => r.Id).ToArray()));
        Assert.Equal(queued[1].Id, current.Id); Assert.False(current.IsPriorityObservation);
        Assert.Equal("已失效 · 观察结果已撤销", store.Alerts().Single(r => r.Id == quietId).State);
        Execute("UPDATE TransferAlerts SET State='Invalidated' WHERE Id=$id", ("$id", current.Id));
        Assert.Equal("已失效 · 确认边界改变", store.Alerts().Single(r => r.Id == current.Id).State);
    }
    [Fact]
    public async Task DesktopRevalidationBoundsWorkAndNeverMarksUnpolledRowsDelivered()
    {
        var (store, window) = await Create();
        await store.CommitAddressPageAsync(window, new([Event(window)], null, 1), default);
        var id = Assert.Single(store.Alerts()).Id;
        Assert.Empty(store.GetDeliverableAlerts([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.GetDeliverableAlerts(new long[201]));
        Assert.Throws<ArgumentNullException>(() => store.GetDeliverableAlerts(null!));
        Assert.Single(store.GetDeliverableAlerts(Enumerable.Range(0, 200).Select(i => id + i).ToArray()));
        Assert.Equal(0, Assert.Single(DeliveryMarkers()).Value);
        Assert.Equal(id, Assert.Single(await store.TakePendingAlertsAsync()).Id);
    }
    [Fact]
    public async Task BlockModeAlsoQueuesAlertsAndCancelledCommitDoesNotQueueAnything()
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(_watch); var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000;
        var e = new Transfer("raw", _watch.Id, 100, "h100", "raw", 0, _watch.Address, "other", "0", now);
        var block = new BlockBatch(100, "h100", "h99", now, [e]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CommitAsync(_watch, block, new CancellationToken(true))); Assert.Empty(store.Alerts());
        await store.CommitAsync(_watch, block, default); Assert.Equal("0", Assert.Single(store.Alerts()).Amount);
    }
    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var c = new SqliteConnection($"Data Source={Database}"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var parameter in parameters) cmd.Parameters.AddWithValue(parameter.Name, parameter.Value);
        cmd.ExecuteNonQuery();
    }
    private IReadOnlyDictionary<long, long> DeliveryMarkers()
    {
        using var c = new SqliteConnection($"Data Source={Database}"); c.Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id,DeliveredUtc FROM TransferAlerts ORDER BY Id";
        using var reader = cmd.ExecuteReader(); Dictionary<long, long> markers = [];
        while (reader.Read()) markers.Add(reader.GetInt64(0), reader.GetInt64(1));
        return markers;
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
