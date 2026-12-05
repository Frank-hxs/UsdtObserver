using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion7(DbConnection c, int version)
    {
        if (version >= 7) return;
        if (version > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = c.DataSource + $".before-v7-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db" }.ToString());
            backup.Open(); c.BackupDatabase(backup);
        }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE FollowCursors(WatchId TEXT PRIMARY KEY REFERENCES Monitors(Id),LastEventId INTEGER NOT NULL DEFAULT 0,Limited INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE FollowLinks(Id INTEGER PRIMARY KEY AUTOINCREMENT,WatchId TEXT NOT NULL REFERENCES Monitors(Id),FirstKey TEXT NOT NULL,
                ScopeId TEXT NOT NULL REFERENCES AddressScopes(Id),FirstHeight INTEGER NOT NULL,FirstHash TEXT NOT NULL,FirstTxIndex INTEGER NOT NULL,FirstOrdinal INTEGER NOT NULL,
                FirstUtc INTEGER NOT NULL,UntilUtc INTEGER NOT NULL,FirstAmount TEXT NOT NULL,State TEXT NOT NULL DEFAULT 'Valid',Priority INTEGER NOT NULL DEFAULT 0,UNIQUE(WatchId,FirstKey));
            CREATE INDEX ix_follow_scope ON FollowLinks(ScopeId,State,UntilUtc,WatchId);
            CREATE INDEX ix_follow_watch ON FollowLinks(WatchId,Id DESC);
            CREATE INDEX ix_follow_until ON FollowLinks(State,UntilUtc,Id);
            CREATE INDEX ix_events_sender_id ON Events(MonitorId,Sender,Id);
            ALTER TABLE TransferAlerts ADD COLUMN FirstHash TEXT NOT NULL DEFAULT '';
            ALTER TABLE TransferAlerts ADD COLUMN RootAddress TEXT NOT NULL DEFAULT '';
            PRAGMA user_version=7;
            """;
        cmd.ExecuteNonQuery(); tx.Commit();
    }
}
