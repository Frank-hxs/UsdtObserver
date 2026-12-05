using System.Data.Common;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private const string UnboundScope = "NOT EXISTS(SELECT 1 FROM AddressBindings b WHERE b.ScopeId=AddressScopes.Id) AND NOT EXISTS(SELECT 1 FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId WHERE b.CaptureId=AddressScopes.DataId AND json_extract(m.Config,'$.Address')=AddressScopes.Address)";
    private static void ValidateClearScope(DataClearScope scope)
    {
        if (scope == 0 || (scope & ~DataClearScope.AllResults) != 0) throw new ArgumentOutOfRangeException(nameof(scope));
    }
    private static long SettingNumber(DbConnection c, DbTransaction? tx, string key)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(CAST(Value AS INTEGER),0) FROM Settings WHERE Key=$key";
        cmd.Parameters.AddWithValue("$key", key); return Convert.ToInt64(cmd.ExecuteScalar() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
    }
    private static CleanupPreview ReadCleanupPreview(DbConnection c, DbTransaction? tx, DataClearScope scope)
    {
        long Count(string table, string predicate = "")
        {
            using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "SELECT COUNT(*) FROM " + table + predicate;
            return (long)cmd.ExecuteScalar()!;
        }
        return new(scope, scope.HasFlag(DataClearScope.Tracking) ? Count("FollowLinks") : 0,
            scope.HasFlag(DataClearScope.Tracking) ? Count("CObservations") : 0,
            scope.HasFlag(DataClearScope.Risks) ? Count("RiskEvidence") : 0,
            scope.HasFlag(DataClearScope.Notifications) ? Count("TransferAlerts") : scope.HasFlag(DataClearScope.Tracking) ? Count("TransferAlerts", " WHERE FirstHash<>''") : 0,
            scope.HasFlag(DataClearScope.Observations) ? Count("NotificationHistory") : 0);
    }
    public CleanupPreview PreviewCleanup(DataClearScope scope, CancellationToken token = default)
    {
        ValidateClearScope(scope); using var c = Open(); using var budget = new QueryBudget(c, token);
        using var tx = c.BeginTransaction(); return ReadCleanupPreview(c, tx, scope);
    }
    public CleanupReceipt? LastCleanup()
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT Value FROM Settings WHERE Key='LastCleanup'";
        return cmd.ExecuteScalar() is string json ? System.Text.Json.JsonSerializer.Deserialize<CleanupReceipt>(json) : null;
    }
    /// <summary>Call after stopping and awaiting the engine. Configuration, canonical transfers and root coverage remain intact.</summary>
    public async Task<CleanupPreview> ClearResultsAsync(DataClearScope scope, CancellationToken token = default, string backupPath = "")
    {
        ValidateClearScope(scope); await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var interruption = new QueryBudget(c, token, enforceReadLimit: false);
            using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            var result = ReadCleanupPreview(c, tx, scope);
            cmd.CommandText = "SELECT MAX($now,COALESCE((SELECT MAX(TimeUtc) FROM Monitors),0),COALESCE((SELECT MAX(CoveredUtc) FROM AddressScopes),0))";
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); var cutoff = (long)cmd.ExecuteScalar()!;
            void Execute(string sql) { token.ThrowIfCancellationRequested(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
            void SetCutoff(string key)
            {
                using var write = c.CreateCommand(); write.Transaction = tx;
                write.CommandText = "INSERT INTO Settings VALUES($key,$cutoff) ON CONFLICT(Key) DO UPDATE SET Value=MAX(CAST(Value AS INTEGER),CAST(excluded.Value AS INTEGER))";
                write.Parameters.AddWithValue("$key", key); write.Parameters.AddWithValue("$cutoff", cutoff); write.ExecuteNonQuery();
            }
            if (scope.HasFlag(DataClearScope.Notifications))
                Execute("INSERT OR IGNORE INTO ClearedAlertKeys SELECT WatchId,EventKey FROM TransferAlerts; DELETE FROM TransferAlerts;");
            if (scope.HasFlag(DataClearScope.Tracking))
            {
                SetCutoff("FollowClearedBeforeUtc");
                Execute("DELETE FROM TransferAlerts WHERE FirstHash<>''; DELETE FROM ClearedAlertKeys WHERE EventKey LIKE 'follow:%' OR EventKey LIKE 'cobs:%'; DELETE FROM CObservations; DELETE FROM FollowLinks; UPDATE FollowCursors SET LastEventId=COALESCE((SELECT MAX(Id) FROM Events),0),Limited=0;");
                Execute("DELETE FROM AddressStaging WHERE ScopeId IN(SELECT Id FROM AddressScopes WHERE " + UnboundScope + "); DELETE FROM AddressJobs WHERE ScopeId IN(SELECT Id FROM AddressScopes WHERE " + UnboundScope + "); DELETE FROM AddressWindows WHERE ScopeId IN(SELECT Id FROM AddressScopes WHERE " + UnboundScope + "); DELETE FROM AddressScopes WHERE " + UnboundScope + ";");
            }
            if (scope.HasFlag(DataClearScope.Risks)) { SetCutoff("RiskClearedBeforeUtc"); Execute("DELETE FROM RiskEvidence; DELETE FROM AnalysisStatus;"); }
            if (scope.HasFlag(DataClearScope.Observations)) { SetCutoff("NoticesClearedBeforeUtc"); Execute("DELETE FROM NotificationHistory;"); }
            cmd.CommandText = "INSERT INTO Settings VALUES('LastCleanup',$receipt) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
            cmd.Parameters.AddWithValue("$receipt", System.Text.Json.JsonSerializer.Serialize(new CleanupReceipt(scope, result.Total, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), backupPath)));
            cmd.ExecuteNonQuery();
            token.ThrowIfCancellationRequested(); tx.Commit(); return result;
        }
        catch (DbException ex) when (token.IsCancellationRequested) { throw new OperationCanceledException("清理已取消，请重新核对已提交进度", ex, token); }
        finally { _writer.Release(); }
    }
}
