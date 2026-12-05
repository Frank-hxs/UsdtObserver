using Observer.Core;
using Observer.Infrastructure;
using Xunit;

namespace Observer.Tests;

public sealed class WalletHistoryTests
{
    private static readonly string Owner = TronAddress.FromHex("41" + new string('2', 40));
    private static readonly string Recipient = TronAddress.FromHex("41" + new string('3', 40));
    private static readonly string Block = new('a', 64);
    private static readonly NodeConnection Node = new(Chain.Tron, "https://node.invalid", "", IndexLagSeconds: 30);
    private static Transfer Outgoing(long time, int ordinal) =>
        new("event" + ordinal, "history", 100, Block, new string('b', 64), ordinal, Owner, Recipient, "121920000", time);

    [Fact]
    public async Task ResumedPagesAreAtomicDeduplicatedAndKeysetPaged()
    {
        var dir = Directory.CreateTempSubdirectory("ObserverHistory");
        try
        {
            var file = Path.Combine(dir.FullName, "fixture.db");
            var store = new WalletHistoryStore(file);
            await VerifyStorageAsync(store, () => new WalletHistoryStore(file));
        }
        finally { dir.Delete(true); }
    }

    [MySqlFact]
    public async Task MySqlCreatesItsOwnHistoryDatabaseAndKeepsCommittedPages()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(1);
        await fixture.ReserveHistoryDatabaseAsync();
        WalletHistoryStore Factory() => WalletHistoryStore.ForMainWallets(fixture.VaultPath) ?? throw new InvalidOperationException();
        Assert.Empty(await Factory().ReadPageAsync(WalletTransferKey.First, 1, default));
        using (var emptyFixture = fixture.CreateConnection(MySqlWalletLayout.GetWalletHistoryDatabase(fixture.Options)))
        {
            await emptyFixture.OpenAsync();
            using var interrupted = emptyFixture.CreateCommand();
            interrupted.CommandText = "UPDATE ObserverStorageMetadata SET Ready=-1 WHERE Singleton=1; DROP TABLE WalletHistoryCursors";
            await interrupted.ExecuteNonQueryAsync();
        }
        await VerifyStorageAsync(Factory(), Factory);
        using var connection = fixture.CreateConnection(MySqlWalletLayout.GetWalletHistoryDatabase(fixture.Options));
        await connection.OpenAsync();
        MySqlSchema.VerifyManagedStructure(connection, RelationalStoreRole.WalletHistory);
    }

    private static async Task VerifyStorageAsync(WalletHistoryStore store, Func<WalletHistoryStore> reopen)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var owner = new MainWalletEntry(1, Chain.Tron, Owner, "", false, now - 600000);
        var first = await store.ReadCursorAsync(owner, default);
        var next = first with { Fingerprint = "next", ToUtc = now };
        var event0 = Outgoing(now - 10000, 0); var event1 = Outgoing(event0.TimeUtc, 1);
        Assert.True(await store.CommitPageAsync(owner, first, next, [event0], default));
        var reopened = reopen();
        var cursor = await reopened.ReadCursorAsync(owner, default);
        Assert.Equal("next", cursor.Fingerprint);
        Assert.False(await reopened.CommitPageAsync(owner, first, next, [event1], default));
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.CommitPageAsync(owner, cursor, next, [event1, event0 with { From = Recipient }], default));
        Assert.Equal(cursor, await store.ReadCursorAsync(owner, default));
        Assert.Single(await store.ReadPageAsync(WalletTransferKey.First, 10, default));
        Assert.True(await reopened.CommitPageAsync(owner, cursor, next with { Fingerprint = "" }, [event0, event1], default));
        var page1 = Assert.Single(await store.ReadPageAsync(WalletTransferKey.First, 1, default));
        var page2 = Assert.Single(await store.ReadPageAsync(page1.PageKey, 1, default));
        Assert.Equal(1, page1.LogIndex); Assert.Equal(0, page2.LogIndex); Assert.Equal("121.92", page1.AmountText);
        Assert.Empty(await store.ReadPageAsync(page2.PageKey, 10, default));
    }

    [Fact]
    public async Task OnlyOwnedOutgoingConfirmedEventsAreSyncedAndAFailedReadPreservesTheWindow()
    {
        var dir = Directory.CreateTempSubdirectory("ObserverHistory");
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var store = new WalletHistoryStore(Path.Combine(dir.FullName, "sync.db"));
            var owner = new MainWalletEntry(1, Chain.Tron, Owner, "", false, now - 3600000);
            var node = new HistoryNode(owner, now);
            var sync = new WalletTransferSync(store, (_, _, _) => Task.FromResult(new MainWalletPage([owner], null, true)), () => Node, node, node);
            Assert.True((await sync.ReadRoundAsync(default)).More);
            Assert.Single(await store.ReadPageAsync(WalletTransferKey.First, 25, default));
            var checkpoint = await store.ReadCursorAsync(owner, default);
            Assert.Equal(1, (await sync.ReadRoundAsync(default)).Incomplete);
            Assert.Equal(checkpoint, await store.ReadCursorAsync(owner, default));
            Assert.False((await sync.ReadRoundAsync(default)).More);
            Assert.Equal(2, (await store.ReadPageAsync(WalletTransferKey.First, 25, default)).Count);
            Assert.Equal(3, node.Pages);
            await sync.ReadRoundAsync(default);
            Assert.Equal(3, node.Pages);
        }
        finally { dir.Delete(true); }
    }

    private sealed class HistoryNode(MainWalletEntry owner, long time) : IAddressHistoryReader, IChainReader
    {
        public int Pages { get; private set; }
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) => Task.FromResult(100L);
        public Task<BlockHeader> ReadHeaderAsync(MonitorConfig config, long height, CancellationToken token) => Task.FromResult(new BlockHeader(height, Block, "", time));
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token) => throw new NotSupportedException();
        public Task<AddressHistoryPage> ReadPageAsync(AddressWindow window, CancellationToken token)
        {
            Assert.Equal(Owner, window.Config.Address); Assert.Equal(MainWalletAsset.TronUsdt, window.Config.Contract);
            Assert.Equal(owner.ImportedUtc, window.FromUtc); Assert.Equal(time - 30000, window.ToUtc);
            Assert.True(window.NewestFirst && window.OutgoingOnly);
            Pages++;
            if (Pages == 2) throw new InvalidDataException("模拟节点失败");
            Assert.Equal(Pages == 1 ? null : "next", window.Fingerprint);
            return Task.FromResult(new AddressHistoryPage([Outgoing(time - 60000, Pages == 1 ? 0 : 1)], Pages == 1 ? "next" : null, 1));
        }
    }
}
