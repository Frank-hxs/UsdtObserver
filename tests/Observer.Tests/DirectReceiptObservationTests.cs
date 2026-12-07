using System.Globalization;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class DirectReceiptObservationTests
{
    [Fact]
    public async Task FiltersBeforePagingAndPromotesOnlyTheExactOutgoingReceipt()
    {
        var temp = Directory.CreateTempSubdirectory("ObserverDirectReceiptFixture");
        try
        {
            var file = Path.Combine(temp.FullName, "history.db");
            var store = new WalletHistoryStore(file);
            Assert.Empty(await store.ReadPageAsync(WalletTransferKey.First, 1, default));
            Assert.Empty(await store.DirectPageAsync(long.MaxValue, 1, default));
            var payer = TronAddress.FromHex("41" + new string('1', 40));
            var recipient = TronAddress.FromHex("41" + new string('2', 40));

            await using (var journal = new SqliteConnection("Data Source=" + file + ".payments;Pooling=false"))
            {
                await journal.OpenAsync();
                var states = new[] { DirectPaymentState.ExecutionFailed, DirectPaymentState.AwaitingResult,
                    DirectPaymentState.NodeRejected, DirectPaymentState.Confirmed, DirectPaymentState.Submitted };
                for (var index = 0; index < states.Length; index++)
                {
                    using var insert = journal.CreateCommand();
                    insert.CommandText = """
                        INSERT INTO DirectPayments(RequestId,CreatedUtc,OwnerAddress,Recipient,AmountSun,FeeLimitSun,TxHash,State,Detail)
                        VALUES(@request,@time,@owner,@to,100000,30000000,@hash,@state,'')
                        """;
                    insert.Parameters.AddWithValue("@request", Guid.NewGuid().ToString("N"));
                    insert.Parameters.AddWithValue("@time", index + 1);
                    insert.Parameters.AddWithValue("@owner", payer);
                    insert.Parameters.AddWithValue("@to", recipient);
                    insert.Parameters.AddWithValue("@hash", (index + 1).ToString("x64", CultureInfo.InvariantCulture));
                    insert.Parameters.AddWithValue("@state", (int)states[index]);
                    await insert.ExecuteNonQueryAsync();
                }
            }

            await using (var history = new SqliteConnection("Data Source=" + file + ";Pooling=false"))
            {
                await history.OpenAsync();
                using var insert = history.CreateCommand();
                insert.CommandText = """
                    INSERT INTO WalletOutgoings(OwnerAddress,Recipient,TxHash,LogIndex,RawAmount,Height,BlockHash,TimeUtc)
                    VALUES(@owner,@to,@hash,0,'100000',1,'fixture',1),
                          (@owner,@different,@wrongHash,0,'100000',1,'fixture',1)
                    """;
                insert.Parameters.AddWithValue("@owner", payer);
                insert.Parameters.AddWithValue("@to", recipient);
                insert.Parameters.AddWithValue("@different", TronAddress.FromHex("41" + new string('3', 40)));
                insert.Parameters.AddWithValue("@hash", 5.ToString("x64", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("@wrongHash", 2.ToString("x64", CultureInfo.InvariantCulture));
                await insert.ExecuteNonQueryAsync();
            }

            var waiting = await store.DirectPageAsync(long.MaxValue, 2, default, DirectReceiptFilter.NotReceived);
            Assert.Equal(new long[] { 3, 2 }, waiting.Select(record => record.Id));
            Assert.Equal("尚未确认到账", waiting[1].ReceiptStatusText);
            Assert.Equal(1, Assert.Single(await store.DirectPageAsync(waiting[^1].Id, 2, default, DirectReceiptFilter.NotReceived)).Id);
            var confirmed = await store.DirectPageAsync(long.MaxValue, 2, default, DirectReceiptFilter.Received);
            Assert.Equal(new long[] { 5, 4 }, confirmed.Select(record => record.Id));
            var observed = await store.ReadObservedDirectPaymentsAsync(
            [
                new ReceiptWatchRow(10, recipient, "正常", 5, 24, 0),
                new ReceiptWatchRow(11, TronAddress.FromHex("41" + new string('3', 40)), "另一个", 5, 24, 0),
                new ReceiptWatchRow(12, recipient, "不同观察时段", (long)TimeSpan.FromDays(3).TotalMilliseconds, 24, 0)
            ], default);
            Assert.Equal(PaymentHash(5), Assert.Single(observed).Value.Hash);
            Assert.Equal(DirectPaymentState.Confirmed, observed[10].State);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task ManualWatchListKeepsSavedAddressesAcrossUpgradeAndClearsOnlyThoseRows()
    {
        var temp = Directory.CreateTempSubdirectory("ObserverManualWatchFixture");
        var file = Path.Combine(temp.FullName, "ledger.db");
        try
        {
            var address = TronAddress.FromHex("41" + new string('5', 40));
            await using (var legacy = new SqliteConnection("Data Source=" + file + ";Pooling=false"))
            {
                await legacy.OpenAsync();
                using var insert = legacy.CreateCommand();
                insert.CommandText = """
                    CREATE TABLE ReceiptWatches(Id INTEGER PRIMARY KEY AUTOINCREMENT,Address TEXT NOT NULL,Label TEXT NOT NULL,
                        CreatedUtc INTEGER NOT NULL,WatchHours INTEGER NOT NULL,LastCheckedUtc INTEGER NOT NULL DEFAULT 0);
                    INSERT INTO ReceiptWatches(Address,Label,CreatedUtc,WatchHours) VALUES(@address,'旧手动备注',1,24),(@address,'任务 #900',2,24);
                    """;
                insert.Parameters.AddWithValue("@address", address);
                await insert.ExecuteNonQueryAsync();
            }
            var store = new DisbursementStore(file);
            store.Initialize();
            Assert.Equal("旧手动备注", Assert.Single(await store.ReadManualReceiptWatchesPageAsync(long.MaxValue, 25, default)).Label);

            var id = await store.AddReceiptWatchAsync(address, "任务 #123", 24);
            var page = await store.ReadManualReceiptWatchesPageAsync(long.MaxValue, 1, default);
            Assert.Equal(id, Assert.Single(page).Id);
            Assert.Equal(id, Assert.Single(await store.ReadManualReceiptWatchesPageAsync(long.MaxValue, 25, default,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).Id);
            await store.DeleteManualReceiptWatchesAsync(null, default);
            Assert.Empty(await store.ReadManualReceiptWatchesPageAsync(long.MaxValue, 25, default));
            Assert.Equal("任务 #900", Assert.Single(await store.ReadReceiptWatchesAsync()).Label);
        }
        finally
        {
            using var pool = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, DefaultTimeout = 5 }.ToString());
            SqliteConnection.ClearPool(pool);
            temp.Delete(recursive: true);
        }
    }

    [MySqlFact]
    public async Task ManualAddressUsesTheNewestExactRecipientInTheMySqlJournal()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(1);
        var history = WalletHistoryStore.ForMainWallets(fixture.VaultPath)!;
        Assert.Empty(await history.DirectPageAsync(long.MaxValue, 1, default));
        var payer = TronAddress.FromHex("41" + new string('6', 40));
        var recipient = TronAddress.FromHex("41" + new string('7', 40));
        var other = TronAddress.FromHex("41" + new string('8', 40));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var connection = fixture.CreateConnection(history.DirectDatabaseName);
        await connection.OpenAsync();
        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO DirectPayments(RequestId,CreatedUtc,OwnerAddress,Recipient,AmountSun,FeeLimitSun,TxHash,State,Detail)
            VALUES(@request1,@at,@owner,@to,100000,30000000,@hash1,3,''),
                  (@request2,@at,@owner,@other,100000,30000000,@hash2,3,''),
                  (@request3,@at,@owner,@to,200000,30000000,@hash3,2,'')
            """;
        insert.Parameters.AddWithValue("@at", now);
        insert.Parameters.AddWithValue("@owner", payer);
        insert.Parameters.AddWithValue("@to", recipient);
        insert.Parameters.AddWithValue("@other", other);
        for (var i = 1; i <= 3; i++)
        {
            insert.Parameters.AddWithValue("@request" + i, Guid.NewGuid().ToString("N"));
            insert.Parameters.AddWithValue("@hash" + i, PaymentHash(i));
        }
        await insert.ExecuteNonQueryAsync();
        var matched = await history.ReadObservedDirectPaymentsAsync([new ReceiptWatchRow(1, recipient, "fixture", now, 24, 0)], default);
        Assert.Equal(PaymentHash(3), Assert.Single(matched).Value.Hash);
        Assert.Equal(DirectPaymentState.NodeRejected, matched[1].State);
    }

    private static string PaymentHash(int id) => id.ToString("x64", CultureInfo.InvariantCulture);
}
