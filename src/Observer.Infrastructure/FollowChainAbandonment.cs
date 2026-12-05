using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    /// <summary>Stops only first hops eligible for the triggering C1 payment. Later or unrelated first hops retain their own subscriptions.</summary>
    private static int StopFollowChain(DbConnection c, DbTransaction tx, long observationId, string hash, string address, long now)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE FollowLinks AS l SET State='Abandoned',AbandonHash=$hash,AbandonAddress=$address,AbandonedUtc=$now
            WHERE l.State='Valid' AND EXISTS(
                SELECT 1 FROM CObservations cause JOIN AddressScopes s ON s.Id=l.ScopeId
                JOIN Events e ON e.EventKey=cause.SecondKey
                WHERE cause.Id=$case AND s.DataId=cause.DataId AND s.Address=cause.B AND
            """ + " " + AfterFollowSeed + ");";
        cmd.Parameters.AddWithValue("$case", observationId); cmd.Parameters.AddWithValue("$hash", hash);
        cmd.Parameters.AddWithValue("$address", address); cmd.Parameters.AddWithValue("$now", now);
        var changed = cmd.ExecuteNonQuery();
        cmd.CommandText = """
            UPDATE TransferAlerts SET State='Invalidated',DeliveredUtc=CASE WHEN DeliveredUtc=0 THEN $now ELSE DeliveredUtc END
            WHERE Kind='CObservation' AND State='Active' AND EventKey IN(
                SELECT 'cobs:'||o.Id||':'||k.State FROM CObservations o
                JOIN FollowLinks l ON l.Id=o.LinkId
                JOIN (SELECT 'Quiet' State UNION ALL SELECT 'Diverted' UNION ALL SELECT 'CSpent' UNION ALL SELECT 'OrderUnknown') k
                WHERE l.State='Abandoned' AND l.AbandonedUtc=$now AND l.AbandonHash=$hash AND l.AbandonAddress=$address);
            UPDATE CObservations SET State='Abandoned',ReasonHash=$hash,ReasonAddress=$address,CheckedUtc=$now
            WHERE LinkId IN(SELECT Id FROM FollowLinks WHERE State='Abandoned' AND AbandonedUtc=$now AND AbandonHash=$hash AND AbandonAddress=$address);
            """;
        cmd.ExecuteNonQuery(); return changed;
    }

    private static void MigrateVersion13(DbConnection c, int version)
    {
        if (version >= 13) return;
        if (version > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = c.DataSource + $".before-v13-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db", Pooling = false
            }.ToString()); backup.Open(); c.BackupDatabase(backup);
        }
        HashSet<string> columns = [];
        using (var info = c.CreateCommand()) { info.CommandText = "PRAGMA table_info(FollowLinks)"; using var r = info.ExecuteReader(); while (r.Read()) columns.Add(r.GetString(1)); }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        foreach (var (name, declaration) in new[] { ("AbandonHash", "TEXT NOT NULL DEFAULT ''"), ("AbandonAddress", "TEXT NOT NULL DEFAULT ''"), ("AbandonedUtc", "INTEGER NOT NULL DEFAULT 0") })
        {
            if (columns.Contains(name)) continue;
            cmd.CommandText = $"ALTER TABLE FollowLinks ADD COLUMN {name} {declaration}"; cmd.ExecuteNonQuery();
        }
        cmd.CommandText = "CREATE INDEX IF NOT EXISTS ix_c_observation_link_state ON CObservations(LinkId,State)"; cmd.ExecuteNonQuery();
        while (true)
        {
            cmd.CommandText = "SELECT o.Id,o.ReasonHash,o.ReasonAddress FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId WHERE o.State='Diverted' AND l.State='Valid' LIMIT 128";
            List<(long Id, string Hash, string Address)> old = [];
            using (var r = cmd.ExecuteReader()) while (r.Read()) old.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
            if (old.Count == 0) break;
            foreach (var item in old)
            {
                if (StopFollowChain(c, tx, item.Id, item.Hash, item.Address, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) > 0) continue;
                cmd.CommandText = "UPDATE CObservations SET State='Invalidated' WHERE Id=$id AND State='Diverted'"; cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$id", item.Id); cmd.ExecuteNonQuery();
            }
        }
        cmd.CommandText = "PRAGMA user_version=13"; cmd.ExecuteNonQuery(); tx.Commit();
    }
}
