using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static bool IsActiveWatch(DbConnection c, DbTransaction? tx, string watchId)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId WHERE b.WatchId=$id AND json_extract(m.Config,'$.Enabled')=1)";
        cmd.Parameters.AddWithValue("$id", watchId);
        return (long)cmd.ExecuteScalar()! == 1;
    }

    // Detach the subscription; shared events and historical evidence remain available.
    public async Task<bool> RemoveWatchAsync(string watchId, CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "SELECT m.Config FROM Monitors m JOIN CaptureBindings b ON b.WatchId=m.Id WHERE m.Id=$id";
            cmd.Parameters.AddWithValue("$id", watchId);
            if (cmd.ExecuteScalar() is not string json) return false;
            var config = DecodeConfig(json);
            cmd.CommandText = "SELECT ScopeId FROM AddressBindings WHERE WatchId=$id";
            var scopeId = cmd.ExecuteScalar();
            var preserveAutomaticC = scopeId is string id && HasAutomaticCSubscriber(c, tx, id);
            cmd.CommandText = """
                UPDATE Monitors SET Config=$config WHERE Id=$id;
                DELETE FROM AddressBindings WHERE WatchId=$id;
                DELETE FROM CaptureBindings WHERE WatchId=$id;
                UPDATE WatchSelections SET Checked=0 WHERE WatchId=$id;
                UPDATE TransferAlerts SET State='Stopped',DeliveredUtc=$now WHERE WatchId=$id AND DeliveredUtc=0 AND State='Active';
                DELETE FROM AddressStaging WHERE ScopeId=$scope AND $preserve=0 AND NOT EXISTS(SELECT 1 FROM AddressBindings b WHERE b.ScopeId=$scope) AND NOT EXISTS(SELECT 1 FROM FollowLinks l JOIN CaptureBindings fb ON fb.WatchId=l.WatchId WHERE l.ScopeId=$scope AND l.State='Valid');
                DELETE FROM AddressJobs WHERE ScopeId=$scope AND $preserve=0 AND NOT EXISTS(SELECT 1 FROM AddressBindings b WHERE b.ScopeId=$scope) AND NOT EXISTS(SELECT 1 FROM FollowLinks l JOIN CaptureBindings fb ON fb.WatchId=l.WatchId WHERE l.ScopeId=$scope AND l.State='Valid');
                UPDATE AddressScopes SET State='Retired',NextAttemptUtc=0,LastError='' WHERE Id=$scope AND $preserve=0 AND NOT EXISTS(SELECT 1 FROM AddressBindings b WHERE b.ScopeId=$scope) AND NOT EXISTS(SELECT 1 FROM FollowLinks l JOIN CaptureBindings fb ON fb.WatchId=l.WatchId WHERE l.ScopeId=$scope AND l.State='Valid');
                INSERT INTO Settings(Key,Value) SELECT 'AutoStart','false' WHERE NOT EXISTS(SELECT 1 FROM CaptureBindings)
                    ON CONFLICT(Key) DO UPDATE SET Value='false';
                """;
            cmd.Parameters.AddWithValue("$config", ConfigJson(config with { Enabled = false }));
            cmd.Parameters.AddWithValue("$scope", scopeId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$preserve", preserveAutomaticC ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            token.ThrowIfCancellationRequested(); cmd.ExecuteNonQuery(); StopAutoStartWhenIdle(c, tx); tx.Commit(); return true;
        }
        finally { _writer.Release(); }
    }

    private static void RequireAddressSubscribers(DbConnection c, DbTransaction tx, string scopeId)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM AddressBindings a JOIN CaptureBindings b ON b.WatchId=a.WatchId JOIN Monitors m ON m.Id=a.WatchId WHERE a.ScopeId=$id AND json_extract(m.Config,'$.Enabled')=1)";
        cmd.Parameters.AddWithValue("$id", scopeId);
        if ((long)cmd.ExecuteScalar()! == 1) return;
        if (ReadFollowOptions(c, tx).Enabled)
        {
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId WHERE l.ScopeId=$id AND l.State='Valid' AND s.CoveredUtc<MAX(l.UntilUtc," + ObservationCoverageEnd + ") AND l.UntilUtc>=$retain AND " + ActiveFollowParent + ")";
            cmd.Parameters.AddWithValue("$retain", DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds());
            if ((long)cmd.ExecuteScalar()! == 1) return;
        }
        if (HasAutomaticCSubscriber(c, tx, scopeId)) return;
        throw new InvalidOperationException("观察任务已停止或二层跟踪已停用，丢弃旧查询");
    }
}
