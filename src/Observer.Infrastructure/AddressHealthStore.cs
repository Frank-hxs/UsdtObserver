using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private async Task<bool> RecordIndexedSilenceAsync(MonitorConfig config, ScanPosition snapshot, bool healthy, CancellationToken token)
    {
        if (!SilenceRule.IsEligible(snapshot.AnchorUtc, snapshot.TimeUtc, config.SilenceSeconds, healthy)) return false;
        await _writer.WaitAsync(token);
        try
        {
            using (var current = Open()) if (!IsActiveWatch(current, null, config.Id)) return false;
            if (StoredConfiguration(config.Id).SilenceSeconds != config.SilenceSeconds) return false;
            if (Position(config.Id) != snapshot) return false;
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO NotificationHistory(MonitorId,Kind,AnchorUtc,DeadlineUtc,CoveredHeight,Message,State,CreatedUtc)
                SELECT $watch,'索引静默观察',$anchor,$deadline,s.BoundaryHeight,'来源索引观察窗已完成，未见新的正额出账；不代表全链完整性证明','Active',$now
                FROM AddressScopes s JOIN AddressBindings b ON b.ScopeId=s.Id WHERE b.WatchId=$watch
                  AND s.State='Following' AND s.LastError='' AND s.LastSuccessUtc>=$fresh AND s.CoveredUtc=$covered AND s.BoundaryHash=$hash
                  AND $anchor>COALESCE((SELECT CAST(Value AS INTEGER) FROM Settings WHERE Key='NoticesClearedBeforeUtc'),0)
                  AND NOT EXISTS(SELECT 1 FROM ClearedAlertKeys WHERE WatchId=$watch AND EventKey='notice-history:索引静默观察:'||$anchor||':'||$deadline)
                  AND NOT EXISTS(SELECT 1 FROM AddressJobs j WHERE j.ScopeId=s.Id)
                ON CONFLICT DO NOTHING;
                """;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            cmd.Parameters.AddWithValue("$watch", config.Id); cmd.Parameters.AddWithValue("$anchor", snapshot.AnchorUtc); cmd.Parameters.AddWithValue("$deadline", checked(snapshot.AnchorUtc + config.SilenceSeconds * 1000L));
            cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$fresh", now - 120000); cmd.Parameters.AddWithValue("$covered", snapshot.TimeUtc); cmd.Parameters.AddWithValue("$hash", snapshot.Hash);
            return cmd.ExecuteNonQuery() == 1;
        }
        finally { _writer.Release(); }
    }

    public async Task ResetAddressWindowAsync(string scopeId, CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM AddressJobs WHERE ScopeId=$id; DELETE FROM AddressStaging WHERE ScopeId=$id; UPDATE AddressScopes SET State='AwaitingCoverage',NextAttemptUtc=0 WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", scopeId); cmd.ExecuteNonQuery(); tx.Commit();
        }
        finally { _writer.Release(); }
    }

    public async Task InvalidateAddressCaptureAsync(string dataId, CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO ReorgAudit(MonitorId,OldHeight,OldHash,ChangedUtc)
                SELECT $id,COALESCE(MAX(Height),-1),'address-index-reset',$now FROM Events WHERE MonitorId=$id;
                INSERT INTO OrphanedEvents(ReorgId,OriginalId,EventKey,MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex)
                SELECT (SELECT MAX(Id) FROM ReorgAudit WHERE MonitorId=$id),Id,EventKey,MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex FROM Events WHERE MonitorId=$id;
                DELETE FROM Events WHERE MonitorId=$id; DELETE FROM ScannedBlocks WHERE MonitorId=$id;
                DELETE FROM AddressJobs WHERE ScopeId IN(SELECT Id FROM AddressScopes WHERE DataId=$id);
                DELETE FROM AddressStaging WHERE ScopeId IN(SELECT Id FROM AddressScopes WHERE DataId=$id);
                UPDATE AddressScopes SET StartUtc=0,CoveredUtc=0,BoundaryHeight=-1,BoundaryHash='',LastSuccessUtc=0,State='AwaitingCoverage',LastError='确认边界改变，正在重建地址索引覆盖',NextAttemptUtc=0 WHERE DataId=$id;
                DELETE FROM RecentAddressScopes WHERE ScopeId IN(SELECT Id FROM AddressScopes WHERE DataId=$id);
                UPDATE AddressBindings SET StartUtc=0 WHERE ScopeId IN(SELECT Id FROM AddressScopes WHERE DataId=$id);
                UPDATE NotificationHistory SET State='Invalidated',InvalidationReason='确认边界改变' WHERE MonitorId IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$id) AND State='Active';
                UPDATE RiskEvidence SET State='Invalidated' WHERE MonitorId IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$id);
                DELETE FROM AnalysisStatus WHERE MonitorId IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$id);
                UPDATE CObservations SET State='Invalidated' WHERE DataId=$id;
                UPDATE FollowLinks SET State='Invalidated' WHERE ScopeId IN(SELECT Id FROM AddressScopes WHERE DataId=$id);
                DELETE FROM FollowCursors WHERE WatchId IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$id);
                UPDATE Monitors SET Height=-1,Hash='',TimeUtc=0,AnchorUtc=0 WHERE Id=$id;
                INSERT INTO Settings VALUES('CanonicalRevision','1') ON CONFLICT(Key) DO UPDATE SET Value=CAST(Value AS INTEGER)+1;
                """;
            cmd.Parameters.AddWithValue("$id", dataId); cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            token.ThrowIfCancellationRequested(); cmd.ExecuteNonQuery();
            InvalidateTransferAlerts(c, tx, dataId); tx.Commit();
        }
        finally { _writer.Release(); }
    }
}
