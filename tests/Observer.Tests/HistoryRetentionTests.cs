using System.Data.Common;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class HistoryRetentionTests
{
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 5, 23, 14, 0, 0, TimeSpan.Zero);
    }
    private static readonly Clock Now = new();
    private static long Cutoff => (Now.GetUtcNow() - TimeSpan.FromHours(2)).ToUnixTimeMilliseconds();

    [Fact]
    public async Task SQLiteRetentionProtectsTransfersTasksAndUnselectedCategories()
    {
        var folder = Directory.CreateTempSubdirectory("ObserverRetention");
        var path = Path.Combine(folder.FullName, "fixture.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
        try
        {
            var store = new ObserverStore(path); store.Initialize();
            using var db = new SqliteConnection(cs); db.Open();
            await VerifyPolicyAsync(store, db);
        }
        finally
        {
            using var pool = new SqliteConnection(cs); SqliteConnection.ClearPool(pool);
            folder.Delete(true);
        }
    }

    [MySqlFact]
    public async Task MySqlRetentionRespectsSharedSettingsAndYieldsToMonitorWrites()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var store = fixture.Monitor;
        using var db = fixture.OpenNative(RelationalStoreRole.Monitor);
        await VerifyPolicyAsync(store, db);
        await store.SaveHistoryRetentionAsync(DataClearScope.Notifications);
        using var writer = RelationalConnection.Open(fixture.MonitorPath, "");
        using var tx = writer.BeginTransaction();
        var otherClient = fixture.Monitor;
        var result = await otherClient.PruneExpiredHistoryAsync(clock: Now);
        Assert.True(result.More); Assert.Equal(0, result.Deleted);
        tx.Rollback();
        // Exercise the MySQL server clock used when computers have different local time settings.
        Assert.False((await otherClient.PruneExpiredHistoryAsync()).More);
    }

    private static async Task VerifyPolicyAsync(ObserverStore store, DbConnection db)
    {
        void Insert(string sql, long time = 0)
        {
            using var cmd = db.CreateCommand(); cmd.CommandText = sql;
            if (sql.Contains("@time", StringComparison.Ordinal)) cmd.Parameters.AddWithValue("@time", time);
            cmd.ExecuteNonQuery();
        }
        long Count(string rows)
        {
            using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM " + rows;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        Insert("INSERT INTO Monitors(Id,Config) VALUES('one','{}')");
        Insert("INSERT INTO Events(Id,EventKey,MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc) VALUES(1,'keep','one',1,'block','hash',0,'A','B','1',@time)", Cutoff - 10);
        for (var i = 0; i < 3; i++)
        {
            var time = Cutoff + i - 1;
            Insert($"INSERT INTO TransferAlerts(WatchId,EventKey,Direction,Network,Decimals,Sender,Recipient,Amount,TxHash,TimeUtc,CreatedUtc) VALUES('one','alert{i}','out',2,6,'a','b','1','hash',@time,@time)", time);
            Insert("INSERT INTO NotificationHistory(MonitorId,Kind,AnchorUtc,DeadlineUtc,CoveredHeight,Message,State,CreatedUtc) VALUES('one','静默观察',@time,@time,1,'message','Active',@time)", time);
            Insert($"INSERT INTO RiskEvidence(MonitorId,ReferenceAddress,ObservedAddress,RuleVersion,SuffixLength,Level,Explanation,EvidenceJson,CoveredHeight,State,UpdatedUtc) VALUES('one','a','b{i}','v',4,'1','note','{{}}',1,'Superseded',@time)", time);
        }
        Insert("INSERT INTO RiskEvidence(MonitorId,ReferenceAddress,ObservedAddress,RuleVersion,SuffixLength,Level,Explanation,EvidenceJson,CoveredHeight,State,UpdatedUtc) VALUES('one','current','current','v',4,'1','note','{}',1,'Active',@time)", Cutoff - 5);
        Assert.Equal(0, (int)store.HistoryRetentionScopes());
        Assert.Equal(0, (await store.PruneExpiredHistoryAsync(clock: Now)).Deleted);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveHistoryRetentionAsync(DataClearScope.Tracking));
        await store.SaveHistoryRetentionAsync(DataClearScope.Notifications);
        Assert.Equal(1, (await store.PruneExpiredHistoryAsync(clock: Now)).Deleted);
        Assert.Equal(2, Count("TransferAlerts")); Assert.Equal(3, Count("NotificationHistory")); Assert.Equal(4, Count("RiskEvidence"));
        Assert.Equal(1, Count("ClearedAlertKeys WHERE WatchId='one' AND EventKey='alert0'"));
        var reopened = new ObserverStore(store.DatabasePath);
        Assert.Equal(DataClearScope.Notifications, reopened.HistoryRetentionScopes());
        await reopened.SaveHistoryRetentionAsync(DataClearScope.Observations | DataClearScope.Risks);
        Assert.Equal(2, (await store.PruneExpiredHistoryAsync(clock: Now)).Deleted);
        Assert.Equal(2, Count("NotificationHistory")); Assert.Equal(3, Count("RiskEvidence"));
        Assert.Equal(1, Count($"ClearedAlertKeys WHERE WatchId='one' AND EventKey='notice-history:静默观察:{Cutoff-1}:{Cutoff-1}'"));
        Assert.Equal(1, Count("RiskEvidence WHERE State='Active'")); Assert.Equal(1, Count("Monitors")); Assert.Equal(1, Count("Events"));
        Assert.Equal(0, (await store.PruneExpiredHistoryAsync(clock: Now)).Deleted);

        // One visit has a fixed cost, including on databases that have never installed a time index.
        using (var tx = db.BeginTransaction())
        {
            for (int i = 0; i < 207; i++)
            {
                using var insert = db.CreateCommand(); insert.Transaction = tx;
                insert.CommandText = "INSERT INTO NotificationHistory(MonitorId,Kind,AnchorUtc,DeadlineUtc,CoveredHeight,Message,State,CreatedUtc) VALUES('one','old',@seed,1,1,'old','Invalidated',1)";
                insert.Parameters.AddWithValue("@seed", i); insert.ExecuteNonQuery();
            }
            tx.Commit();
        }
        var batch = await store.PruneExpiredHistoryAsync(clock: Now);
        Assert.True(batch.More); Assert.InRange(batch.Deleted, 1, 200);
        await store.SaveHistoryRetentionAsync(0);
        Assert.Equal(0, (await reopened.PruneExpiredHistoryAsync(clock: Now)).Deleted);
        await store.SaveHistoryRetentionAsync(DataClearScope.Observations);
        Assert.Equal(207 - batch.Deleted, (await reopened.PruneExpiredHistoryAsync(clock: Now)).Deleted);
        Assert.Equal(2, Count("NotificationHistory")); Assert.Equal(2, Count("TransferAlerts"));
    }
}
