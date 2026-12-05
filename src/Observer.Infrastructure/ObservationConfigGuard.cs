using System.Data.Common;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static bool SameObservation(MonitorConfig a, MonitorConfig b) =>
        a with { Label = b.Label, Endpoint = b.Endpoint, ApiKey = b.ApiKey, SilenceSeconds = b.SilenceSeconds } == b;

    private static bool HasHistory(DbConnection c, DbTransaction? tx, string monitorId)
    {
        using var configCommand = c.CreateCommand(); configCommand.Transaction = tx;
        configCommand.CommandText = "SELECT Config FROM Monitors WHERE Id=$id"; configCommand.Parameters.AddWithValue("$id", monitorId);
        var config = configCommand.ExecuteScalar() is string json ? DecodeConfig(json) : null;
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM Monitors WHERE Id=$id AND Height>=0)
              OR EXISTS(SELECT 1 FROM Events WHERE MonitorId=$id)
              OR EXISTS(SELECT 1 FROM ScannedBlocks WHERE MonitorId=$id)
              OR EXISTS(SELECT 1 FROM OrphanedEvents WHERE MonitorId=$id)
              OR EXISTS(SELECT 1 FROM NotificationHistory WHERE MonitorId=$id)
              OR EXISTS(SELECT 1 FROM RiskEvidence WHERE MonitorId=$id)
              OR EXISTS(SELECT 1 FROM CaptureBindings b JOIN Monitors m ON m.Id=b.CaptureId WHERE b.WatchId=$id AND m.Height>=$start)
              OR EXISTS(SELECT 1 FROM CaptureBindings b JOIN OrphanedEvents o ON o.MonitorId=b.CaptureId WHERE b.WatchId=$id)
              OR EXISTS(SELECT 1 FROM AddressBindings b JOIN AddressScopes s ON s.Id=b.ScopeId WHERE b.WatchId=$id AND s.StartUtc>0)
            """;
        cmd.Parameters.AddWithValue("$id", monitorId); cmd.Parameters.AddWithValue("$start", config?.StartBlock ?? long.MaxValue); return (long)cmd.ExecuteScalar()! != 0;
    }

    public bool CanEditObservation(string monitorId)
    {
        using var c = Open(); return !HasHistory(c, null, monitorId);
    }
}
