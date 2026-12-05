using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class CObservationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverCObservation", Guid.NewGuid().ToString("N"));
    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private readonly MonitorConfig _a = new("a", "自有A", Chain.Tron, "https://example.org", "contract", "AAAA", 6, 100, 1);
    private MonitorConfig C => _a with { Id = "c", Label = "自有C", Address = "CCCC" };
    private long Deadline => _now + 301000;
    private static Transfer Event(string data, string tx, string from, string to, long height, long time, int index = 0, string amount = "1000000") => new($"{data}:{tx}:0", data, height, $"h{height}", tx, 0, from, to, amount, time, index);
    private async Task<(ObserverStore Store, FollowWork B, AddressScope? CScope)> Create(bool ownC = true, long secondOffset = 1000, int windowHours = 24)
    {
        var store = new ObserverStore(Path.Combine(_root, "test.db")); store.Initialize(); await store.AddAsync(_a);
        await store.SaveFollowSettingsAsync(new(WindowMinutes: windowHours * 60));
        await store.CommitAsync(_a, new(100, "h100", "h99", _now, [Event("a", "first", "AAAA", "BBBB", 100, _now)]), default);
        await store.DiscoverFollowLinksAsync(default, _now); var b = Assert.Single(store.FollowWork(_now));
        await Complete(store, b.ScopeId, b.Config, _now + secondOffset + 1000, Event(b.Config.Id, "second", "BBBB", "CCCC", 101, _now + secondOffset));
        AddressScope? cs = null;
        if (ownC)
        {
            await store.AddAsync(C); cs = await store.EnsureAddressScopeAsync([C], default);
            await store.InitializeAddressBoundaryAsync(cs.Id, new(100, "h100", "h99", _now), new Dictionary<string, long> { [C.Id] = _now }, default);
        }
        await store.EvaluateCObservationsAsync(default, _now + secondOffset + 1001);
        return (store, b, cs);
    }
    private static async Task Complete(ObserverStore store, string scopeId, MonitorConfig config, long to, params Transfer[] events)
    {
        var scope = store.AddressScope(scopeId); var window = new AddressWindow(scopeId, config, scope.StartUtc, to, 400, "h400", null);
        await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new(events, null, events.Length), default);
    }
    private static FollowPathRow Row(ObserverStore store) => Assert.Single(store.FollowPaths(Assert.Single(store.FollowTargets()).Id), r => r.C == "CCCC" && r.SecondHash == "second");
    private static TransferAlert[] Notices(ObserverStore store) => store.Alerts().Where(a => a.Kind == "CObservation").ToArray();
    [Fact]
    public async Task QuietRequiresBothScopesToCoverWholeWindowAndClockToReachDeadline()
    {
        var (store, b, cs) = await Create(); await store.EvaluateCObservationsAsync(default, Deadline + 1);
        Assert.Contains("已到期", Row(store).Observation); Assert.Empty(Notices(store));
        await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, Deadline);
        await store.EvaluateCObservationsAsync(default, Deadline + 1); Assert.Empty(Notices(store));
        await Complete(store, b.ScopeId, b.Config, Deadline);
        await store.EvaluateCObservationsAsync(default, Deadline - 1); Assert.Empty(Notices(store));
        await store.EvaluateCObservationsAsync(default, Deadline + 1);
        Assert.Contains("5分钟未见C转出", Row(store).Observation); Assert.Equal("重点观察 · 已完成 · 5分钟未见C转出", Assert.Single(Notices(store)).Direction);
        Assert.True((await store.TakePendingAlertsAsync())[0].IsPriorityObservation);
        await store.EvaluateCObservationsAsync(default, Deadline + 2); Assert.Single(Notices(store)); store.ValidateIntegrity();
    }
    [Fact]
    public async Task OtherBRecipientAbandonsObservationAndKeepsEvidenceAcrossRestartAndCPause()
    {
        var (store, b, _) = await Create();
        await Complete(store, b.ScopeId, b.Config, Deadline, Event(b.Config.Id, "diverted", "BBBB", "DDDD", 150, _now + 100000));
        await store.EvaluateCObservationsAsync(default, Deadline + 1); var row = Row(store);
        Assert.Contains("已放弃", row.Observation); Assert.Equal("diverted", row.ReasonHash); Assert.Equal("DDDD", row.ReasonAddress);
        await store.SetTaskChecksAsync([C.Id], false);
        var reopened = new ObserverStore(Path.Combine(_root, "test.db")); reopened.Initialize(); await reopened.EvaluateCObservationsAsync(default, Deadline + 2);
        Assert.Contains("已放弃", Row(reopened).Observation); Assert.DoesNotContain(Notices(reopened), a => a.Direction.Contains("未见"));
    }
    [Fact]
    public async Task CPositiveOutflowEndsQuietObservation()
    {
        var (store, b, cs) = await Create();
        await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, Deadline, Event(b.Config.Id, "spent", "CCCC", "DDDD", 150, _now + 100000));
        await store.EvaluateCObservationsAsync(default, Deadline + 1);
        Assert.Contains("C发生转出", Row(store).Observation); Assert.Equal("spent", Row(store).ReasonHash);
        Assert.DoesNotContain(Notices(store), a => a.Direction.Contains("未见"));
    }
    [Fact]
    public async Task ZeroSelfTransfersAndBRepeatingSameRecipientDoNotDisqualify()
    {
        var (store, b, cs) = await Create();
        await Complete(store, b.ScopeId, b.Config, Deadline,
            Event(b.Config.Id, "zero", "BBBB", "DDDD", 150, _now + 100000, amount: "0"), Event(b.Config.Id, "self", "BBBB", "BBBB", 150, _now + 100000));
        await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, Deadline,
            Event(b.Config.Id, "zero-c", "CCCC", "DDDD", 150, _now + 100000, amount: "0"), Event(b.Config.Id, "self-c", "CCCC", "CCCC", 150, _now + 100000));
        await store.EvaluateCObservationsAsync(default, Deadline + 1); Assert.Contains("5分钟未见", Row(store).Observation);
    }
    [Fact]
    public async Task LateIndexedDiversionWithdrawsQuietAlertAndCreatesAuditableCorrection()
    {
        var (store, b, cs) = await Create(); await Complete(store, b.ScopeId, b.Config, Deadline); await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, Deadline);
        await store.EvaluateCObservationsAsync(default, Deadline + 1);
        await Complete(store, b.ScopeId, b.Config, Deadline, Event(b.Config.Id, "late", "BBBB", "DDDD", 150, _now + 100000));
        await store.EvaluateCObservationsAsync(default, Deadline + 2);
        Assert.Contains("已放弃", Row(store).Observation);
        Assert.Contains(Notices(store), a => a.Direction.Contains("未见") && a.State.Contains("失效"));
        Assert.DoesNotContain(await store.TakePendingAlertsAsync(), a => a.Kind == "CObservation" && a.Direction.Contains("未见"));
    }
    [Fact]
    public async Task UnregisteredCIsAutomaticallyObservedWithoutBecomingAWorkbenchTask()
    {
        var (store, _, _) = await Create(false); await store.EvaluateCObservationsAsync(default, Deadline + 1);
        Assert.Contains("已到期", Row(store).Observation); Assert.Empty(Notices(store)); Assert.Single(store.Configs());
        Assert.Equal("CCCC", Assert.Single(store.AutomaticCWork(Deadline + 1)).Config.Address);
        Assert.Single(store.TaskParticipation());
    }
    [Fact]
    public async Task UnknownSameBlockOrderBlocksQuietResult()
    {
        var (store, b, cs) = await Create(); await Complete(store, b.ScopeId, b.Config, Deadline);
        await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, Deadline, Event(b.Config.Id, "unknown", "CCCC", "DDDD", 101, _now + 1000, index: -1));
        await store.EvaluateCObservationsAsync(default, Deadline + 1); Assert.Contains("顺序不明", Row(store).Observation);
    }
    [Fact]
    public async Task PendingPageCannotBeUsedAsEvidenceOrQuietCoverage()
    {
        var (store, b, cs) = await Create(); await Complete(store, b.ScopeId, b.Config, Deadline);
        var scope = store.AddressScope(cs!.Id); var config = b.Config with { Address = "CCCC" };
        var w = new AddressWindow(scope.Id, config, scope.StartUtc, Deadline, 400, "h400", null); await store.BeginAddressWindowAsync(w, default);
        await store.CommitAddressPageAsync(w, new([Event(b.Config.Id, "pending", "CCCC", "DDDD", 150, _now + 100000)], "p2", 1), default);
        await store.EvaluateCObservationsAsync(default, Deadline + 1); Assert.Empty(Notices(store)); Assert.Contains("已到期", Row(store).Observation);
    }
    [Fact]
    public async Task PausedExplicitCUsesAutomaticTrackingButStartingTooLateStillBlocksQuiet()
    {
        var (store, b, cs) = await Create(); await store.SetTaskChecksAsync([C.Id], false);
        await store.EvaluateCObservationsAsync(default, Deadline + 1); Assert.Contains("已到期", Row(store).Observation);
        Assert.Equal("CCCC", Assert.Single(store.AutomaticCWork(Deadline + 1)).Config.Address);
        await store.SetTaskChecksAsync([C.Id], true); await store.StartCheckedTasksAsync();
        using (var db = new SqliteConnection($"Data Source={Path.Combine(_root, "test.db")}"))
        {
            db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "UPDATE AddressScopes SET StartUtc=$start WHERE Id=$id"; cmd.Parameters.AddWithValue("$start", _now + 2000); cmd.Parameters.AddWithValue("$id", cs!.Id); cmd.ExecuteNonQuery();
        }
        await store.EvaluateCObservationsAsync(default, Deadline + 2); Assert.Contains("起点过晚", Row(store).Observation); Assert.Empty(Notices(store));
    }
    [Fact]
    public async Task ReorgInvalidatesObservationAndCancellationWritesNothing()
    {
        var (store, b, cs) = await Create(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.EvaluateCObservationsAsync(new(true), Deadline));
        Assert.Empty(Notices(store)); await Complete(store, b.ScopeId, b.Config, Deadline); await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, Deadline);
        await store.EvaluateCObservationsAsync(default, Deadline + 1); await store.InvalidateAddressCaptureAsync(b.Config.Id, default);
        Assert.All(Notices(store), a => Assert.Contains("失效", a.State)); Assert.Empty(store.FollowPaths(Assert.Single(store.FollowTargets()).Id)); store.ValidateIntegrity();
    }
    [Fact]
    public async Task TransfersAfterWindowDoNotChangeTheEarlierFiveMinuteResult()
    {
        var (store, b, cs) = await Create();
        await Complete(store, b.ScopeId, b.Config, Deadline + 1000, Event(b.Config.Id, "after-b", "BBBB", "DDDD", 350, Deadline + 1));
        await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, Deadline + 1000, Event(b.Config.Id, "after-c", "CCCC", "DDDD", 350, Deadline + 1));
        await store.EvaluateCObservationsAsync(default, Deadline + 1001); Assert.Contains("5分钟未见", Row(store).Observation);
    }
    [Fact]
    public async Task RepeatedBPaymentsToSameCDoNotCountAsDiversionAndHaveSeparateWindows()
    {
        var (store, b, cs) = await Create();
        await Complete(store, b.ScopeId, b.Config, Deadline, Event(b.Config.Id, "repeat-c", "BBBB", "CCCC", 150, _now + 100000));
        await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, Deadline);
        await store.EvaluateCObservationsAsync(default, Deadline + 1);
        Assert.Contains("5分钟未见", Row(store).Observation);
        Assert.Contains(store.FollowPaths(Assert.Single(store.FollowTargets()).Id), r => r.SecondHash == "repeat-c" && r.Observation.Contains("观察中"));
        Assert.DoesNotContain(Notices(store), r => r.Direction.Contains("已放弃"));
    }
    [Fact]
    public async Task SameTransactionLaterLogCanProveCOutflowEvenWithoutTransactionIndex()
    {
        var (store, b, cs) = await Create();
        Transfer laterLog = new($"{b.Config.Id}:second:1", b.Config.Id, 101, "h101", "second", 1, "CCCC", "DDDD", "1", _now + 1000, -1);
        await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, Deadline, laterLog);
        await store.EvaluateCObservationsAsync(default, Deadline + 1); Assert.Contains("C发生转出", Row(store).Observation);
    }
    [Fact]
    public async Task UnrelatedFuturePagingDoesNotBlockAnAlreadyCoveredObservationWindow()
    {
        var (store, b, cs) = await Create(); await Complete(store, b.ScopeId, b.Config, Deadline);
        await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, Deadline);
        var future = new AddressWindow(b.ScopeId, b.Config, Deadline + 1, Deadline + 1000, 400, "h400", null);
        await store.BeginAddressWindowAsync(future, default); await store.CommitAddressPageAsync(future, new([], "p2", 0), default);
        await store.EvaluateCObservationsAsync(default, Deadline + 1001); Assert.Contains("5分钟未见", Row(store).Observation);
    }
    [Fact]
    public async Task FiveMinuteObservationExtendsBCoveragePastOriginalFollowWindowWhenNecessary()
    {
        var (store, b, cs) = await Create(secondOffset: 3599000, windowHours: 1);
        var end = _now + 3599000 + 300000;
        await store.EvaluateCObservationsAsync(default, end);
        Assert.Equal(end, Assert.Single(store.FollowWork(end)).UntilUtc);
        await Complete(store, b.ScopeId, b.Config, end);
        await Complete(store, cs!.Id, b.Config with { Address = "CCCC" }, end);
        await store.EvaluateCObservationsAsync(default, end); Assert.Contains("5分钟未见", Row(store).Observation);
    }
    [Fact]
    public async Task RecentBWorkRetainsAnUnfinishedCObservationPastAShortFirstHopWindow()
    {
        var store = new ObserverStore(Path.Combine(_root, "test.db")); store.Initialize(); await store.AddAsync(_a);
        await store.SaveFollowSettingsAsync(new(WindowMinutes: 1));
        await store.CommitAsync(_a, new(100, "h100", "h99", _now, [Event("a", "first", "AAAA", "BBBB", 100, _now)]), default);
        await store.DiscoverFollowLinksAsync(default, _now); var b = Assert.Single(store.FollowWork(_now));
        Assert.Equal(_now + 60000, b.UntilUtc);
        await Complete(store, b.ScopeId, b.Config, _now + 60000, Event(b.Config.Id, "second", "BBBB", "CCCC", 101, _now + 59000));
        await store.EvaluateCObservationsAsync(default, _now + 60001);

        // The one-minute first-hop window has aged out of the recent five-minute retention,
        // but B still needs coverage for the independently retained C observation.
        await store.EvaluateCObservationsAsync(default, _now + 390000);
        var recentB = Assert.Single(store.FollowWork(_now + 390000, recent: true));

        Assert.Equal(b.ScopeId, recentB.ScopeId); Assert.Equal(_now + 359000, recentB.UntilUtc);
        Assert.Equal("CCCC", Assert.Single(store.AutomaticCWork(_now + 390000, recent: true)).Config.Address);
        Assert.Empty(Notices(store)); Assert.Contains("已到期", Row(store).Observation);
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
