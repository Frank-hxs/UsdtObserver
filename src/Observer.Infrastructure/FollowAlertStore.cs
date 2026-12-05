using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private static void QueueFollowAlerts(DbConnection c, DbTransaction tx, string captureId, long fromUtc, long toUtc, long now)
    {
        if (!ReadFollowOptions(c, tx).Enabled) return;
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO TransferAlerts(WatchId,EventKey,Direction,Network,Decimals,Sender,Recipient,Amount,TxHash,TimeUtc,CreatedUtc,State,FirstHash,RootAddress)
            SELECT l.WatchId,'follow:'||e.EventKey,'二层转出',cs.Chain,json_extract(m.Config,'$.Decimals'),e.Sender,e.Recipient,e.Amount,e.TxHash,e.TimeUtc,$now,
                CASE WHEN e.TimeUtc<$old THEN 'Historical' ELSE 'Active' END,l.FirstHash,json_extract(m.Config,'$.Address')
            FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId JOIN Monitors m ON m.Id=l.WatchId
                JOIN WatchNotificationStarts n ON n.WatchId=l.WatchId JOIN CaptureStreams cs ON cs.Id=s.DataId JOIN Events e ON
            """ + " " + AfterFollowSeed + " " + """
            WHERE NOT EXISTS(SELECT 1 FROM ClearedAlertKeys k WHERE k.WatchId=l.WatchId AND k.EventKey='follow:'||e.EventKey) AND s.DataId=$data AND l.State='Valid' AND e.TimeUtc>=MAX($from,n.FromUtc) AND e.TimeUtc<=$to AND
            """ + " " + ActiveFollowParent + " " + """
            GROUP BY l.WatchId,e.EventKey
            ON CONFLICT(WatchId,EventKey) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("$data", captureId); cmd.Parameters.AddWithValue("$from", fromUtc); cmd.Parameters.AddWithValue("$to", toUtc);
        cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$old", now - 600000); cmd.ExecuteNonQuery();
    }
    public async Task QueueCachedFollowAlertsAsync(CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "SELECT DISTINCT s.DataId FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId WHERE l.State='Valid' AND " + ActiveFollowParent;
            List<string> assets = []; using (var r = cmd.ExecuteReader()) while (r.Read()) assets.Add(r.GetString(0));
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var asset in assets) { token.ThrowIfCancellationRequested(); QueueFollowAlerts(c, tx, asset, Math.Max(now - 600000, SessionStartUtc), now, now); }
            token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
}
