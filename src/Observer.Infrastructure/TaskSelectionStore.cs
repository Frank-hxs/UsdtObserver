using System.Data.Common;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void MigrateVersion6(DbConnection c, int version)
    {
        if (version >= 6) return;
        if (version > 0)
        {
            using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = c.DataSource + $".before-v6-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db" }.ToString());
            backup.Open(); c.BackupDatabase(backup);
        }
        using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE WatchSelections(WatchId TEXT PRIMARY KEY REFERENCES Monitors(Id),Checked INTEGER NOT NULL CHECK(Checked IN(0,1)));
            INSERT INTO WatchSelections SELECT b.WatchId,COALESCE(json_extract(m.Config,'$.Enabled'),0) FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId;
            PRAGMA user_version=6;
            """;
        cmd.ExecuteNonQuery(); tx.Commit();
    }
    public IReadOnlyList<TaskParticipation> TaskParticipation()
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT b.WatchId,s.Checked,COALESCE(json_extract(m.Config,'$.Enabled'),0) FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId JOIN WatchSelections s ON s.WatchId=b.WatchId";
        using var r = cmd.ExecuteReader(); List<TaskParticipation> result = [];
        while (r.Read()) result.Add(new(r.GetString(0), r.GetInt32(1) == 1, r.GetInt32(2) == 1));
        return result;
    }
    public async Task SetTaskChecksAsync(IReadOnlyCollection<string> ids, bool isChecked, CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            foreach (var id in ids.Distinct())
            {
                token.ThrowIfCancellationRequested(); var config = BoundTask(c, tx, id);
                using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "UPDATE WatchSelections SET Checked=$checked WHERE WatchId=$id";
                cmd.Parameters.AddWithValue("$checked", isChecked ? 1 : 0); cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery();
                if (!isChecked) WriteTaskEnabled(c, tx, config, false);
            }
            StopAutoStartWhenIdle(c, tx); token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
    public async Task SetOnlyTaskCheckedAsync(string id, CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            _ = BoundTask(c, tx, id);
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "SELECT m.Config FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId WHERE b.WatchId<>$id";
            cmd.Parameters.AddWithValue("$id", id);
            List<MonitorConfig> others = []; using (var r = cmd.ExecuteReader()) while (r.Read()) others.Add(DecodeConfig(r.GetString(0)));
            foreach (var config in others) { token.ThrowIfCancellationRequested(); WriteTaskEnabled(c, tx, config, false); }
            cmd.CommandText = "UPDATE WatchSelections SET Checked=CASE WHEN WatchId=$id THEN 1 ELSE 0 END WHERE WatchId IN(SELECT WatchId FROM CaptureBindings)";
            cmd.ExecuteNonQuery(); StopAutoStartWhenIdle(c, tx); token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
    public async Task<int> StartCheckedTasksAsync(CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "SELECT m.Config,s.Checked FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId JOIN WatchSelections s ON s.WatchId=b.WatchId";
            List<(MonitorConfig Config, bool Checked)> tasks = [];
            using (var r = cmd.ExecuteReader()) while (r.Read()) tasks.Add((DecodeConfig(r.GetString(0)), r.GetInt32(1) == 1));
            foreach (var task in tasks) { token.ThrowIfCancellationRequested(); WriteTaskEnabled(c, tx, task.Config, task.Checked); }
            var count = tasks.Count(t => t.Checked);
            cmd.CommandText = "INSERT INTO Settings VALUES('AutoStart',$run) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value"; cmd.Parameters.AddWithValue("$run", count > 0 ? "true" : "false"); cmd.ExecuteNonQuery();
            token.ThrowIfCancellationRequested(); tx.Commit(); return count;
        }
        finally { _writer.Release(); }
    }
    public async Task SetSingleTaskRunningAsync(string id, bool enabled, bool keepOtherRunning, CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); var config = BoundTask(c, tx, id);
            if (enabled && !keepOtherRunning)
            {
                using var read = c.CreateCommand(); read.Transaction = tx; read.CommandText = "SELECT m.Config FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId";
                List<MonitorConfig> current = []; using (var r = read.ExecuteReader()) while (r.Read()) current.Add(DecodeConfig(r.GetString(0)));
                foreach (var task in current.Where(t => t.Id != id && t.Enabled)) WriteTaskEnabled(c, tx, task, false);
            }
            if (enabled)
            {
                using var check = c.CreateCommand(); check.Transaction = tx; check.CommandText = "UPDATE WatchSelections SET Checked=1 WHERE WatchId=$id; INSERT INTO Settings VALUES('AutoStart','true') ON CONFLICT(Key) DO UPDATE SET Value='true'";
                check.Parameters.AddWithValue("$id", id); check.ExecuteNonQuery();
            }
            WriteTaskEnabled(c, tx, config, enabled); StopAutoStartWhenIdle(c, tx); token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
    private static MonitorConfig BoundTask(DbConnection c, DbTransaction tx, string id)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT m.Config FROM Monitors m JOIN CaptureBindings b ON b.WatchId=m.Id WHERE m.Id=$id"; cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() is string json ? DecodeConfig(json) : throw new InvalidOperationException("任务已移除，请刷新列表");
    }
    private static void WriteTaskEnabled(DbConnection c, DbTransaction tx, MonitorConfig config, bool enabled)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "UPDATE Monitors SET Config=$config WHERE Id=$id";
        cmd.Parameters.AddWithValue("$config", ConfigJson(config with { Enabled = enabled })); cmd.Parameters.AddWithValue("$id", config.Id); cmd.ExecuteNonQuery();
        if (!enabled)
        {
            cmd.CommandText = "UPDATE TransferAlerts SET State='Stopped',DeliveredUtc=$now WHERE WatchId=$id AND DeliveredUtc=0 AND State='Active'";
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); cmd.ExecuteNonQuery();
        }
    }
    private static void StopAutoStartWhenIdle(DbConnection c, DbTransaction tx)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "UPDATE Settings SET Value='false' WHERE Key='AutoStart' AND NOT EXISTS(SELECT 1 FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId WHERE json_extract(m.Config,'$.Enabled')=1)";
        cmd.ExecuteNonQuery();
    }
}
