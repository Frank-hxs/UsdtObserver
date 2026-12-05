using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class TransactionSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverTransactionSearch", Guid.NewGuid().ToString("N"));
    private readonly MonitorConfig _watch = new("watch", "我的钱包", Chain.Tron, "https://example.org", "contract", "watch-address", 6, 100);
    private async Task<ObserverStore> Create(int count = 130)
    {
        var store = new ObserverStore(Path.Combine(_root, "test.db")); store.Initialize(); await store.AddAsync(_watch);
        var events = Enumerable.Range(0, count).Select(i => new Transfer($"e{i}", _watch.Id, 100, "h100", i.ToString("x64"), i,
            i % 2 == 0 ? _watch.Address : "other-address", i % 2 == 0 ? "recipient" : _watch.Address, (i + 1).ToString(), 1000)).ToArray();
        await store.CommitAsync(_watch, new(100, "h100", "h99", 1000, events), default); return store;
    }
    [Fact]
    public async Task SearchUsesDatabaseAndFrozenKeysetPagesWithoutDuplicatesOrLateInsertions()
    {
        var store = await Create(); var search = new TransactionSearch(); var first = store.SearchTransactions(search);
        Assert.Equal(100, first.Rows.Count); Assert.True(first.HasMore); var tail = first.Rows[^1];
        await store.CommitAsync(_watch, new(101, "h101", "h100", 2000, [new("late", _watch.Id, 101, "h101", new string('f', 64), 0, _watch.Address, "recipient", "1", 2000)]), default);
        var second = store.SearchTransactions(search, new(tail.TimeUtc, tail.Id), first.SnapshotId, first.Revision);
        Assert.Equal(30, second.Rows.Count); Assert.False(second.HasMore); Assert.Empty(first.Rows.Select(r => r.Id).Intersect(second.Rows.Select(r => r.Id)));
        Assert.DoesNotContain(second.Rows, r => r.Hash == new string('f', 64)); Assert.Equal(new string('f', 64), store.SearchTransactions(search).Rows[0].Hash);
    }
    [Fact]
    public async Task HashPrefixAndExactSearchFindRowsOutsideVisiblePage()
    {
        var store = await Create(); var hash = 1.ToString("x64");
        var exact = store.SearchTransactions(new(hash.ToUpperInvariant(), TransactionField.Hash, TextMatch.Exact));
        Assert.Equal(hash, Assert.Single(exact.Rows).Hash);
        var prefix = store.SearchTransactions(new("watc", TransactionField.Sender)); Assert.All(prefix.Rows, r => Assert.Equal(_watch.Address, r.From));
    }
    [Fact]
    public async Task AmountDateDirectionNetworkAndTaskFiltersCombineWithExactSmallAmounts()
    {
        var store = await Create();
        var result = store.SearchTransactions(new(Network: Chain.Tron, WatchId: _watch.Id, Direction: TransferDirection.Outgoing,
            FromUtc: 1000, ToUtcExclusive: 1001, Minimum: "0.0000021", Maximum: "0.000005"));
        Assert.Equal(new[] { "0.000005", "0.000003" }, result.Rows.Select(r => r.Amount));
        Assert.Empty(store.SearchTransactions(new(Network: Chain.Ethereum)).Rows);
        Assert.Empty(store.SearchTransactions(new(ToUtcExclusive: 1000)).Rows);
        Assert.Empty(store.SearchTransactions(new(Minimum: "999999999999999999999999999999.123456789")).Rows);
    }
    [Fact]
    public async Task ActiveScopeExcludesRemovedTaskWhileAllHistoryRetainsEvidence()
    {
        var store = await Create(2); await store.RemoveWatchAsync(_watch.Id);
        Assert.Empty(store.SearchTransactions(new()).Rows); Assert.Equal(2, store.SearchTransactions(new(WatchId: "")).Rows.Count);
        Assert.Throws<FormatException>(() => store.SearchTransactions(new(WatchId: _watch.Id)));
    }
    [Fact]
    public async Task ChainRevisionInvalidatesFrozenPaginationAndCancellationIsHonored()
    {
        var store = await Create(); var first = store.SearchTransactions(new());
        await store.RollbackAsync(_watch.Id, null, "h100", default);
        var changed = store.SearchTransactions(new(), new(1000, 20), first.SnapshotId, first.Revision);
        Assert.True(changed.Reset); Assert.Empty(changed.Rows);
        Assert.ThrowsAny<OperationCanceledException>(() => store.SearchTransactions(new(), token: new CancellationToken(true)));
    }
    [Theory]
    [InlineData("abc", "", "")]
    [InlineData("' OR 1=1 --", "", "")]
    [InlineData("", "1e10", "")]
    [InlineData("", "2", "1")]
    public void InvalidSearchDoesNotBecomeAnUnboundedOrInexactQuery(string keyword, string min, string max)
        => Assert.Throws<FormatException>(() => new TransactionSearch(keyword, Minimum: min, Maximum: max).Validate());
    [Fact]
    public void DecimalBoundsAndCsvPreservePrecisionAndNeutralizeSpreadsheetFormulas()
    {
        Assert.Equal((new System.Numerics.BigInteger(1), new System.Numerics.BigInteger(2)), DecimalAmount.Bounds("0.0000011", 6));
        var row = new TransactionRow(1, Chain.Tron, "time", 1000, "=CMD()", "to", "12345678901234567890.123456", new string('a', 64), 100, "contract", "@user", "转出");
        var csv = TransactionExport.Csv([row]); Assert.Contains("'@user", csv); Assert.Contains("'=CMD()", csv); Assert.Contains(row.Amount, csv);
        Assert.Equal("tronscan.org", TransactionExport.Explorer(Chain.Tron, row.Hash).Host);
        Assert.Throws<FormatException>(() => TransactionExport.Explorer(Chain.Tron, "https://evil.example"));
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
