using System.Globalization;
using System.Numerics;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlMonitoringTests
{
    private const string EvmA = "0x1111111111111111111111111111111111111111";
    private const string EvmB = "0x222222222222222222222222222222222222abcd";
    private const string EvmSimilar = "0x333333333333333333333333333333333333abcd";
    private const string EvmC = "0x4444444444444444444444444444444444444444";
    private static string Tron(int value) => TronAddress.FromHex("41" + value.ToString("x40", CultureInfo.InvariantCulture));
    private static MonitorConfig Watch(bool tron = false, string id = "watch") => new(id, "MySQL 离线业务验收", tron ? Chain.Tron : Chain.Ethereum,
        "https://example.invalid", tron ? "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t" : "0x" + new string('f', 40), tron ? Tron(1) : EvmA, 6, 100, 1, 30);
    private static Transfer Event(MonitorConfig config, string hash, long height, long time, string? from = null, string? to = null,
        string amount = "1000000", int ordinal = 0, int index = 0) => new($"{config.Id}:{hash}:{ordinal}", config.Id, height,
            $"h{height}", hash, ordinal, from ?? config.Address, to ?? (config.Chain == Chain.Tron ? Tron(2) : EvmB), amount, time, index);
    private static BlockBatch Block(long height, long time, params Transfer[] events) => new(height, $"h{height}", $"h{height - 1}", time, events);

    [MySqlFact]
    public async Task DuplicateEvidenceAndConflictsKeepEventsAndCursorAtomic()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var store = fixture.Monitor; store.Initialize(); var watch = Watch(); await store.AddAsync(watch);
        var original = Event(watch, "first", 100, 1000);
        await store.CommitAsync(watch, Block(100, 1000, original, original), default);
        Assert.Single(store.Recent()); Assert.Equal(100, store.Position(watch.Id).Height);
        var good = Event(watch, "would-roll-back", 101, 2000);
        var collision = Event(watch, "first", 101, 2000, to: EvmC);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitAsync(watch, Block(101, 2000, good, collision), default));
        Assert.Equal("first", Assert.Single(store.Recent()).Hash);
        Assert.Equal(100, store.Position(watch.Id).Height); Assert.Single(store.RecentBlocks(watch.Id));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitAsync(watch, Block(102, 3000), default));
        await store.CommitAsync(watch, Block(101, 2000, good), default);
        Assert.Equal(101, store.Position(watch.Id).Height); Assert.Equal(2, store.Recent().Count);
        store.ValidateIntegrity(); Assert.False(File.Exists(fixture.MonitorPath));
    }

    [MySqlFact]
    public async Task RecentLaneEnrichesKnownOrderAndRollsBackAConflictingPage()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var lane = await CreateRecentLaneAsync(fixture);
        var original = Event(lane.Recent.Config, new string('a', 64), 150, lane.Now - 1000, index: -1);
        await lane.Store.CommitRecentPageAsync(lane.Recent, new([original], null, 1), default);
        await lane.Store.CommitRecentPageAsync(lane.Recent, new([original with { TxIndex = 2 }], null, 1), default);
        Assert.Equal(2, Scalar(fixture, "SELECT TxIndex FROM Events WHERE EventKey=@key", ("@key", original.Key)));
        var state = lane.Store.RecentAddress(lane.Scope.Id);
        var added = Event(lane.Recent.Config, new string('b', 64), 151, lane.Now - 900);
        await Assert.ThrowsAsync<InvalidDataException>(() => lane.Store.CommitRecentPageAsync(lane.Recent,
            new([added, original with { RawAmount = "2" }], null, 2), default));
        Assert.Equal(original.TxHash, Assert.Single(lane.Store.Recent()).Hash);
        Assert.Equal(state, lane.Store.RecentAddress(lane.Scope.Id));
        Assert.NotNull(lane.Store.PendingAddressWindow(lane.Scope.Id, lane.History.Config));
        Assert.Equal(1, Scalar(fixture, "SELECT COUNT(*) FROM AddressStaging"));
        Assert.Equal(lane.Scope.CoveredUtc, lane.Store.AddressScope(lane.Scope.Id).CoveredUtc);
    }

    [MySqlFact]
    public async Task HistoricalPaginationRejectsConflictingDuplicatesAndPublishesOnce()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var lane = await CreateRecentLaneAsync(fixture);
        var pending = lane.Store.PendingAddressWindow(lane.Scope.Id, lane.History.Config)!;
        var staged = Event(lane.History.Config, "old-staged", 101, lane.History.FromUtc + 1000);
        await Assert.ThrowsAsync<InvalidDataException>(() => lane.Store.CommitAddressPageAsync(pending,
            new([staged with { RawAmount = "2" }], null, 1), default));
        Assert.Equal(pending, lane.Store.PendingAddressWindow(lane.Scope.Id, lane.History.Config));
        Assert.Empty(lane.Store.Recent());
        Assert.True(await lane.Store.CommitAddressPageAsync(pending, new([staged], null, 1), default));
        Assert.Equal("old-staged", Assert.Single(lane.Store.Recent()).Hash);
        Assert.Null(lane.Store.PendingAddressWindow(lane.Scope.Id, lane.History.Config));
        Assert.Equal(0, Scalar(fixture, "SELECT COUNT(*) FROM AddressStaging"));
        Assert.Equal(lane.History.ToUtc, lane.Store.AddressScope(lane.Scope.Id).CoveredUtc);
        Assert.Equal(1, Scalar(fixture, "SELECT COUNT(*) FROM AddressWindows"));
    }

    [MySqlFact]
    public async Task SearchPreservesUint256PrefixTaskFiltersFrozenPagesAndRevisionReset()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var store = fixture.Monitor; store.Initialize(); var watch = Watch(tron: true); await store.AddAsync(watch);
        var maximum = (BigInteger.Pow(2, 256) - 1).ToString(CultureInfo.InvariantCulture);
        var events = Enumerable.Range(0, 130).Select(i => Event(watch, i.ToString("x64", CultureInfo.InvariantCulture), 100, 1000,
            from: i % 2 == 0 ? watch.Address : Tron(2), to: i % 2 == 0 ? Tron(2) : watch.Address,
            amount: i == 0 ? maximum : (i + 1).ToString(CultureInfo.InvariantCulture), ordinal: i)).ToArray();
        await store.CommitAsync(watch, Block(100, 1000, events), default);
        var large = store.SearchTransactions(new(WatchId: watch.Id, Minimum: Amount.Format(maximum, 6), Maximum: Amount.Format(maximum, 6)));
        Assert.Equal(Amount.Format(maximum, 6), Assert.Single(large.Rows).Amount);
        var prefix = store.SearchTransactions(new(watch.Address[..6], TransactionField.Sender, WatchId: watch.Id, Direction: TransferDirection.Outgoing));
        Assert.Equal(65, prefix.Rows.Count); Assert.All(prefix.Rows, row => Assert.Equal(watch.Address, row.From));
        Assert.Empty(store.SearchTransactions(new(watch.Address[..6].ToLowerInvariant(), TransactionField.Sender,
            WatchId: watch.Id, Direction: TransferDirection.Outgoing)).Rows);
        var search = new TransactionSearch(WatchId: watch.Id); var first = store.SearchTransactions(search);
        Assert.Equal(100, first.Rows.Count); Assert.True(first.HasMore); var tail = first.Rows[^1];
        var lateHash = new string('f', 64);
        await store.CommitAsync(watch, Block(101, 2000, Event(watch, lateHash, 101, 2000)), default);
        var second = store.SearchTransactions(search, new(tail.TimeUtc, tail.Id), first.SnapshotId, first.Revision);
        Assert.Equal(30, second.Rows.Count); Assert.False(second.HasMore);
        Assert.Empty(first.Rows.Select(row => row.Id).Intersect(second.Rows.Select(row => row.Id)));
        Assert.DoesNotContain(second.Rows, row => row.Hash == lateHash);
        Assert.Equal(lateHash, store.SearchTransactions(search).Rows[0].Hash);
        await store.RollbackAsync(watch.Id, store.RecentBlocks(watch.Id).Single(block => block.Height == 100), "h101", default);
        var reset = store.SearchTransactions(search, new(tail.TimeUtc, tail.Id), first.SnapshotId, first.Revision);
        Assert.True(reset.Reset); Assert.Equal(100, reset.Rows.Count); Assert.True(reset.Revision > first.Revision);
        Assert.ThrowsAny<OperationCanceledException>(() => store.SearchTransactions(search, token: new(true)));
    }

    [MySqlFact]
    public async Task ReorganizationArchivesForkAndInvalidatesRiskAndSilenceWithoutReusingActiveUniqueness()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var store = fixture.Monitor; store.Initialize(); var watch = Watch(); await store.AddAsync(watch);
        await store.CommitAsync(watch, Block(100, 1000, Event(watch, "first", 100, 1000)), default);
        await store.CommitAsync(watch, Block(101, 41000, Event(watch, "real", 101, 41000, EvmB, EvmC),
            Event(watch, "similar", 101, 41000, EvmSimilar, EvmC, index: 1)), default);
        Assert.Contains(store.Paths(), path => path.A == EvmA && path.B == EvmB && path.C == EvmC);
        await store.AnalyzeRisksAsync(watch, default); Assert.Single(store.Risks());
        Assert.True(await store.RecordSilenceAsync(watch, store.Position(watch.Id), true, default));
        Assert.False(await fixture.Monitor.RecordSilenceAsync(watch, store.Position(watch.Id), true, default));
        var revision = store.CanonicalRevision(); var snapshot = store.Position(watch.Id);
        var ancestor = store.RecentBlocks(watch.Id).Single(block => block.Height == 100);
        await store.RollbackAsync(watch.Id, ancestor, "h101", default);
        Assert.Equal(100, store.Position(watch.Id).Height); Assert.Equal("first", Assert.Single(store.Recent()).Hash);
        Assert.Equal(2, Scalar(fixture, "SELECT COUNT(*) FROM OrphanedEvents"));
        Assert.Equal(1, Scalar(fixture, "SELECT COUNT(DISTINCT ReorgId) FROM OrphanedEvents"));
        Assert.Equal("已失效 · 链回滚", Assert.Single(store.Notices()).State);
        Assert.Equal("已失效 · 链回滚", Assert.Single(store.Risks()).State);
        Assert.True(store.CanonicalRevision() > revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RollbackAsync(watch.Id, ancestor, "h101", default));
        await store.CommitAsync(watch, new(101, "fork101", "h100", 41000, []), default);
        Assert.False(await store.RecordSilenceAsync(watch, snapshot, true, default));
        Assert.True(await store.RecordSilenceAsync(watch, store.Position(watch.Id), true, default));
        Assert.Single(store.Notices(), row => row.State == "有效"); store.ValidateIntegrity();
    }

    [MySqlFact]
    public async Task DualWindowProofPublishesStrictObservationAndLateRepeatPaymentWithdrawsIt()
    {
        await using var fixture = await MySqlFixture.CreateAsync(); var observation = await CreateObservationAsync(fixture);
        Assert.Empty(observation.Store.StrictQuietPage().Rows);
        await observation.Store.CommitObservationPageAsync(observation.Id, Proof(observation, observation.B), new([], null, 0), default);
        await observation.Store.EvaluateCObservationsAsync(default, observation.Now);
        Assert.Empty(observation.Store.StrictQuietPage().Rows);
        await observation.Store.CommitObservationPageAsync(observation.Id, Proof(observation, observation.C), new([], null, 0), default);
        await observation.Store.EvaluateCObservationsAsync(default, observation.Now + 1);
        var row = Assert.Single(observation.Store.StrictQuietPage().Rows);
        Assert.Equal((Tron(1), Tron(2), Tron(3), 5), (row.A, row.B, row.C, row.WindowMinutes));
        var path = Assert.Single(observation.Store.FollowPaths(row.LinkId, observationId: row.ObservationId));
        Assert.Equal(row.SecondHash, path.SecondHash);
        Assert.DoesNotContain(await observation.Store.ObservationCloseoutWorkAsync(observation.Now + 2), work => work.ObservationIds.Contains(observation.Id));
        var late = Event(observation.B.Config, new string('c', 64), 150, observation.Deadline, Tron(2), Tron(3), amount: "1");
        await PublishHistoryAsync(observation.Store, observation.B, observation.Deadline, late);
        Assert.Empty(observation.Store.StrictQuietPage().Rows);
        Assert.Single(observation.Store.FollowTargets());
    }

    [MySqlFact]
    public async Task ObservationProofsRejectChangedPolicyAndPausedParent()
    {
        await using var fixture = await MySqlFixture.CreateAsync(); var observation = await CreateObservationAsync(fixture);
        var stale = Proof(observation, observation.B);
        var node = observation.Store.Connection(Chain.Tron)!;
        await observation.Store.SaveConnectionAsync(node with { IndexLagSeconds = node.IndexLagSeconds + 1 });
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => observation.Store.CommitObservationPageAsync(observation.Id, stale, new([], null, 0), default));
        Assert.Empty(observation.Store.StrictQuietPage().Rows);
        var fresh = Proof(observation, observation.B);
        await observation.Store.SetSingleTaskRunningAsync(observation.Watch.Id, false, false);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => observation.Store.CommitObservationPageAsync(observation.Id, fresh, new([], null, 0), default));
        Assert.Empty(await observation.Store.ObservationCloseoutWorkAsync(observation.Now));
        Assert.Empty(observation.Store.StrictQuietPage().Rows);
    }

    [MySqlFact]
    public async Task ConcurrentStoresClaimNotificationsOnceAndReadWhileWriterIsHeld()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var store = fixture.Monitor; store.Initialize(); var watch = Watch(); await store.AddAsync(watch);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000;
        var events = Enumerable.Range(0, 12).Select(index => Event(watch, index.ToString("x64", CultureInfo.InvariantCulture), 100, now, ordinal: index)).ToArray();
        await store.CommitAsync(watch, Block(100, now, events), default);
        var other = fixture.Monitor;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<IReadOnlyList<TransferAlert>> Claim(ObserverStore actor) => Task.Run(async () =>
        { await start.Task; return await actor.TakePendingAlertsAsync(); });
        var firstClaim = Claim(store); var secondClaim = Claim(other); start.SetResult();
        var claims = await Task.WhenAll(firstClaim, secondClaim);
        Assert.Equal(12, claims.Sum(batch => batch.Count));
        Assert.Equal(12, claims.SelectMany(batch => batch).Select(alert => alert.Id).Distinct().Count());
        Assert.Empty(await other.TakePendingAlertsAsync());
        using var writer = RelationalConnection.Open(fixture.MonitorPath, ""); using var transaction = writer.BeginTransaction();
        using (var update = writer.CreateCommand())
        {
            update.Transaction = transaction;
            // Lock one known ledger row without changing the public evidence.
            update.CommandText = "UPDATE Events SET Amount=Amount WHERE EventKey=$key";
            update.Parameters.AddWithValue("$key", store.DataId(watch.Id) + ":" + events[0].TxHash + ":0");
            update.ExecuteNonQuery();
        }
        var page = await Task.Run(() => other.SearchTransactions(new(WatchId: watch.Id))).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(12, page.Rows.Count); transaction.Rollback();
    }

    [MySqlFact]
    public async Task CleanupPreservesLedgerAndIntentAndSnapshotReopensAsLegacyRecoveryCopy()
    {
        await using var fixture = await MySqlFixture.CreateAsync(); var observation = await CreateObservationAsync(fixture);
        await observation.Store.CommitObservationPageAsync(observation.Id, Proof(observation, observation.B), new([], null, 0), default);
        await observation.Store.CommitObservationPageAsync(observation.Id, Proof(observation, observation.C), new([], null, 0), default);
        await observation.Store.EvaluateCObservationsAsync(default, observation.Now);
        await observation.Store.SetAutoStartAsync(true);
        var before = observation.Store.PreviewCleanup(DataClearScope.AllResults); Assert.True(before.Total > 0);
        var ledger = Scalar(fixture, "SELECT COUNT(*) FROM Events"); var configs = observation.Store.Configs().ToArray();
        var backup = Path.Combine(fixture.Root, "before-cleanup.db");
        await observation.Store.BackupAsync(backup);
        var result = await observation.Store.ClearResultsAsync(DataClearScope.AllResults, backupPath: backup);
        Assert.Equal(before, result); Assert.Equal(0, observation.Store.PreviewCleanup(DataClearScope.AllResults).Total);
        Assert.Equal(ledger, Scalar(fixture, "SELECT COUNT(*) FROM Events"));
        Assert.Equal(configs, observation.Store.Configs()); Assert.True(observation.Store.AutoStart);
        Assert.Equal(backup, observation.Store.LastCleanup()!.BackupPath);
        var recovered = new ObserverStore(backup); recovered.ValidateIntegrity(); recovered.Initialize();
        Assert.Equal(ledger, recovered.SearchTransactions(new(WatchId: "")).Rows.Count);
        Assert.Single(recovered.FollowTargets()); Assert.Single(recovered.StrictQuietPage().Rows);
        Assert.True(recovered.AutoStart); Assert.Equal(configs, recovered.Configs());
    }

    [MySqlFact]
    public async Task TaskSelectionAndPreferencesPersistAcrossIndependentStoreInstances()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var store = fixture.Monitor; store.Initialize(); var watch = Watch(); await store.AddAsync(watch);
        await store.AddAsync(watch with { Id = "second", Address = EvmC, Enabled = false });
        await store.SaveNotificationSettingsAsync(new(false, false));
        await store.SaveFollowSettingsAsync(new(WindowMinutes: 5, CObservationMinutes: 3));
        await store.SetTaskChecksAsync(["second"], true);
        Assert.False(store.AutoStart); Assert.False(store.Configs().Single(config => config.Id == "second").Enabled);
        Assert.Equal(2, await store.StartCheckedTasksAsync()); Assert.True(store.AutoStart);
        await store.SetTaskChecksAsync([watch.Id], false);
        Assert.Equal("second", Assert.Single(store.Configs(), config => config.Enabled).Id);
        await store.SetOnlyTaskCheckedAsync(watch.Id);
        var reopened = fixture.Monitor; reopened.Initialize();
        Assert.False(reopened.AutoStart); Assert.DoesNotContain(reopened.Configs(), config => config.Enabled);
        Assert.Equal(watch.Id, Assert.Single(reopened.TaskParticipation(), task => task.Checked).Id);
        Assert.Equal(new NotificationPreferences(false, false), reopened.NotificationSettings());
        Assert.Equal((5, 3), (reopened.FollowSettings().WindowMinutes, reopened.FollowSettings().CObservationMinutes));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SetTaskChecksAsync([watch.Id, "missing"], false));
        Assert.Equal(watch.Id, Assert.Single(reopened.TaskParticipation(), task => task.Checked).Id);
        await reopened.SetSingleTaskRunningAsync(watch.Id, true, false); Assert.True(reopened.AutoStart);
        await reopened.RemoveWatchAsync(watch.Id); Assert.False(reopened.AutoStart);
        Assert.Equal("second", Assert.Single(reopened.Configs()).Id); reopened.ValidateIntegrity();
    }

    private sealed record RecentLane(ObserverStore Store, AddressScope Scope, AddressWindow History, AddressWindow Recent, long Now);
    private static async Task<RecentLane> CreateRecentLaneAsync(MySqlFixture fixture)
    {
        var store = fixture.Monitor; store.Initialize(); var watch = Watch(tron: true); await store.AddAsync(watch);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var started = now - 86400000L;
        var scope = await store.EnsureAddressScopeAsync([watch], default);
        await store.InitializeAddressBoundaryAsync(scope.Id, new(100, "h100", "h99", started), new Dictionary<string, long> { [watch.Id] = started }, default);
        var config = watch with { Id = scope.DataId };
        var history = new AddressWindow(scope.Id, config, started, started + 60000, 1000, "h1000", null);
        await store.BeginAddressWindowAsync(history, default);
        await store.CommitAddressPageAsync(history, new([Event(config, "old-staged", 101, started + 1000)], "history-page-2", 1), default);
        var recent = new AddressWindow(scope.Id, config, now - 300000, now, 2000, "h2000", null,
            PolicyStamp: store.AddressQueryStamp(config), NewestFirst: true, Revision: store.CanonicalRevision());
        return new(store, store.AddressScope(scope.Id), history, recent, now);
    }

    private sealed record ObservationFixture(ObserverStore Store, MonitorConfig Watch, FollowWork B, FollowWork C, long Id, long Started, long Deadline, long Now);
    private static async Task<ObservationFixture> CreateObservationAsync(MySqlFixture fixture)
    {
        var store = fixture.Monitor; store.Initialize(); var watch = Watch(tron: true); await store.AddAsync(watch);
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 400000;
        await store.CommitAsync(watch, Block(100, start, Event(watch, "first", 100, start)), default);
        await store.DiscoverFollowLinksAsync(default, start); var b = Assert.Single(store.FollowWork(start));
        await PublishHistoryAsync(store, b, start + 2000, Event(b.Config, "second", 101, start + 1000, Tron(2), Tron(3)));
        await store.EvaluateCObservationsAsync(default, start + 1001);
        await store.EvaluateCObservationsAsync(default, start + 400000);
        var c = Assert.Single(store.AutomaticCWork(start + 400000));
        var id = Scalar(fixture, "SELECT Id FROM CObservations WHERE WatchId=@watch AND SecondHash='second'", ("@watch", watch.Id));
        return new(store, watch, b, c, id, start + 1000, start + 301000, start + 400000);
    }
    private static AddressWindow Proof(ObservationFixture fixture, FollowWork work) => new(work.ScopeId, work.Config, fixture.Started,
        fixture.Deadline, 400, "h400", null, PolicyStamp: fixture.Store.AddressQueryStamp(work.Config), NewestFirst: true, Revision: fixture.Store.CanonicalRevision());
    private static async Task PublishHistoryAsync(ObserverStore store, FollowWork work, long until, params Transfer[] events)
    {
        var scope = store.AddressScope(work.ScopeId);
        var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, until, 400, "h400", null);
        await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new(events, null, events.Length), default);
    }
    private static long Scalar(MySqlFixture fixture, string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = fixture.OpenNative(RelationalStoreRole.Monitor); using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
