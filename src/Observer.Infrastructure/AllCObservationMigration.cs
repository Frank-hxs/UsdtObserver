using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion11(DbConnection c, int version)
    {
        if (version >= 11) return;
        if (version > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = c.DataSource + $".before-v11-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db", Pooling = false
            }.ToString());
            backup.Open(); c.BackupDatabase(backup);
        }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE Settings SET Value=json_remove(Value,'$.AutoCAddress') WHERE Key='FollowOptions' AND json_valid(Value);
            UPDATE CObservations SET State='Invalidated',ReasonHash='',ReasonAddress='',CheckedUtc=0 WHERE State='Excluded';
            PRAGMA user_version=11;
            """;
        // Old exclusions must re-enter through bounded discovery, rather than bypass the pending-observation limit.
        cmd.ExecuteNonQuery(); tx.Commit();
    }
}
