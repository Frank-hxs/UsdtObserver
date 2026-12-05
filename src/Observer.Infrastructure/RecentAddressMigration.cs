using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion10(DbConnection c, int version)
    {
        if (version >= 10) return;
        if (version > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = c.DataSource + $".before-v10-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db",
                Pooling = false
            }.ToString());
            backup.Open(); c.BackupDatabase(backup);
        }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS RecentAddressScopes(
                ScopeId TEXT PRIMARY KEY REFERENCES AddressScopes(Id) ON DELETE CASCADE,
                FromUtc INTEGER NOT NULL DEFAULT 0,CoveredUtc INTEGER NOT NULL DEFAULT 0,
                BoundaryHeight INTEGER NOT NULL DEFAULT -1,BoundaryHash TEXT NOT NULL DEFAULT '',
                LastCheckedUtc INTEGER NOT NULL DEFAULT 0,LastCompleteUtc INTEGER NOT NULL DEFAULT 0,
                State TEXT NOT NULL DEFAULT 'AwaitingRecent',Error TEXT NOT NULL DEFAULT '',
                NextAttemptUtc INTEGER NOT NULL DEFAULT 0,ConnectionStamp TEXT NOT NULL DEFAULT '');
            CREATE INDEX IF NOT EXISTS ix_address_staging_event ON AddressStaging(EventKey);
            CREATE INDEX IF NOT EXISTS ix_alerts_time ON TransferAlerts(TimeUtc DESC,Id DESC);
            CREATE INDEX IF NOT EXISTS ix_alerts_state_time ON TransferAlerts(State,TimeUtc DESC,Id DESC);
            CREATE INDEX IF NOT EXISTS ix_alerts_state_unread_time ON TransferAlerts(State,ReadUtc,TimeUtc DESC,Id DESC);
            CREATE INDEX IF NOT EXISTS ix_recent_address_schedule ON RecentAddressScopes(NextAttemptUtc,LastCheckedUtc);
            PRAGMA user_version=10;
            """;
        cmd.ExecuteNonQuery(); tx.Commit();
    }
}
