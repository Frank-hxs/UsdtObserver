using System.Data.Common;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private const string ObservationCoverageEnd = "COALESCE((SELECT MAX(o.DeadlineUtc) FROM CObservations o WHERE o.LinkId=l.Id AND o.State IN('Pending','AwaitingCoverage','Paused','CoverageGap','OrderUnknown')),0)";
    public async Task EvaluateCObservationsAsync(CancellationToken token, long? clockUtc = null)
    {
        if (!FollowSettings().Enabled) return;
        var now = clockUtc ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            var options = ReadFollowOptions(c, tx); if (!options.Enabled) return;
            using var budget = new QueryBudget(c, token);
            cmd.CommandText = "UPDATE CObservations SET State='Incomplete',CheckedUtc=$now WHERE State IN('Pending','AwaitingCoverage','Paused','CoverageGap','OrderUnknown') AND DeadlineUtc<$expired";
            cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$expired", now - 86400000L); cmd.ExecuteNonQuery();
            var slots = Math.Clamp(options.MaxPending - PendingCObservationCount(c, tx, now), 0, 50);
            cmd.CommandText = """
                INSERT INTO CObservations(WatchId,LinkId,SecondKey,DataId,B,C,SecondHash,Height,TxIndex,Ordinal,StartedUtc,DeadlineUtc,Amount)
                SELECT l.WatchId,l.Id,e.EventKey,s.DataId,e.Sender,e.Recipient,e.TxHash,e.Height,e.TxIndex,e.Ordinal,e.TimeUtc,e.TimeUtc+$duration,e.Amount
                FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId JOIN Events e ON
                """ + " " + AfterFollowSeed + " WHERE l.State='Valid' AND e.Recipient<>'' AND e.TimeUtc>=$discoverySince AND e.TimeUtc+$duration>$now AND " + ActiveFollowParent + """
                 AND NOT EXISTS(SELECT 1 FROM CObservations o WHERE o.WatchId=l.WatchId AND o.SecondKey=e.EventKey AND o.State NOT IN('Invalidated','Abandoned'))
                 AND NOT EXISTS(SELECT 1 FROM FollowLinks newer JOIN AddressScopes ns ON ns.Id=newer.ScopeId
                   WHERE newer.WatchId=l.WatchId AND newer.State='Valid'
                     AND (newer.FirstUtc>l.FirstUtc OR (newer.FirstUtc=l.FirstUtc AND newer.Id>l.Id)) AND
                """ + " " + AfterFollowSeed.Replace("l.", "newer.", StringComparison.Ordinal).Replace("s.", "ns.", StringComparison.Ordinal) + ")" + """
                GROUP BY l.WatchId,e.EventKey ORDER BY CASE WHEN e.TimeUtc>=$recent THEN 0 ELSE 1 END,l.Priority DESC,e.Id,l.Id LIMIT $slots
                ON CONFLICT(WatchId,SecondKey) DO UPDATE SET LinkId=excluded.LinkId,DataId=excluded.DataId,B=excluded.B,C=excluded.C,SecondHash=excluded.SecondHash,
                    Height=excluded.Height,TxIndex=excluded.TxIndex,Ordinal=excluded.Ordinal,StartedUtc=excluded.StartedUtc,DeadlineUtc=excluded.DeadlineUtc,
                    Amount=excluded.Amount,State='Pending',ReasonHash='',ReasonAddress='',CheckedUtc=0;
                """;
            cmd.Parameters.AddWithValue("$duration", options.CObservationMinutes * 60000L);
            cmd.Parameters.AddWithValue("$discoverySince", now - 86400000L - options.CObservationMinutes * 60000L);
            cmd.Parameters.AddWithValue("$recent", now - 300000L); cmd.Parameters.AddWithValue("$slots", slots); cmd.Parameters.AddWithValue("$since", now - 86400000L); cmd.ExecuteNonQuery();
            cmd.CommandText = """
                SELECT o.Id,o.WatchId,o.DataId,o.B,o.C,o.SecondHash,o.Height,o.TxIndex,o.Ordinal,o.StartedUtc,o.DeadlineUtc,o.State
                FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId
                WHERE o.State<>'Invalidated' AND o.DeadlineUtc>=$since AND l.State='Valid' AND
                """ + " " + ActiveFollowParent + " ORDER BY o.CheckedUtc,o.Id LIMIT 100";
            List<Observation> cases = [];
            using (var r = cmd.ExecuteReader()) while (r.Read()) cases.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetInt32(7), r.GetInt32(8), r.GetInt64(9), r.GetInt64(10), r.GetString(11)));
            foreach (var item in cases)
            {
                token.ThrowIfCancellationRequested(); EvaluateObservation(c, tx, item, now);
            }
            token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
    private static int PendingCObservationCount(DbConnection c, DbTransaction? tx, long now)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId WHERE o.State IN('Pending','AwaitingCoverage','Paused','CoverageGap','OrderUnknown') AND o.DeadlineUtc>=$retain AND l.State='Valid' AND " + ActiveFollowParent;
        cmd.Parameters.AddWithValue("$retain", now - 86400000L);
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
    private sealed record Observation(long Id, string WatchId, string DataId, string B, string C, string Hash, long Height, int TxIndex, int Ordinal, long Started, long Deadline, string State);
    private void EvaluateObservation(DbConnection c, DbTransaction tx, Observation item, long now)
    {
        using (var guard = c.CreateCommand())
        {
            guard.Transaction = tx;
            guard.CommandText = "SELECT EXISTS(SELECT 1 FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId WHERE o.Id=$id AND l.State='Valid' AND o.State NOT IN('Abandoned','Invalidated','Incomplete'))";
            guard.Parameters.AddWithValue("$id", item.Id);
            if ((long)guard.ExecuteScalar()! == 0) return;
        }
        if (item.State == "Diverted")
        {
            using var check = c.CreateCommand(); check.Transaction = tx; check.CommandText = "UPDATE CObservations SET CheckedUtc=$now WHERE Id=$id";
            check.Parameters.AddWithValue("$now", now); check.Parameters.AddWithValue("$id", item.Id); check.ExecuteNonQuery(); return;
        }
        var cRunning = item.C.Length > 0;
        if (cRunning && item.State is not ("Quiet" or "CSpent" or "Invalidated")) EnsureAutomaticCScope(c, tx, item);
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$data", item.DataId); cmd.Parameters.AddWithValue("$c", item.C);
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM CObservations o JOIN Events e ON e.EventKey=o.SecondKey WHERE o.Id=$id)";
        cmd.Parameters.AddWithValue("$id", item.Id);
        if ((long)cmd.ExecuteScalar()! == 0) { SetObservationState(c, tx, item, "Invalidated", "", "", now); return; }
        cmd.CommandText = """
            SELECT e.TxHash,e.Recipient,e.Height,e.TxIndex,e.Ordinal,
              CASE WHEN e.Height>$height OR (e.Height=$height AND ((e.TxHash=$hash AND e.Ordinal>$ordinal) OR (e.TxIndex>=0 AND $index>=0 AND (e.TxIndex>$index OR (e.TxIndex=$index AND e.Ordinal>$ordinal))))) THEN 1 ELSE 0 END AS KnownAfter
            FROM Events e WHERE e.MonitorId=$data AND e.Sender=$sender AND e.Recipient<>e.Sender AND e.Amount<>'0'
              AND e.TimeUtc>=$start AND e.TimeUtc<=$end AND e.Height>=$height AND e.Recipient<>$excluded
              AND NOT(e.Height=$height AND ((e.TxHash=$hash AND e.Ordinal<=$ordinal) OR (e.TxIndex>=0 AND $index>=0 AND e.TxIndex<$index)))
            ORDER BY KnownAfter DESC,e.TimeUtc,e.Id LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$height", item.Height); cmd.Parameters.AddWithValue("$hash", item.Hash); cmd.Parameters.AddWithValue("$ordinal", item.Ordinal); cmd.Parameters.AddWithValue("$index", item.TxIndex);
        cmd.Parameters.AddWithValue("$start", item.Started); cmd.Parameters.AddWithValue("$end", item.Deadline);
        cmd.Parameters.AddWithValue("$sender", item.B); cmd.Parameters.AddWithValue("$excluded", item.C);
        (string Hash, string Address, bool Known)? ReadEvidence()
        {
            using var r = cmd.ExecuteReader(); return r.Read() ? (r.GetString(0), r.GetString(1), r.GetInt32(5) == 1) : null;
        }
        var diverted = ReadEvidence();
        if (diverted is { Known: true })
        {
            StopFollowChain(c, tx, item.Id, diverted.Value.Hash, diverted.Value.Address, now);
            SetObservationState(c, tx, item, "Abandoned", diverted.Value.Hash, diverted.Value.Address, now); return;
        }
        if (!cRunning && item.State != "Quiet") { SetObservationState(c, tx, item, "Paused", "", "", now); return; }
        cmd.Parameters["$sender"].Value = item.C; cmd.Parameters["$excluded"].Value = "";
        var spent = ReadEvidence();
        if (spent is { Known: true }) { SetObservationState(c, tx, item, "CSpent", spent.Value.Hash, spent.Value.Address, now); return; }
        if (diverted != null || spent != null) { SetObservationState(c, tx, item, "OrderUnknown", (diverted ?? spent)!.Value.Hash, (diverted ?? spent)!.Value.Address, now); return; }
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM AddressScopes WHERE DataId=$data AND Address=$c AND StartUtc>$start)";
        if ((long)cmd.ExecuteScalar()! == 1) { SetObservationState(c, tx, item, "CoverageGap", "", "", now); return; }
        var asset = StoredConfiguration(item.DataId); var node = Connection(asset.Chain);
        var live = node == null ? asset : asset with { Endpoint = node.Endpoint, ApiKey = node.ApiKey };
        var policy = AddressQueryStamp(live, node);
        var covered = HasVerifiedObservationRange(c, tx, ScopeIdentity(item.DataId, item.B), item.Started, item.Deadline, policy, item.Id)
            && HasVerifiedObservationRange(c, tx, ScopeIdentity(item.DataId, item.C), item.Started, item.Deadline, policy, item.Id);
        SetObservationState(c, tx, item, now < item.Deadline ? "Pending" : covered ? "Quiet" : "AwaitingCoverage", "", "", now);
    }
    private static void SetObservationState(DbConnection c, DbTransaction tx, Observation item, string state, string hash, string address, long now)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "UPDATE CObservations SET State=$state,ReasonHash=$hash,ReasonAddress=$address,CheckedUtc=$now WHERE Id=$id";
        cmd.Parameters.AddWithValue("$state", state); cmd.Parameters.AddWithValue("$hash", hash); cmd.Parameters.AddWithValue("$address", address); cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$id", item.Id); cmd.ExecuteNonQuery();
        if (state == item.State) return;
        cmd.CommandText = "UPDATE TransferAlerts SET State='Invalidated',DeliveredUtc=CASE WHEN DeliveredUtc=0 THEN $now ELSE DeliveredUtc END WHERE EventKey LIKE $prefix AND WatchId=$watch";
        cmd.Parameters.AddWithValue("$prefix", $"cobs:{item.Id}:%"); cmd.Parameters.AddWithValue("$watch", item.WatchId); cmd.ExecuteNonQuery();
        if (state is not ("Quiet" or "Diverted" or "Abandoned" or "CSpent" or "OrderUnknown")) return;
        var label = ObservationStateLabel(state, item.Deadline - item.Started);
        cmd.CommandText = """
            INSERT INTO TransferAlerts(WatchId,EventKey,Direction,Network,Decimals,Sender,Recipient,Amount,TxHash,TimeUtc,CreatedUtc,State,FirstHash,RootAddress,Kind)
            SELECT o.WatchId,$key,$label,cs.Chain,json_extract(m.Config,'$.Decimals'),o.B,o.C,o.Amount,o.SecondHash,$now,$now,
              CASE WHEN $state='Quiet' OR o.DeadlineUtc>=$old THEN 'Active' ELSE 'Historical' END,l.FirstHash,json_extract(m.Config,'$.Address'),'CObservation'
            FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId JOIN Monitors m ON m.Id=o.WatchId JOIN CaptureStreams cs ON cs.Id=o.DataId WHERE o.Id=$id AND NOT EXISTS(SELECT 1 FROM ClearedAlertKeys k WHERE k.WatchId=o.WatchId AND k.EventKey=$key)
            ON CONFLICT(WatchId,EventKey) DO UPDATE SET State=excluded.State;
            """;
        cmd.Parameters.AddWithValue("$key", $"cobs:{item.Id}:{state}"); cmd.Parameters.AddWithValue("$label", label); cmd.Parameters.AddWithValue("$old", now - 600000); cmd.ExecuteNonQuery();
    }
    private static string ObservationStateLabel(string state, long durationMilliseconds = 300000) => state switch
    {
        "Quiet" => $"重点观察 · 已完成 · {Math.Max(1, durationMilliseconds / 60000)}分钟未见C转出",
        "AwaitingCoverage" => "已到期 · 等待B/C窗口核验",
        "Incomplete" => "已结束 · 补查超期，数据不足",
        "Diverted" => "已放弃 · B向其他地址转出",
        "Abandoned" => "已放弃 · B分流，B及全部C停止",
        "Skipped" => "已跳过 · 历史收款已过观察期",
        "CSpent" => "已结束 · C发生转出",
        "OrderUnknown" => "顺序不明 · 暂不能判定",
        "Excluded" => "旧版排除记录 · 等待重新观察",
        "Paused" => "父任务停止 · 观察暂停",
        "Invalidated" => "已失效 · 证据重建中",
        "CoverageGap" => "C起点过晚 · 需补齐收款区块",
        _ => "观察中 · 尚未到期"
    };
}
