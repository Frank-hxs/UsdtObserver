using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed partial class CObservationCloseoutTests
{
    private async Task ConfirmBothScopesAsync(ObserverStore store, FollowWork b, FollowWork c, long id, int minutes = 5)
    {
        foreach (var work in new[] { b, c })
        {
            var probe = Window(store, work) with { ToUtc = Started + minutes * 60000L, OutgoingOnly = true };
            await store.CommitObservationPageAsync(id, probe, new([], null, 0), default);
        }
        await store.EvaluateCObservationsAsync(default, Now);
    }

    private async Task PublishHistoryAsync(ObserverStore store, FollowWork work, long to, params Transfer[] events)
    {
        var scope = store.AddressScope(work.ScopeId);
        var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, to, 400, "h400", null);
        await store.BeginAddressWindowAsync(window, default);
        await store.CommitAddressPageAsync(window, new(events, null, events.Length), default);
    }

    [Fact]
    public async Task StrictQuietRequiresBothWindowProofsAndSurvivesClearingNotificationsAndRestart()
    {
        var (store, b, c, id) = await CreateAsync();
        Assert.Empty(store.StrictQuietObservations());
        await store.CommitObservationPageAsync(id, Window(store, b), new([], null, 0), default);
        await store.EvaluateCObservationsAsync(default, Now);
        Assert.Empty(store.StrictQuietObservations());
        await store.CommitObservationPageAsync(id, Window(store, c), new([], null, 0), default);
        await store.EvaluateCObservationsAsync(default, Now);

        var row = Assert.Single(store.StrictQuietObservations());
        Assert.Equal(id, row.ObservationId);
        Assert.Equal(Started, row.StartedUtc);
        Assert.Equal(Deadline, row.DeadlineUtc);
        Assert.Equal(("first", "second", Address(2), Address(3), 5), (row.FirstHash, row.SecondHash, row.B, row.C, row.WindowMinutes));
        await store.ClearResultsAsync(DataClearScope.Notifications);
        var reopened = new ObserverStore(Database);
        reopened.Initialize();
        Assert.Equal(row, Assert.Single(reopened.StrictQuietObservations()));

        AdvanceRevision();
        Assert.Equal("Quiet", State());
        Assert.Empty(reopened.StrictQuietObservations());
    }

    [Theory]
    [InlineData(2, 3, "Quiet")]
    [InlineData(2, 4, "Abandoned")]
    [InlineData(3, 2, "CSpent")]
    public async Task StrictQuietWithdrawsLateOutflowsEvenAtTheInclusiveDeadline(int from, int to, string expectedState)
    {
        var (store, b, c, id) = await CreateAsync();
        await ConfirmBothScopesAsync(store, b, c, id);
        Assert.Single(store.StrictQuietObservations());

        var eventKey = $"{b.Config.Id}:late:0";
        var late = new Transfer(eventKey, b.Config.Id, 150, "h150", "late", 0, Address(from), Address(to), "1", Deadline, 0);
        await PublishHistoryAsync(store, b, Deadline, late);

        Assert.Equal(expectedState, State());
        Assert.Empty(store.StrictQuietObservations());
    }

    [Theory]
    [InlineData("earlier", 0, 0, true)]
    [InlineData("later", 2, 0, false)]
    [InlineData("unordered", -1, 0, false)]
    [InlineData("second", -1, 1, false)]
    public async Task StrictQuietUsesChainOrderForBPayingSameCInTheReceiptBlock(string hash, int index, int ordinal, bool eligible)
    {
        var (store, b, c, id) = await CreateAsync(secondTxIndex: 1);
        await ConfirmBothScopesAsync(store, b, c, id);
        var transfer = new Transfer($"{b.Config.Id}:{hash}:{ordinal}", b.Config.Id, 101, "h101", hash, ordinal,
            Address(2), Address(3), "1", Started, index);
        await PublishHistoryAsync(store, b, Deadline, transfer);

        Assert.Equal("Quiet", State());
        Assert.Equal(eligible, store.StrictQuietObservations().Any(row => row.ObservationId == id));
    }

    [Fact]
    public async Task StrictQuietOpensTheMatchingLogEvenBeyondTheFirstHundredPathsInOneTransaction()
    {
        var (store, b, c, originalId) = await CreateAsync();
        // A single smart-contract transaction pays C repeatedly. All logs share the same hash and block time.
        Transfer Payment(int ordinal) => new($"{b.Config.Id}:second:{ordinal}", b.Config.Id, 101, "h101", "second",
            ordinal, Address(2), Address(3), ordinal == 100 ? "2000000" : "1000000", Started, 0);
        await PublishHistoryAsync(store, b, Started + 20, Enumerable.Range(1, 49).Select(Payment).ToArray());
        await PublishHistoryAsync(store, b, Started + 20, Enumerable.Range(50, 50).Select(Payment).ToArray());
        await PublishHistoryAsync(store, b, Started + 20, Payment(100));
        for (var round = 0; round < 3; round++)
            await store.EvaluateCObservationsAsync(default, Started + 21);
        Assert.Equal(101, Scalar("SELECT COUNT(*) FROM CObservations"));
        await PublishHistoryAsync(store, b, Deadline);
        await PublishHistoryAsync(store, c, Deadline);
        await store.EvaluateCObservationsAsync(default, Now);

        var row = Assert.Single(store.StrictQuietObservations());
        Assert.NotEqual(originalId, row.ObservationId);
        Assert.Equal(("second", Address(3), "2"), (row.SecondHash, row.C, row.Amount));
        Assert.Equal(row.LinkId, Assert.Single(store.FollowTargets(linkId: row.LinkId)).Id);
        var preview = store.FollowPaths(row.LinkId);
        Assert.Equal(100, preview.Count);
        Assert.DoesNotContain(preview, path => path.SecondAmount == row.Amount);
        var exact = Assert.Single(store.FollowPaths(row.LinkId, observationId: row.ObservationId));
        Assert.Equal((row.FirstHash, row.SecondHash, row.C, row.Amount), (exact.FirstHash, exact.SecondHash, exact.C, exact.SecondAmount));
    }

    [Fact]
    public async Task StrictQuietIgnoresZeroSelfAndPostWindowEntriesAndUsesTheFrozenDuration()
    {
        var (store, b, c, id) = await CreateAsync(minutes: 3);
        var end = Started + 180000;
        await ConfirmBothScopesAsync(store, b, c, id, minutes: 3);
        await store.SaveFollowSettingsAsync(store.FollowSettings() with { CObservationMinutes = 10 });
        Transfer Make(string hash, string recipient, long time, string amount) => new($"{b.Config.Id}:{hash}:0", b.Config.Id,
            150, "h150", hash, 0, Address(2), recipient, amount, time, 0);
        await PublishHistoryAsync(store, b, end + 1, Make("zero", Address(3), end, "0"), Make("self", Address(2), end, "1"),
            Make("after", Address(3), end + 1, "1"));

        Assert.Empty(store.StrictQuietObservations());
        var row = Assert.Single(store.StrictQuietObservations(windowMinutes: 3));
        Assert.Equal((end, 3), (row.DeadlineUtc, row.WindowMinutes));
        Assert.Equal(row, Assert.Single(store.StrictQuietObservations(windowMinutes: null)));
    }

    [Fact]
    public async Task StrictQuietPaginatesEqualDeadlinesWithoutRepeatingAnObservationAndFiltersByWatch()
    {
        var (store, b, c, _) = await CreateAsync(alias: true);
        for (var index = 0; index < 100; index++)
            await store.AddAsync(A with { Id = $"alias-{index}" });
        await store.DiscoverFollowLinksAsync(default, _base);
        // Discovery admits 50 new cases per call. All watches refer to the same two address scopes.
        for (var round = 0; round < 3; round++)
            await store.EvaluateCObservationsAsync(default, Started + 1);
        Assert.Equal(102, Scalar("SELECT COUNT(*) FROM CObservations"));
        await PublishHistoryAsync(store, b, Deadline);
        await PublishHistoryAsync(store, c, Deadline);
        await store.EvaluateCObservationsAsync(default, Now);
        await store.EvaluateCObservationsAsync(default, Now + 1);

        var first = store.StrictQuietPage();
        Assert.Equal(100, first.Rows.Count);
        Assert.True(first.HasNext);
        Assert.NotNull(first.NextCursor);
        var second = store.StrictQuietPage(before: first.NextCursor);
        Assert.Equal(2, second.Rows.Count);
        Assert.False(second.HasNext);
        Assert.Null(second.NextCursor);
        var ids = first.Rows.Concat(second.Rows).Select(row => row.ObservationId).ToArray();
        Assert.Equal(ids.OrderDescending().Distinct(), ids);
        Assert.Equal("alias-42", Assert.Single(store.StrictQuietPage(watchId: "alias-42").Rows).WatchId);
        Assert.Empty(store.StrictQuietPage(watchId: "unknown").Rows);
    }
}
