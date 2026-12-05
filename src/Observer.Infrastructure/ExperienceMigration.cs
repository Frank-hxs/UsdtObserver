using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion5(DbConnection c, int version)
    {
        if (version >= 5) return;
        if (version > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = c.DataSource + $".before-v5-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db" }.ToString());
            backup.Open(); c.BackupDatabase(backup);
        }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE INDEX ix_events_time ON Events(TimeUtc DESC,Id DESC);
            CREATE INDEX ix_events_hash ON Events(TxHash,TimeUtc DESC,Id DESC);
            CREATE INDEX ix_events_sender_search ON Events(Sender,TimeUtc DESC,Id DESC);
            CREATE INDEX ix_events_recipient_search ON Events(Recipient,TimeUtc DESC,Id DESC);
            CREATE TABLE WatchNotificationStarts(WatchId TEXT PRIMARY KEY REFERENCES Monitors(Id),FromUtc INTEGER NOT NULL);
            INSERT INTO WatchNotificationStarts SELECT WatchId,$now FROM CaptureBindings;
            CREATE TABLE TransferAlerts(Id INTEGER PRIMARY KEY AUTOINCREMENT,WatchId TEXT NOT NULL REFERENCES Monitors(Id),EventKey TEXT NOT NULL,
                Direction TEXT NOT NULL,Network INTEGER NOT NULL,Decimals INTEGER NOT NULL,Sender TEXT NOT NULL,Recipient TEXT NOT NULL,
                Amount TEXT NOT NULL,TxHash TEXT NOT NULL,TimeUtc INTEGER NOT NULL,CreatedUtc INTEGER NOT NULL,
                DeliveredUtc INTEGER NOT NULL DEFAULT 0,ReadUtc INTEGER NOT NULL DEFAULT 0,State TEXT NOT NULL DEFAULT 'Active',UNIQUE(WatchId,EventKey));
            CREATE INDEX ix_alert_pending ON TransferAlerts(DeliveredUtc,Id);
            CREATE INDEX ix_alert_unread ON TransferAlerts(ReadUtc,Id DESC);
            CREATE INDEX ix_alert_watch ON TransferAlerts(WatchId,Id);
            PRAGMA user_version=5;
            """;
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); cmd.ExecuteNonQuery(); tx.Commit();
    }
}
