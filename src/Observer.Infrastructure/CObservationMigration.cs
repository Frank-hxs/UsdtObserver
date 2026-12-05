using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion8(DbConnection c, int version)
    {
        if (version >= 8) return;
        if (version > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = c.DataSource + $".before-v8-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db" }.ToString());
            backup.Open(); c.BackupDatabase(backup);
        }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE CObservations(Id INTEGER PRIMARY KEY AUTOINCREMENT,WatchId TEXT NOT NULL REFERENCES Monitors(Id),LinkId INTEGER NOT NULL REFERENCES FollowLinks(Id),
                SecondKey TEXT NOT NULL,DataId TEXT NOT NULL REFERENCES CaptureStreams(Id),B TEXT NOT NULL,C TEXT NOT NULL,SecondHash TEXT NOT NULL,
                Height INTEGER NOT NULL,TxIndex INTEGER NOT NULL,Ordinal INTEGER NOT NULL,StartedUtc INTEGER NOT NULL,DeadlineUtc INTEGER NOT NULL,Amount TEXT NOT NULL,
                State TEXT NOT NULL DEFAULT 'Pending',ReasonHash TEXT NOT NULL DEFAULT '',ReasonAddress TEXT NOT NULL DEFAULT '',CheckedUtc INTEGER NOT NULL DEFAULT 0,
                UNIQUE(WatchId,SecondKey));
            CREATE INDEX ix_follow_first_hash ON FollowLinks(WatchId,FirstHash);
            CREATE INDEX ix_c_observation_check ON CObservations(State,CheckedUtc,Id);
            CREATE INDEX ix_c_observation_data ON CObservations(DataId,WatchId);
            CREATE INDEX ix_c_observation_link ON CObservations(LinkId,State,DeadlineUtc);
            CREATE INDEX ix_c_observation_window ON CObservations(DeadlineUtc,CheckedUtc);
            ALTER TABLE TransferAlerts ADD COLUMN Kind TEXT NOT NULL DEFAULT 'Transfer';
            PRAGMA user_version=8;
            """;
        cmd.ExecuteNonQuery(); tx.Commit();
    }
}
