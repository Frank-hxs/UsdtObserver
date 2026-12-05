using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void QueueTransferAlerts(DbConnection c, DbTransaction tx, string captureId, long fromUtc, long toUtc, long now)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO TransferAlerts(WatchId,EventKey,Direction,Network,Decimals,Sender,Recipient,Amount,TxHash,TimeUtc,CreatedUtc,State)
            SELECT b.WatchId,e.EventKey,
                CASE WHEN e.Sender=e.Recipient THEN '自转' WHEN e.Sender=json_extract(m.Config,'$.Address') THEN '转出' ELSE '转入' END,
                s.Chain,json_extract(m.Config,'$.Decimals'),e.Sender,e.Recipient,e.Amount,e.TxHash,e.TimeUtc,$now,
                CASE WHEN e.TimeUtc<$old THEN 'Historical' ELSE 'Active' END
            FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId JOIN WatchNotificationStarts n ON n.WatchId=b.WatchId
                JOIN CaptureStreams s ON s.Id=b.CaptureId JOIN Events e ON e.MonitorId=b.CaptureId
            WHERE b.CaptureId=$capture AND json_extract(m.Config,'$.Enabled')=1 AND e.TimeUtc>=MAX($from,n.FromUtc) AND e.TimeUtc<=$to
                AND NOT EXISTS(SELECT 1 FROM ClearedAlertKeys k WHERE k.WatchId=b.WatchId AND k.EventKey=e.EventKey)
                AND e.Height>=json_extract(m.Config,'$.StartBlock') AND (e.Sender=json_extract(m.Config,'$.Address') OR e.Recipient=json_extract(m.Config,'$.Address'))
            ON CONFLICT(WatchId,EventKey) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("$capture", captureId); cmd.Parameters.AddWithValue("$from", fromUtc); cmd.Parameters.AddWithValue("$to", toUtc);
        cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$old", now - 600000); cmd.ExecuteNonQuery();
    }
    private static void InvalidateTransferAlerts(DbConnection c, DbTransaction tx, string captureId)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "UPDATE TransferAlerts SET State='Invalidated' WHERE WatchId IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$id) AND State<>'Invalidated' AND NOT EXISTS(SELECT 1 FROM Events e WHERE e.EventKey=CASE WHEN TransferAlerts.FirstHash<>'' THEN substr(TransferAlerts.EventKey,8) ELSE TransferAlerts.EventKey END)";
        cmd.Parameters.AddWithValue("$id", captureId); cmd.ExecuteNonQuery();
    }
    private static IReadOnlyList<TransferAlert> ReadAlertRows(DbCommand cmd)
    {
        using var r = cmd.ExecuteReader(); List<TransferAlert> rows = [];
        while (r.Read()) rows.Add(new(r.GetInt64(0), r.GetString(1), DecodeConfig(r.GetString(2)).Label, r.GetString(3), (Chain)r.GetInt32(4),
            Amount.Format(r.GetString(5), r.GetInt32(6)), r.GetString(7), r.GetString(8), r.GetString(9),
            DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(10)).ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            r.GetString(11) switch { "Active" => r.GetString(15) == "CObservation" ? "观察结果" : "已确认", "Historical" => "历史补查", "Invalidated" => r.GetString(15) == "CObservation" ? "已失效 · 观察结果已撤销" : "已失效 · 确认边界改变", _ => "任务已停止" }, r.GetInt64(12) == 0, r.GetString(13), r.GetString(14), r.GetString(15)) { TimeUtc = r.GetInt64(10) });
        return rows;
    }
    private const string AlertColumns = "SELECT a.Id,a.WatchId,m.Config,a.Direction,a.Network,a.Amount,a.Decimals,a.Sender,a.Recipient,a.TxHash,a.TimeUtc,a.State,a.ReadUtc,a.FirstHash,a.RootAddress,a.Kind FROM TransferAlerts a JOIN Monitors m ON m.Id=a.WatchId ";
    private const string DeliverableAlert = "a.State='Active' AND a.ReadUtc=0 AND EXISTS(SELECT 1 FROM CaptureBindings b WHERE b.WatchId=a.WatchId)";
    private const string AlertDeliveryOrder = " ORDER BY CASE WHEN a.Kind='CObservation' AND a.EventKey LIKE 'cobs:%:Quiet' THEN 0 WHEN a.Kind='CObservation' THEN 1 ELSE 2 END,a.Id";

    /// <summary>Rechecks an already queued desktop batch without changing delivery or read markers.</summary>
    public IReadOnlyList<TransferAlert> GetDeliverableAlerts(IReadOnlyCollection<long> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count > 200) throw new ArgumentOutOfRangeException(nameof(ids), "一次最多核验 200 条提醒");
        if (ids.Count == 0) return [];
        using var c = Open(); using var cmd = c.CreateCommand();
        var parameters = ids.Distinct().Select((id, index) =>
        {
            var name = "$id" + index.ToString(CultureInfo.InvariantCulture);
            cmd.Parameters.AddWithValue(name, id); return name;
        }).ToArray();
        cmd.CommandText = AlertColumns + "WHERE a.Id IN(" + string.Join(',', parameters) + ") AND " + DeliverableAlert + AlertDeliveryOrder;
        return ReadAlertRows(cmd);
    }
    public IReadOnlyList<TransferAlert> Alerts(bool unreadOnly = false, bool includeHistorical = true) =>
        AlertPage(unreadOnly, includeHistorical, new(long.MaxValue,long.MaxValue), 100);
    public IReadOnlyList<TransferAlert> AlertPage(bool unreadOnly, bool includeHistorical, TransactionCursor before, int take, CancellationToken token = default)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        using var budget = new QueryBudget(c, token);
        cmd.Parameters.AddWithValue("$time", before.TimeUtc); cmd.Parameters.AddWithValue("$id", before.Id);
        cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 501));
        cmd.CommandText = AlertPageSql(unreadOnly, includeHistorical);
        return ReadAlertRows(cmd);
    }

    internal static string AlertPageSql(bool unreadOnly, bool includeHistorical)
    {
        const string keyColumns = "SELECT a.Id,a.TimeUtc FROM TransferAlerts a WHERE ";
        var conditions = " AND (a.TimeUtc<$time OR (a.TimeUtc=$time AND a.Id<$id))" + (unreadOnly ? " AND a.ReadUtc=0" : "");
        const string order = " ORDER BY a.TimeUtc DESC,a.Id DESC LIMIT $take";
        string keys;
        if (includeHistorical && !unreadOnly) keys = keyColumns + "1=1" + conditions + order;
        else
        {
            string[] states = includeHistorical ? ["Active", "Invalidated", "Stopped", "Historical"] : ["Active", "Invalidated", "Stopped"];
            var parts = states.Select(state =>
                "SELECT * FROM(" + keyColumns + "a.State='" + state + "'" + conditions + order + ") state_page");
            keys = "SELECT Id,TimeUtc FROM(" + string.Join(" UNION ALL ", parts) + ") visible_alerts ORDER BY TimeUtc DESC,Id DESC LIMIT $take";
        }
        // Only join monitor configuration and transfer details after choosing this page's keys.
        return AlertColumns + "JOIN (" + keys + ") page_ids ON page_ids.Id=a.Id ORDER BY page_ids.TimeUtc DESC,page_ids.Id DESC";
    }
    public int UnreadAlertCount(bool includeHistorical = true)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM(SELECT 1 FROM TransferAlerts WHERE ReadUtc=0" + (includeHistorical ? "" : " AND State IN('Active','Invalidated','Stopped')") + " LIMIT 1000)";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
    public async Task<IReadOnlyList<TransferAlert>> TakePendingAlertsAsync(CancellationToken token = default)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            cmd.CommandText = "UPDATE TransferAlerts SET DeliveredUtc=$now,State=CASE WHEN State='Active' AND TimeUtc<$old THEN 'Historical' ELSE State END WHERE DeliveredUtc=0 AND (State<>'Active' OR TimeUtc<$old)";
            cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$old", now - 600000); cmd.ExecuteNonQuery();
            cmd.CommandText = AlertColumns + "WHERE a.DeliveredUtc=0 AND " + DeliverableAlert + AlertDeliveryOrder + " LIMIT 20";
            var batch = ReadAlertRows(cmd);
            foreach (var row in batch)
            {
                cmd.CommandText = "UPDATE TransferAlerts SET DeliveredUtc=$now WHERE Id=$id AND DeliveredUtc=0";
                cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$id", row.Id); cmd.ExecuteNonQuery();
            }
            token.ThrowIfCancellationRequested(); tx.Commit(); return batch;
        }
        finally { _writer.Release(); }
    }
    public async Task MarkAlertsReadAsync(long? id = null)
    {
        await _writer.WaitAsync();
        try
        {
            using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE TransferAlerts SET ReadUtc=$now,DeliveredUtc=CASE WHEN DeliveredUtc=0 THEN $now ELSE DeliveredUtc END WHERE ReadUtc=0" + (id != null ? " AND Id=$id" : "");
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); if (id != null) cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery();
        }
        finally { _writer.Release(); }
    }
    public NotificationPreferences NotificationSettings()
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT Value FROM Settings WHERE Key='NotificationPreferences'";
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<NotificationPreferences>(json) ?? new() : new();
    }
    public async Task SaveNotificationSettingsAsync(NotificationPreferences preferences)
    {
        await _writer.WaitAsync();
        try
        {
            using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "INSERT INTO Settings VALUES('NotificationPreferences',$p) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
            cmd.Parameters.AddWithValue("$p", JsonSerializer.Serialize(preferences)); cmd.ExecuteNonQuery();
        }
        finally { _writer.Release(); }
    }
}
