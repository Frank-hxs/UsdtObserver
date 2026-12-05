using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class DirectPaymentUpgradeTests
{
    [MySqlFact]
    public async Task PreviousMySqlHistoryKeepsItsManifestCursorAndTransfersBesideTheNewJournal()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(1);
        await fixture.ReserveHistoryDatabaseAsync();
        await fixture.ReserveDirectDatabaseAsync();
        var name = MySqlWalletLayout.GetWalletHistoryDatabase(fixture.Options);
        using var server = fixture.CreateConnection("");
        await server.OpenAsync();
        using var command = server.CreateCommand();
        command.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(name) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
        await command.ExecuteNonQueryAsync();
        server.ChangeDatabase(name);
        command.CommandText = """
            CREATE TABLE ObserverStorageMetadata(Singleton BIGINT PRIMARY KEY,Role VARCHAR(16),SchemaVersion BIGINT,
                ManifestSha256 CHAR(64),InstanceId CHAR(32),Ready BIGINT) ENGINE=InnoDB
            """;
        await command.ExecuteNonQueryAsync();
        string instance = Guid.NewGuid().ToString("N");
        command.CommandText = "INSERT INTO ObserverStorageMetadata VALUES(1,'WalletHistory',1,@old,@instance,1)";
        command.Parameters.AddWithValue("@old",MySqlSchema.GetManifestHash(RelationalStoreRole.WalletHistory));
        command.Parameters.AddWithValue("@instance",instance);
        await command.ExecuteNonQueryAsync();
        foreach (var table in WalletHistorySchema.Tables)
        {
            command.CommandText = table.MySqlSql;
            await command.ExecuteNonQueryAsync();
        }
        command.CommandText = """
            INSERT INTO WalletHistoryCursors VALUES('fixture',3,5,'saved','stamp',7);
            INSERT INTO WalletOutgoings(OwnerAddress,Recipient,TxHash,LogIndex,RawAmount,Height,BlockHash,TimeUtc)
            VALUES('fixture','recipient','hash',1,'34',99,'block',123456)
            """;
        await command.ExecuteNonQueryAsync();
        var upgraded = WalletHistoryStore.ForMainWallets(fixture.VaultPath)!;
        Assert.Empty(await upgraded.DirectPageAsync(long.MaxValue,25,default));
        Assert.Equal("hash",Assert.Single(await upgraded.ReadPageAsync(WalletTransferKey.First,25,default)).Hash);
        command.CommandText = "SELECT InstanceId FROM ObserverStorageMetadata WHERE SchemaVersion=1 AND Ready=1 AND ManifestSha256=@old";
        Assert.Equal(instance, await command.ExecuteScalarAsync());
        command.CommandText = "SELECT Revision FROM WalletHistoryCursors WHERE OwnerAddress='fixture'";
        Assert.Equal(7L, await command.ExecuteScalarAsync());
        MySqlSchema.VerifyManagedStructure(server,RelationalStoreRole.WalletHistory);
        server.ChangeDatabase(upgraded.DirectDatabaseName);
        MySqlSchema.VerifyManagedStructure(server,RelationalStoreRole.DirectPayments);
    }

    [Fact]
    public async Task OldOfflineHistoryAddsOnlyTheNewJournal()
    {
        var dir = Directory.CreateTempSubdirectory("ObserverPaymentUpgrade");
        try
        {
            var file = Path.Combine(dir.FullName,"v1.db");
            using (var db = new SqliteConnection("Data Source="+file+";Pooling=false"))
            {
                db.Open();
                using var q = db.CreateCommand();
                foreach(var t in WalletHistorySchema.Tables)
                {
                    q.CommandText=t.LegacySql; q.ExecuteNonQuery();
                    foreach(var i in t.Indexes) { q.CommandText=i.LegacySql!; q.ExecuteNonQuery(); }
                }
                q.CommandText="PRAGMA application_id=" + MySqlSchema.GetLegacyApplicationId(RelationalStoreRole.WalletHistory) + ";PRAGMA user_version=1";
                q.ExecuteNonQuery();
                q.CommandText="INSERT INTO WalletOutgoings(OwnerAddress,Recipient,TxHash,LogIndex,RawAmount,Height,BlockHash,TimeUtc) VALUES('from','to','id',0,'123',1,'block',1)";
                q.ExecuteNonQuery();
            }
            var store = new WalletHistoryStore(file);
            Assert.Empty(await store.DirectPageAsync(long.MaxValue,25,default));
            Assert.Equal("id",Assert.Single(await store.ReadPageAsync(WalletTransferKey.First,25,default)).Hash);
        }
        finally { dir.Delete(true); }
    }
}
