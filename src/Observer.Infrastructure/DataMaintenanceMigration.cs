using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion9(DbConnection c, int version)
    {
        if (version >= 9) return;
        if (version > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = c.DataSource + $".before-v9-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db" }.ToString());
            backup.Open(); c.BackupDatabase(backup);
        }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS ClearedAlertKeys(WatchId TEXT NOT NULL REFERENCES Monitors(Id),EventKey TEXT NOT NULL,PRIMARY KEY(WatchId,EventKey)); PRAGMA user_version=9;";
        cmd.ExecuteNonQuery(); tx.Commit();
    }
}
