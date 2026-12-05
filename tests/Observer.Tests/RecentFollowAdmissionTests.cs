using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class RecentFollowAdmissionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverRecentAdmission", Guid.NewGuid().ToString("N"));
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private string Database => Path.Combine(_root, "test.db");
    private long OldTime => _now - 7200000;
    private static string Address(int value) => TronAddress.FromHex("41" + value.ToString("x40"));
    private MonitorConfig Watch => new("root", "近期准入验证", Chain.Tron, "https://example.org", "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", Address(1), 6, 100, 1);
    private static Transfer Event(string data, string hash, string from, string to, long height, long time) =>
        new($"{data}:{hash}:0", data, height, $"h{height}", hash, 0, from, to, "1000000", time, 0);

    private async Task<ObserverStore> CreateFullHistoricalQueue()
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(Watch);
        await store.SaveFollowSettingsAsync(new(MaxPending: 10));
        var seeds = Enumerable.Range(0, 10).Select(i => Event(Watch.Id, "old-" + i, Watch.Address, Address(10 + i), 100, OldTime)).ToArray();
        await store.CommitAsync(Watch, new(100, "h100", "h99", OldTime, seeds), default);
        await store.DiscoverFollowLinksAsync(default, _now);
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Valid' AND Priority=0"));
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM Events"));
        return store;
    }
    private long Scalar(string sql)
    {
        using var c = new SqliteConnection($"Data Source={Database}"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }
    private void Execute(string sql)
    {
        using var c = new SqliteConnection($"Data Source={Database}"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }
    private async Task<Transfer> PublishRecentRoot(ObserverStore store)
    {
        var scope = await store.EnsureAddressScopeAsync([Watch], default);
        await store.InitializeAddressBoundaryAsync(scope.Id, new(100, "h100", "h99", OldTime), new Dictionary<string, long> { [Watch.Id] = OldTime }, default);
        var config = Watch with { Id = scope.DataId };
        var window = new AddressWindow(scope.Id, config, _now - 300000, _now + 1000, 2000, "h2000", null,
            PolicyStamp: store.AddressQueryStamp(config), NewestFirst: true, Revision: store.CanonicalRevision());
        var e = Event(scope.DataId, "realtime", Watch.Address, Address(50), 1900, _now + 500);
        await store.CommitRecentPageAsync(window, new([e], null, 1), default);
        return e;
    }
    private async Task PublishActiveCObservation(ObserverStore store, int historicalIndex)
    {
        var target = store.FollowTargets().Single(t => t.FirstHash == "old-" + historicalIndex);
        var dataId = store.DataId(Watch.Id);
        var work = store.FollowWork(_now).FirstOrDefault(w => w.Config.Address == target.B);
        // All links already have scopes; lookup its scope independently of each round's scheduling limit.
        string scopeId;
        using (var c = new SqliteConnection($"Data Source={Database}"))
        {
            c.Open(); using var q = c.CreateCommand(); q.CommandText = "SELECT ScopeId FROM FollowLinks WHERE FirstHash=$hash";
            q.Parameters.AddWithValue("$hash", "old-" + historicalIndex); scopeId = (string)q.ExecuteScalar()!;
        }
        var scope = store.AddressScope(scopeId);
        var config = (work?.Config ?? Watch with { Id = dataId }) with { Address = target.B, StartBlock = scope.StartBlock };
        var window = new AddressWindow(scope.Id, config, _now - 300000, _now, 2000, "h2000", null,
            PolicyStamp: store.AddressQueryStamp(config), NewestFirst: true, Revision: store.CanonicalRevision());
        var e = Event(dataId, "c-window-" + historicalIndex, target.B, Address(80), 1900, _now - 500);
        await store.CommitRecentPageAsync(window, new([e], null, 1), default);
    }

    [Fact]
    public async Task RecentSeedDisplacesOneHistoricalLinkAndRepeatedAdmissionIsIdempotent()
    {
        var store = await CreateFullHistoricalQueue(); var e = await PublishRecentRoot(store);
        await store.DiscoverRecentFollowLinksAsync(e.MonitorId, [e], default);

        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE FirstHash='realtime' AND State='Valid' AND Priority=2"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Deferred' AND Priority=0"));
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Valid'"));
        Assert.Equal(11, Scalar("SELECT COUNT(*) FROM FollowLinks")); Assert.Equal(11, Scalar("SELECT COUNT(*) FROM Events"));
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM Events WHERE TxHash LIKE 'old-%'"));
        Assert.Contains(store.FollowTargets(), r => r.State.Contains("已让位近期任务"));
        await store.DiscoverRecentFollowLinksAsync(e.MonitorId, [e], default);
        await store.DiscoverRecentFollowLinksAsync(e.MonitorId, [e], default);
        Assert.Equal(11, Scalar("SELECT COUNT(*) FROM FollowLinks")); Assert.Equal(1, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Deferred'"));
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Valid'")); Assert.Single(store.Alerts(), a => a.Hash == e.TxHash);
        store.ValidateIntegrity();
    }

    [Fact]
    public async Task ManualPriorityAndActiveCObservationAreProtectedWhileStaleAutomaticPriorityYields()
    {
        var store = await CreateFullHistoricalQueue();
        await store.EnsureFollowForTransferAsync(Watch.Id, "old-0", default);
        Execute("UPDATE FollowLinks SET Priority=2 WHERE FirstHash='old-1';");
        await PublishActiveCObservation(store, 2); await store.EvaluateCObservationsAsync(default, _now);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM CObservations WHERE State='Pending'"));
        var e = await PublishRecentRoot(store); await store.DiscoverRecentFollowLinksAsync(e.MonitorId, [e], default);
        Assert.Equal(2, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE FirstHash IN('old-0','old-2') AND State='Valid'"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE FirstHash='old-1' AND State='Deferred'"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE FirstHash='realtime' AND Priority=2 AND State='Valid'"));
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Valid'")); store.ValidateIntegrity();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task FullProtectedPriorityQueueKeepsTransferNoticeWithoutExceedingCapacity(int priority)
    {
        var store = await CreateFullHistoricalQueue();
        if (priority == 1)
            for (var i = 0; i < 10; i++) await store.EnsureFollowForTransferAsync(Watch.Id, "old-" + i, default);
        else Execute("UPDATE FollowLinks SET Priority=3;");
        var e = await PublishRecentRoot(store); await store.DiscoverRecentFollowLinksAsync(e.MonitorId, [e], default);
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Valid'")); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Deferred'"));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE FirstHash='realtime'")); Assert.Equal(11, Scalar("SELECT COUNT(*) FROM Events"));
        Assert.Contains(store.Alerts(), a => a.Hash == e.TxHash); store.ValidateIntegrity();
    }

    [Fact]
    public async Task QueueWhoseHistoricalLinksAllHaveActiveCWindowsDoesNotEvictThoseWindows()
    {
        var store = await CreateFullHistoricalQueue();
        for (var i = 0; i < 10; i++) await PublishActiveCObservation(store, i);
        await store.EvaluateCObservationsAsync(default, _now);
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM CObservations WHERE State='Pending'"));
        var e = await PublishRecentRoot(store); await store.DiscoverRecentFollowLinksAsync(e.MonitorId, [e], default);
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Valid'")); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Deferred'"));
        Assert.Equal(10, Scalar("SELECT COUNT(*) FROM CObservations WHERE State='Pending'"));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE FirstHash='realtime'")); Assert.Contains(store.Alerts(), a => a.Hash == e.TxHash);
        store.ValidateIntegrity();
    }

    [Fact]
    public async Task StaleAutomaticRecentQueueYieldsButManualPinsSurviveRepeatedRecentReads()
    {
        var store = await CreateFullHistoricalQueue(); Execute("UPDATE FollowLinks SET Priority=2;");
        await store.EnsureFollowForTransferAsync(Watch.Id, "old-0", default);
        Assert.Equal(3, Scalar("SELECT Priority FROM FollowLinks WHERE FirstHash='old-0'"));
        var e = await PublishRecentRoot(store); await store.DiscoverRecentFollowLinksAsync(e.MonitorId, [e], default);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE FirstHash='realtime' AND State='Valid'"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE FirstHash='old-0' AND State='Valid' AND Priority=3"));
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Deferred'"));
    }
    [Fact]
    public async Task AdmissionRejectsStalePageEvidenceChangedAfterCanonicalCommit()
    {
        var store = await CreateFullHistoricalQueue(); var e = await PublishRecentRoot(store);
        Execute("UPDATE Events SET BlockHash='changed-branch' WHERE TxHash='realtime';");
        await store.DiscoverRecentFollowLinksAsync(e.MonitorId, [e], default);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE FirstHash='realtime'"));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM FollowLinks WHERE State='Deferred'"));
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
