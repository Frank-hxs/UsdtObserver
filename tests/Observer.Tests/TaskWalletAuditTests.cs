using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class TaskWalletAuditTests
{
    [Fact]
    public async Task OldTasksRemainUnattributedAndActualWalletChecksSurviveRestartAndSelectionChanges()
    {
        var directory = Directory.CreateTempSubdirectory("ObserverTaskWalletAudit");
        var path = Path.Combine(directory.FullName, "history.db");
        var settings = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
        try
        {
            var store = new DisbursementStore(path); store.Initialize();
            using var db = new SqliteConnection(settings); db.Open();
            using var seed = db.CreateCommand();
            // An old task database, with records from before wallet-check auditing was introduced.
            seed.CommandText = """
                DROP TABLE TaskWalletChecks;
                INSERT INTO Disbursements(ObservationId,WatchLabel,CAddress,ObservedSun,AmountSun,AmountMode,State,Error,CreatedUtc,UpdatedUtc)
                VALUES(1,'yesterday','old1',1,1,0,8,'original result',1000,2000),(2,'older','old2',1,1,0,8,'other result',900,1500);
                """;
            seed.ExecuteNonQuery();
            Assert.False(TaskWalletAudit.Exists(db));
            store.Initialize(); store.Initialize();
            var legacy = (await store.ReadHistoryPageAsync()).Rows.Single(r => r.ObservationId == 1);
            Assert.Null(legacy.LastWalletCheck);
            var first = TronAddress.FromHex("41" + new string('1', 40));
            var second = TronAddress.FromHex("41" + new string('2', 40));
            await store.RecordWalletCheckAsync(legacy.Id, first, default);
            await store.RecordWalletCheckAsync(legacy.Id, first, default);
            await store.RecordWalletCheckAsync(legacy.Id, second, default);
            var after = (await new DisbursementStore(path).ReadHistoryPageAsync()).Rows;
            var audited = after.Single(r => r.Id == legacy.Id);
            Assert.Equal(second, audited.LastWalletCheck?.Address); Assert.True(audited.LastWalletCheck?.StartedUtc > 2000);
            Assert.Equal(legacy, audited with { LastWalletCheck = null });
            Assert.Null(after.Single(r => r.Id != legacy.Id).LastWalletCheck);
            await Assert.ThrowsAsync<FormatException>(() => store.RecordWalletCheckAsync(legacy.Id, new string('0', 64), default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RecordWalletCheckAsync(legacy.Id, first, new CancellationToken(true)));
            seed.CommandText = "SELECT Address FROM TaskWalletChecks WHERE TaskId=1 ORDER BY Id";
            using var rows = seed.ExecuteReader(); Assert.True(rows.Read()); Assert.Equal(first, rows.GetString(0));
            Assert.True(rows.Read()); Assert.Equal(second, rows.GetString(0)); Assert.False(rows.Read());
        }
        finally
        {
            using var pool = new SqliteConnection(settings); SqliteConnection.ClearPool(pool);
            directory.Delete(true);
        }
    }
}
