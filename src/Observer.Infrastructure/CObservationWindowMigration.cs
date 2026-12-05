using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion12(DbConnection c, int version)
    {
        if (version >= 12) return;
        if (version > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = c.DataSource + $".before-v12-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db", Pooling = false
            }.ToString());
            backup.Open(); c.BackupDatabase(backup);
        }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS CObservationCoverage(
                ObservationId INTEGER NOT NULL REFERENCES CObservations(Id) ON DELETE CASCADE,
                ScopeId TEXT NOT NULL REFERENCES AddressScopes(Id) ON DELETE CASCADE,
                FromUtc INTEGER NOT NULL DEFAULT 0,CoveredUtc INTEGER NOT NULL DEFAULT 0,
                BoundaryHeight INTEGER NOT NULL DEFAULT -1,BoundaryHash TEXT NOT NULL DEFAULT '',
                PolicyStamp TEXT NOT NULL DEFAULT '',Revision INTEGER NOT NULL DEFAULT 0,
                State TEXT NOT NULL DEFAULT 'Waiting',LastCheckedUtc INTEGER NOT NULL DEFAULT 0,
                NextAttemptUtc INTEGER NOT NULL DEFAULT 0,Error TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(ObservationId,ScopeId));
            CREATE INDEX IF NOT EXISTS ix_c_observation_coverage_schedule ON CObservationCoverage(NextAttemptUtc,LastCheckedUtc);
            CREATE INDEX IF NOT EXISTS ix_c_observation_state_deadline ON CObservations(State,DeadlineUtc,CheckedUtc);
            PRAGMA user_version=12;
            """;
        cmd.ExecuteNonQuery(); tx.Commit();
    }
}
