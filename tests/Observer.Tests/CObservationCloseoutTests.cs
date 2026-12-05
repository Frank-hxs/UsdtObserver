using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed partial class CObservationCloseoutTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverCObservationCloseout", Guid.NewGuid().ToString("N"));
    private readonly long _base = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 400000;
    private string Database => Path.Combine(_root, "test.db");
    private static string Address(int value) => TronAddress.FromHex("41" + value.ToString("x40"));
    private MonitorConfig A => new("a", "自有A", Chain.Tron, "https://example.org", "contract", Address(1), 6, 100, 1);
    private long Started => _base + 1000;
    private long Deadline => Started + 300000;
    private long Now => _base + 400000;

    private async Task<(ObserverStore Store, FollowWork B, FollowWork C, long Id)> CreateAsync(bool alias = false, int minutes = 5, int secondTxIndex = 0)
    {
        var store = new ObserverStore(Database); store.Initialize(); await store.AddAsync(A);
        if (minutes != 5) await store.SaveFollowSettingsAsync(new(CObservationMinutes: minutes));
        if (alias) await store.AddAsync(A with { Id = "alias", Label = "同址任务" });
        Transfer first = new("a:first:0", A.Id, 100, "h100", "first", 0, A.Address, Address(2), "1000000", _base, 0);
        await store.CommitAsync(A, new(100, "h100", "h99", _base, [first]), default);
        await store.DiscoverFollowLinksAsync(default, _base); var b = Assert.Single(store.FollowWork(_base));
        var scope = store.AddressScope(b.ScopeId);
        var window = new AddressWindow(scope.Id, b.Config, scope.StartUtc, _base + 2000, 400, "h400", null);
        Transfer second = new($"{b.Config.Id}:second:0", b.Config.Id, 101, "h101", "second", 0, Address(2), Address(3), "1000000", Started, secondTxIndex);
        await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new([second], null, 1), default);
        await store.EvaluateCObservationsAsync(default, Started + 1);
        await store.EvaluateCObservationsAsync(default, Now);
        return (store, b, Assert.Single(store.AutomaticCWork(Now)), Scalar("SELECT Id FROM CObservations WHERE WatchId='a' AND SecondHash='second'"));
    }
    private AddressWindow Window(ObserverStore store, FollowWork work) => new(work.ScopeId, work.Config, Started, Deadline, 400, "h400", null,
        PolicyStamp: store.AddressQueryStamp(work.Config), NewestFirst: true, Revision: store.CanonicalRevision());
    private long Scalar(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Database}"); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = sql; return (long)cmd.ExecuteScalar()!;
    }
    private string State()
    {
        using var db = new SqliteConnection($"Data Source={Database}"); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT State FROM CObservations WHERE WatchId='a' AND SecondHash='second'"; return Assert.IsType<string>(cmd.ExecuteScalar());
    }
    private void AdvanceRevision()
    {
        using var db = new SqliteConnection($"Data Source={Database}"); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO Settings(Key,Value) VALUES('CanonicalRevision','1') ON CONFLICT(Key) DO UPDATE SET Value=CAST(Value AS INTEGER)+1";
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task CompleteFixedWindowProofsFinishTheObservationWithoutRewindingRecentOrHistoricalProgress()
    {
        var (store, b, c, id) = await CreateAsync();
        var bScope = store.AddressScope(b.ScopeId);
        var historical = new AddressWindow(b.ScopeId, b.Config, bScope.StartUtc, _base + 5000, 400, "h400", null);
        await store.BeginAddressWindowAsync(historical, default); await store.CommitAddressPageAsync(historical, new([], "old-page-2", 0), default);
        var oldJob = store.PendingAddressWindow(b.ScopeId, b.Config);
        foreach (var work in new[] { b, c })
        {
            var latest = Window(store, work) with { FromUtc = _base + 200000, ToUtc = Now - 1000 };
            await store.CommitRecentPageAsync(latest, new([], null, 0), default);
        }
        var bRecent = store.RecentAddress(b.ScopeId); var cRecent = store.RecentAddress(c.ScopeId);
        var bBefore = store.AddressScope(b.ScopeId); var cBefore = store.AddressScope(c.ScopeId);

        await store.CommitObservationPageAsync(id, Window(store, b), new([], null, 0), default);
        await store.EvaluateCObservationsAsync(default, Now); Assert.Equal("AwaitingCoverage", State());
        await store.CommitObservationPageAsync(id, Window(store, c), new([], null, 0), default);
        await store.EvaluateCObservationsAsync(default, Now + 1);

        Assert.Equal("Quiet", State()); Assert.Equal(2, Scalar("SELECT COUNT(*) FROM CObservationCoverage WHERE State='Complete'"));
        Assert.Equal(bRecent, store.RecentAddress(b.ScopeId)); Assert.Equal(cRecent, store.RecentAddress(c.ScopeId));
        Assert.Equal(bBefore.CoveredUtc, store.AddressScope(b.ScopeId).CoveredUtc); Assert.Equal(cBefore.CoveredUtc, store.AddressScope(c.ScopeId).CoveredUtc);
        Assert.Equal(oldJob, store.PendingAddressWindow(b.ScopeId, b.Config));
        Assert.Empty(await store.ObservationCloseoutWorkAsync(Now + 2));
        Assert.Contains(await store.TakePendingAlertsAsync(), a => a.Hash == "second" && a.IsPriorityObservation);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("stale")]
    public async Task PartialOrStaleProofCannotClaimAnExpiredObservationWasQuiet(string kind)
    {
        var (store, b, c, id) = await CreateAsync(); var window = Window(store, b);
        await store.CommitObservationPageAsync(id, window with { SourceFresh = kind != "stale" }, new([], kind == "partial" ? "more-pages" : null, kind == "partial" ? 1 : 0), default);
        await store.CommitObservationPageAsync(id, Window(store, c), new([], null, 0), default);

        await store.EvaluateCObservationsAsync(default, Now);

        Assert.Equal("AwaitingCoverage", State()); Assert.Equal(1, store.FollowSummary().CPending);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM CObservationCoverage WHERE State='Complete'"));
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation' AND EventKey LIKE '%:Quiet'"));
    }

    [Theory]
    [InlineData("policy")]
    [InlineData("revision")]
    public async Task ResultsFromAnOlderPolicyOrRevisionAreRejectedBeforeProofCommit(string change)
    {
        var (store, b, _, id) = await CreateAsync(); var old = Window(store, b);
        if (change == "revision") AdvanceRevision();
        else
        {
            var node = store.Connection(Chain.Tron)!;
            await store.SaveConnectionAsync(node with { IndexLagSeconds = node.IndexLagSeconds + 1 });
        }

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => store.CommitObservationPageAsync(id, old, new([], null, 0), default));

        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM CObservationCoverage WHERE State='Complete'"));
        await store.EvaluateCObservationsAsync(default, Now); Assert.Equal("AwaitingCoverage", State());
    }

    [Theory]
    [InlineData("policy")]
    [InlineData("revision")]
    public async Task PreviouslyCompleteProofsCannotRemainValidAcrossPolicyOrRevisionChanges(string change)
    {
        var (store, b, c, id) = await CreateAsync();
        await store.CommitObservationPageAsync(id, Window(store, b), new([], null, 0), default);
        await store.CommitObservationPageAsync(id, Window(store, c), new([], null, 0), default);
        if (change == "revision") AdvanceRevision();
        else
        {
            var node = store.Connection(Chain.Tron)!;
            await store.SaveConnectionAsync(node with { IndexLagSeconds = node.IndexLagSeconds + 1 });
        }

        await store.EvaluateCObservationsAsync(default, Now);

        Assert.Equal("AwaitingCoverage", State());
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM TransferAlerts WHERE Kind='CObservation' AND EventKey LIKE '%:Quiet' AND State='Active'"));
    }

    [Fact]
    public async Task PausingTheParentRejectsInflightFixedWindowProofs()
    {
        var (store, b, _, id) = await CreateAsync(); var window = Window(store, b);
        await store.SetSingleTaskRunningAsync(A.Id, false, false);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => store.CommitObservationPageAsync(id, window, new([], null, 0), default));

        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM CObservationCoverage WHERE State='Complete'"));
        Assert.Empty(await store.ObservationCloseoutWorkAsync(Now));
    }

    [Fact]
    public async Task OverdueCloseoutKeepsItsOriginalWindowAndCoalescesAliasesWithinTheRoundBudget()
    {
        var (store, _, _, _) = await CreateAsync(alias: true);
        await store.SaveFollowSettingsAsync(store.FollowSettings() with { TargetsPerRound = 2 });
        var clock = Deadline + 600000;

        var work = await store.ObservationCloseoutWorkAsync(clock);

        Assert.Equal(2, work.Count); Assert.Equal(2, work.Select(w => w.ScopeId).Distinct().Count());
        Assert.All(work, w => { Assert.Equal(Started, w.FromUtc); Assert.Equal(Deadline, w.UntilUtc); Assert.Equal(2, w.ObservationIds.Count); });
        Assert.Equal(2, store.Configs().Count); Assert.Equal(2, store.TaskParticipation().Count);
        await store.SaveFollowSettingsAsync(store.FollowSettings() with { TargetsPerRound = 1 });
        Assert.Single(await store.ObservationCloseoutWorkAsync(clock));
    }

    [Fact]
    public async Task OutgoingOnlyProofCanFinishTheObservationWithoutCertifyingFullRecentTraffic()
    {
        var (store, b, c, id) = await CreateAsync(); var beforeB = store.RecentAddress(b.ScopeId); var beforeC = store.RecentAddress(c.ScopeId);

        await store.CommitObservationPageAsync(id, Window(store, b) with { OutgoingOnly = true }, new([], null, 0), default);
        await store.CommitObservationPageAsync(id, Window(store, c) with { OutgoingOnly = true }, new([], null, 0), default);
        await store.EvaluateCObservationsAsync(default, Now);

        Assert.Equal("Quiet", State()); Assert.Equal(beforeB, store.RecentAddress(b.ScopeId)); Assert.Equal(beforeC, store.RecentAddress(c.ScopeId));
    }

    [Fact]
    public async Task OutgoingOnlyResponseCannotBeUsedAsFullRecentCoverage()
    {
        var (store, b, _, _) = await CreateAsync(); var recent = store.RecentAddress(b.ScopeId);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitRecentPageAsync(Window(store, b) with { OutgoingOnly = true }, new([], null, 0), default));

        Assert.Equal(recent, store.RecentAddress(b.ScopeId)); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM CObservationCoverage"));
    }

    [Fact]
    public async Task OutgoingOnlyProofRejectsIncomingEventsAndRollsBackTheBatch()
    {
        var (store, _, c, id) = await CreateAsync(); var before = Scalar("SELECT COUNT(*) FROM Events");
        Transfer incoming = new($"{c.Config.Id}:incoming:0", c.Config.Id, 150, "h150", "incoming", 0,
            Address(4), c.Config.Address, "1000000", Deadline - 1, 0);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.CommitObservationPageAsync(id, Window(store, c) with { OutgoingOnly = true }, new([incoming], null, 1), default));

        Assert.Equal(before, Scalar("SELECT COUNT(*) FROM Events")); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM CObservationCoverage"));
    }

    [Fact]
    public async Task AnActiveCaseCanRepairAnErroredHistoricalRangeThatAlreadyReachedItsDeadline()
    {
        var (store, b, c, id) = await CreateAsync();
        using (var db = new SqliteConnection($"Data Source={Database}"))
        {
            db.Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE AddressScopes SET CoveredUtc=$end,LastError='HTTP 429',ConnectionStamp='old-policy' WHERE Id IN($b,$c)";
            cmd.Parameters.AddWithValue("$end", Deadline); cmd.Parameters.AddWithValue("$b", b.ScopeId); cmd.Parameters.AddWithValue("$c", c.ScopeId); cmd.ExecuteNonQuery();
        }
        await store.EvaluateCObservationsAsync(default, Now); Assert.Equal("AwaitingCoverage", State());
        await store.CommitObservationPageAsync(id, Window(store, b) with { OutgoingOnly = true }, new([], null, 0), default);
        await store.CommitObservationPageAsync(id, Window(store, c) with { OutgoingOnly = true }, new([], null, 0), default);
        await store.EvaluateCObservationsAsync(default, Now);
        Assert.Equal("Quiet", State());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
