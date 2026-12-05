using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    public IReadOnlyList<StoredBlock> RecentBlocks(string monitorId, int limit = 128)
    {
        monitorId = DataId(monitorId);
        if (limit is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(limit));
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Height,Hash,ParentHash,TimeUtc,AnchorUtc FROM ScannedBlocks WHERE MonitorId=$id ORDER BY Height DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$id", monitorId); cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader(); List<StoredBlock> blocks = [];
        while (r.Read()) blocks.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4)));
        return blocks;
    }

    public async Task RollbackAsync(string monitorId, StoredBlock? ancestor, string expectedTipHash, CancellationToken token)
    {
        monitorId = DataId(monitorId);
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            using var read = c.CreateCommand(); read.Transaction = tx;
            read.CommandText = "SELECT Hash FROM Monitors WHERE Id=$id"; read.Parameters.AddWithValue("$id", monitorId);
            if ((string?)read.ExecuteScalar() != expectedTipHash) throw new InvalidOperationException("扫描进度已改变，拒绝基于过期快照回滚");
            read.CommandText = "SELECT Height FROM Monitors WHERE Id=$id";
            var currentHeight = (long)read.ExecuteScalar()!;
            if (ancestor != null)
            {
                read.CommandText = "SELECT COUNT(*) FROM ScannedBlocks WHERE MonitorId=$id AND Height=$h AND Hash=$hash AND TimeUtc=$time AND AnchorUtc=$anchor";
                read.Parameters.AddWithValue("$h", ancestor.Height); read.Parameters.AddWithValue("$hash", ancestor.Hash);
                read.Parameters.AddWithValue("$time", ancestor.TimeUtc); read.Parameters.AddWithValue("$anchor", ancestor.AnchorUtc);
                if ((long)read.ExecuteScalar()! != 1) throw new InvalidDataException("共同祖先快照无效");
            }
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO ReorgAudit(MonitorId,OldHeight,OldHash,ChangedUtc) SELECT Id,Height,Hash,$now FROM Monitors WHERE Id=$id;
                INSERT INTO OrphanedEvents(ReorgId,OriginalId,EventKey,MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex)
                SELECT (SELECT MAX(Id) FROM ReorgAudit WHERE MonitorId=$id),Id,EventKey,MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex FROM Events WHERE MonitorId=$id AND Height>$height;
                DELETE FROM Events WHERE MonitorId=$id AND Height>$height;
                DELETE FROM ScannedBlocks WHERE MonitorId=$id AND Height>$height;
                UPDATE NotificationHistory SET State='Invalidated' WHERE MonitorId IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$id) AND State='Active' AND CoveredHeight>$height;
                UPDATE RiskEvidence SET State='Invalidated' WHERE MonitorId IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$id) AND State<>'Invalidated' AND CoveredHeight>$height;
                DELETE FROM AnalysisStatus WHERE MonitorId IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$id);
                UPDATE Monitors SET AnchorUtc=0 WHERE Id IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$id);
                INSERT INTO Settings VALUES('CanonicalRevision','1') ON CONFLICT(Key) DO UPDATE SET Value=CAST(Value AS INTEGER)+1;
                UPDATE Monitors SET Height=$restoreHeight,Hash=$hash,TimeUtc=$time,AnchorUtc=$anchor WHERE Id=$id;
                """;
            cmd.Parameters.AddWithValue("$id", monitorId); cmd.Parameters.AddWithValue("$height", ancestor?.Height ?? -1);
            var restore = ancestor;
            if (ancestor != null && currentHeight < ancestor.Height)
            {
                restore = currentHeight < 0 ? null : RecentBlocks(monitorId, 1024).FirstOrDefault(b => b.Height == currentHeight);
            }
            cmd.Parameters.AddWithValue("$restoreHeight", restore?.Height ?? -1);
            cmd.Parameters.AddWithValue("$hash", restore?.Hash ?? ""); cmd.Parameters.AddWithValue("$time", restore?.TimeUtc ?? 0);
            cmd.Parameters.AddWithValue("$anchor", restore?.AnchorUtc ?? 0); cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            token.ThrowIfCancellationRequested(); cmd.ExecuteNonQuery();
            InvalidateTransferAlerts(c, tx, monitorId); tx.Commit();
        }
        finally { _writer.Release(); }
    }

    public async Task<bool> RecordSilenceAsync(MonitorConfig config, ScanPosition snapshot, bool healthy, CancellationToken token)
    {
        if (UsesAddressIndex(config.Id)) return await RecordIndexedSilenceAsync(config, snapshot, healthy, token);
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
                SELECT $watch,'静默观察',$anchor,$deadline,Height,'已验证观察窗内未发现新的正额出账','Active',$now
                FROM Monitors WHERE Id=$id AND Height=$height AND Hash=$hash AND TimeUtc=$coveredTime AND $anchor>COALESCE((SELECT CAST(Value AS INTEGER) FROM Settings WHERE Key='NoticesClearedBeforeUtc'),0)
                  AND NOT EXISTS(SELECT 1 FROM ClearedAlertKeys WHERE WatchId=$watch AND EventKey='notice-history:静默观察:'||$anchor||':'||$deadline)
                ON CONFLICT DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("$id", DataId(config.Id)); cmd.Parameters.AddWithValue("$watch", config.Id); cmd.Parameters.AddWithValue("$anchor", snapshot.AnchorUtc);
            cmd.Parameters.AddWithValue("$deadline", checked(snapshot.AnchorUtc + config.SilenceSeconds * 1000L));
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); cmd.Parameters.AddWithValue("$height", snapshot.Height); cmd.Parameters.AddWithValue("$hash", snapshot.Hash);
            cmd.Parameters.AddWithValue("$coveredTime", snapshot.TimeUtc);
            return cmd.ExecuteNonQuery() == 1;
        }
        finally { _writer.Release(); }
    }

    public IReadOnlyList<NoticeRow> Notices() => NoticePage(long.MaxValue, 100);
    public IReadOnlyList<NoticeRow> NoticePage(long before, int take, CancellationToken token = default)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        using var budget = new QueryBudget(c, token);
        cmd.CommandText = "SELECT Id,MonitorId,Kind,State,Message,CoveredHeight,CreatedUtc,InvalidationReason FROM NotificationHistory WHERE Id<$before ORDER BY Id DESC LIMIT $take";
        cmd.Parameters.AddWithValue("$before", before); cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 501));
        using var r = cmd.ExecuteReader(); List<NoticeRow> rows = [];
        while (r.Read()) rows.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3) == "Active" ? "有效" : "已失效 · " + (r.GetString(7).Length == 0 ? "链回滚" : r.GetString(7)), r.GetString(4), r.GetInt64(5), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6)).ToLocalTime().ToString("MM-dd HH:mm:ss")));
        return rows;
    }
}
