using System.Data.Common;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion3(DbConnection c, int previousVersion)
    {
        if (previousVersion >= 3) return;
        if (previousVersion > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = c.DataSource + $".before-v3-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db" }.ToString());
            backup.Open(); c.BackupDatabase(backup);
        }
        List<(MonitorConfig Config, ScanPosition Position)> watches = [];
        using (var read = c.CreateCommand())
        {
            read.CommandText = "SELECT Config,Height,Hash,TimeUtc,AnchorUtc FROM Monitors";
            using var r = read.ExecuteReader(); while (r.Read()) watches.Add((DecodeConfig(r.GetString(0)), new(r.GetInt64(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4))));
        }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE NodeConnections(Chain INTEGER PRIMARY KEY,ProtectedConfig TEXT NOT NULL);
            CREATE TABLE CaptureStreams(Id TEXT PRIMARY KEY REFERENCES Monitors(Id),Chain INTEGER NOT NULL,Contract TEXT NOT NULL,UNIQUE(Chain,Contract));
            CREATE TABLE CaptureBindings(WatchId TEXT PRIMARY KEY REFERENCES Monitors(Id),CaptureId TEXT NOT NULL REFERENCES CaptureStreams(Id));
            CREATE INDEX ix_bindings_capture ON CaptureBindings(CaptureId,WatchId);
            """;
        cmd.ExecuteNonQuery();
        foreach (var sources in watches.GroupBy(x => x.Config.Chain))
        {
            var source = sources.LastOrDefault(x => x.Config.ApiKey.Length > 0).Config ?? sources.Last().Config;
            SaveConnection(c, tx, new(source.Chain, source.Endpoint, source.ApiKey));
        }
        foreach (var group in watches.GroupBy(x => CaptureIdentity(x.Config)))
        {
            var ordered = group.OrderBy(x => x.Config.StartBlock).ThenByDescending(x => x.Position.Height).ToArray();
            var primary = ordered[0];
            foreach (var watch in ordered)
            {
                EnsureCapture(c, tx, watch.Config);
                using var copy = c.CreateCommand(); copy.Transaction = tx;
                copy.Parameters.AddWithValue("$capture", group.Key); copy.Parameters.AddWithValue("$watch", watch.Config.Id);
                copy.CommandText = """
                    SELECT COUNT(*) FROM Events a JOIN Events b ON b.MonitorId=$capture AND b.TxHash=a.TxHash AND b.Ordinal=a.Ordinal
                    WHERE a.MonitorId=$watch AND (a.Height<>b.Height OR a.BlockHash<>b.BlockHash OR a.Sender<>b.Sender OR a.Recipient<>b.Recipient OR a.Amount<>b.Amount OR a.TimeUtc<>b.TimeUtc);
                    """;
                if ((long)copy.ExecuteScalar()! != 0) throw new InvalidDataException("旧监控数据的相同链事件发生冲突；迁移已回滚，请保留备份复核");
                copy.CommandText = "SELECT COUNT(*) FROM ScannedBlocks a JOIN ScannedBlocks b ON b.MonitorId=$capture AND b.Height=a.Height WHERE a.MonitorId=$watch AND a.Hash<>b.Hash";
                if ((long)copy.ExecuteScalar()! != 0) throw new InvalidDataException("旧监控区块存在分支冲突，迁移已回滚");
                copy.CommandText = """
                    INSERT INTO Events(EventKey,MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex)
                    SELECT $capture||':'||TxHash||':'||Ordinal,$capture,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex FROM Events WHERE MonitorId=$watch
                    ON CONFLICT(EventKey) DO UPDATE SET TxIndex=MAX(Events.TxIndex,excluded.TxIndex);
                    INSERT INTO ScannedBlocks SELECT $capture,Height,Hash,ParentHash,TimeUtc,AnchorUtc FROM ScannedBlocks WHERE MonitorId=$watch ON CONFLICT DO NOTHING;
                    INSERT INTO ObservedAddresses SELECT $capture,Address,Suffix4 FROM ObservedAddresses WHERE MonitorId=$watch ON CONFLICT DO NOTHING;
                    INSERT INTO CaptureBindings VALUES($watch,$capture);
                    DELETE FROM Events WHERE MonitorId=$watch;
                    DELETE FROM ScannedBlocks WHERE MonitorId=$watch;
                    DELETE FROM ObservedAddresses WHERE MonitorId=$watch;
                    UPDATE Monitors SET Config=$config WHERE Id=$watch;
                    DELETE FROM AnalysisStatus WHERE MonitorId=$watch;
                    """;
                copy.Parameters.AddWithValue("$config", ConfigJson(watch.Config)); copy.ExecuteNonQuery();
            }
            using var boundary = c.CreateCommand(); boundary.Transaction = tx;
            boundary.CommandText = "UPDATE Monitors SET Height=$height,Hash=$hash,TimeUtc=$time,AnchorUtc=$anchor WHERE Id=$id";
            boundary.Parameters.AddWithValue("$id", group.Key); boundary.Parameters.AddWithValue("$height", primary.Position.Height);
            boundary.Parameters.AddWithValue("$hash", primary.Position.Hash); boundary.Parameters.AddWithValue("$time", primary.Position.TimeUtc); boundary.Parameters.AddWithValue("$anchor", primary.Position.AnchorUtc); boundary.ExecuteNonQuery();
        }
        cmd.CommandText = "PRAGMA user_version=3"; cmd.ExecuteNonQuery(); tx.Commit();
    }
}
