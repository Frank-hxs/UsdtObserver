using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private string _followRuntimeError = "";
    private string _observationRuntimeError = "";
    public string FollowRuntimeError => Volatile.Read(ref _followRuntimeError) + " " + Volatile.Read(ref _observationRuntimeError) + " " + Volatile.Read(ref _recentRuntimeError) + " " + ObservationCloseoutRuntimeError;
    internal void SetFollowRuntimeError(string value) => Volatile.Write(ref _followRuntimeError, value);
    internal void SetObservationRuntimeError(string value) => Volatile.Write(ref _observationRuntimeError, value);
    private const string ActiveFollowParent = "EXISTS(SELECT 1 FROM CaptureBindings pb JOIN Monitors pm ON pm.Id=pb.WatchId WHERE pb.WatchId=l.WatchId AND json_extract(pm.Config,'$.Enabled')=1)";
    public FollowOptions FollowSettings()
    {
        using var c = Open(); return ReadFollowOptions(c, null);
    }
    private static FollowOptions ReadFollowOptions(DbConnection c, DbTransaction? tx)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "SELECT Value FROM Settings WHERE Key='FollowOptions'";
        if (cmd.ExecuteScalar() is not string json) return new();
        var options = JsonSerializer.Deserialize<FollowOptions>(json) ?? new();
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("WindowMinutes", out _) && document.RootElement.TryGetProperty("WindowHours", out var hours))
        {
            var legacyHours = hours.GetInt32();
            if (legacyHours is < 1 or > 168) throw new FormatException("旧跟踪小时配置无效，未更改原设置");
            options = options with { WindowMinutes = checked(legacyHours * 60) };
        }
        return ValidateFollowSettings(options);
    }
    public static FollowOptions ValidateFollowSettings(FollowOptions options)
    {
        return options.Validate();
    }
    public async Task SaveFollowSettingsAsync(FollowOptions options, CancellationToken token = default)
    {
        options = ValidateFollowSettings(options); await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO Settings VALUES('FollowOptions',$json) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(options)); cmd.ExecuteNonQuery();
            if (!options.Enabled)
            {
                cmd.CommandText = "UPDATE TransferAlerts SET State='Stopped',DeliveredUtc=$now WHERE FirstHash<>'' AND DeliveredUtc=0 AND State='Active'";
                if (!cmd.Parameters.Contains("$now")) cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
            token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
    /// <summary>Bounded canonical-event discovery. Its cursor and new follow links commit together, so backpressure cannot silently skip a seed.</summary>
    public async Task DiscoverFollowLinksAsync(CancellationToken token, long? clockUtc = null)
    {
        var options = FollowSettings(); if (!options.Enabled) return;
        var watches = Configs().Where(w => w.Enabled && w.Chain == Chain.Tron).ToArray();
        var now = clockUtc ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var watch in watches)
        {
            token.ThrowIfCancellationRequested(); await _writer.WaitAsync(token);
            try
            {
                using var c = Open(); using var tx = c.BeginTransaction();
                if (!IsActiveWatch(c, tx, watch.Id) || !ReadFollowOptions(c, tx).Enabled) continue;
                using var cmd = c.CreateCommand(); cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO FollowCursors(WatchId) VALUES($id) ON CONFLICT DO NOTHING; SELECT LastEventId FROM FollowCursors WHERE WatchId=$id";
                cmd.Parameters.AddWithValue("$id", watch.Id); var cursor = (long)cmd.ExecuteScalar()!;
                cmd.CommandText = "SELECT e.Id,e.EventKey,e.MonitorId,e.Height,e.BlockHash,e.TxHash,e.Ordinal,e.Sender,e.Recipient,e.Amount,e.TimeUtc,e.TxIndex FROM Events e WHERE e.MonitorId=$data AND e.Sender=$address AND e.Id>$cursor AND e.Height>=$start AND e.TimeUtc>=$since AND e.Amount<>'0' AND e.Recipient<>e.Sender ORDER BY e.Id LIMIT 50";
                cmd.Parameters.AddWithValue("$data", DataId(watch.Id)); cmd.Parameters.AddWithValue("$address", watch.Address); cmd.Parameters.AddWithValue("$cursor", cursor);
                cmd.Parameters.AddWithValue("$start", watch.StartBlock); cmd.Parameters.AddWithValue("$since", Math.Max(now - options.WindowMinutes * 60000L, SettingNumber(c, tx, "FollowClearedBeforeUtc") + 1));
                List<(long Id, Transfer Event)> seeds = [];
                using (var r = cmd.ExecuteReader()) while (r.Read()) seeds.Add((r.GetInt64(0), new(r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5), r.GetInt32(6), r.GetString(7), r.GetString(8), r.GetString(9), r.GetInt64(10), r.GetInt32(11))));
                var limited = false;
                foreach (var seed in seeds)
                {
                    token.ThrowIfCancellationRequested();
                    if (!TryEnqueueFollow(c, tx, watch, seed.Event, options, now, false)) { limited = true; break; }
                    cursor = seed.Id;
                }
                cmd.Parameters.Clear(); cmd.CommandText = "UPDATE FollowCursors SET LastEventId=$cursor,Limited=$limited WHERE WatchId=$id";
                cmd.Parameters.AddWithValue("$id", watch.Id); cmd.Parameters.AddWithValue("$cursor", cursor); cmd.Parameters.AddWithValue("$limited", limited ? 1 : 0); cmd.ExecuteNonQuery();
                token.ThrowIfCancellationRequested(); tx.Commit();
            }
            finally { _writer.Release(); }
        }
    }
    public async Task EnsureFollowForAddressAsync(string watchId, string address, CancellationToken token = default)
    {
        TronAddress.ToHex(address);
        var watches = Configs().Where(w => w.Chain == Chain.Tron && (watchId.Length == 0 || w.Id == watchId)).ToArray();
        var found = false;
        foreach (var watch in watches)
        {
            using var c = Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT TxHash FROM Events WHERE MonitorId=$data AND Sender=$a AND Recipient=$b AND Amount<>'0' AND Sender<>Recipient AND Height>=$start ORDER BY TimeUtc DESC,Id DESC LIMIT 1";
            cmd.Parameters.AddWithValue("$data", DataId(watch.Id)); cmd.Parameters.AddWithValue("$a", watch.Address); cmd.Parameters.AddWithValue("$b", address); cmd.Parameters.AddWithValue("$start", watch.StartBlock);
            if (cmd.ExecuteScalar() is not string hash) continue;
            await EnsureFollowForTransferAsync(watch.Id, hash, token, address); found = true;
        }
        if (!found) throw new InvalidOperationException("本地尚无对应 A→B 的已确认正额转出，请等待首跳完成采集，或选择正确的父任务");
    }
    public async Task EnsureFollowForTransferAsync(string watchId, string hash, CancellationToken token = default, string? recipient = null)
    {
        var watch = Configs().FirstOrDefault(w => w.Id == watchId) ?? throw new InvalidOperationException("任务已移除");
        if (watch.Chain != Chain.Tron) throw new InvalidOperationException("当前自动二层跟踪仅支持 TRON");
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            _ = BoundTask(c, tx, watchId);
            var options = ReadFollowOptions(c, tx);
            cmd.CommandText = "SELECT EventKey,Height,BlockHash,Ordinal,Recipient,Amount,TimeUtc,TxIndex FROM Events WHERE MonitorId=$data AND Sender=$a AND TxHash=$hash AND Amount<>'0' AND Recipient<>Sender AND Height>=$start AND ($recipient IS NULL OR Recipient=$recipient) ORDER BY Ordinal LIMIT 1";
            var dataId = DataId(watchId); cmd.Parameters.AddWithValue("$data", dataId); cmd.Parameters.AddWithValue("$a", watch.Address); cmd.Parameters.AddWithValue("$hash", hash);
            cmd.Parameters.AddWithValue("$start", watch.StartBlock); cmd.Parameters.AddWithValue("$recipient", (object?)recipient ?? DBNull.Value);
            Transfer seed;
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException("这不是该任务的有效正额转出，或交易证据已失效");
                seed = new(r.GetString(0), dataId, r.GetInt64(1), r.GetString(2), hash, r.GetInt32(3), watch.Address, r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetInt32(7));
            }
            if (!TryEnqueueFollow(c, tx, watch, seed, options, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), true)) throw new InvalidOperationException("待跟踪线索已达上限，请在二层跟踪设置中调整，或等待现有窗口完成");
            token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
    private static bool TryEnqueueFollow(DbConnection c, DbTransaction tx, MonitorConfig watch, Transfer seed, FollowOptions options, long now, bool priority, bool realtime = false)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM FollowLinks WHERE WatchId=$watch AND FirstKey=$key AND State='Valid'";
        cmd.Parameters.AddWithValue("$watch", watch.Id); cmd.Parameters.AddWithValue("$key", seed.Key);
        cmd.CommandText = "SELECT State FROM FollowLinks WHERE WatchId=$watch AND FirstKey=$key";
        if (cmd.ExecuteScalar() is string stopped && stopped == "Abandoned")
        {
            if (priority && !realtime) throw new InvalidOperationException("该首跳已因B分流整链放弃；新的A→B交易才会建立新跟踪");
            return true; // Discovery must advance its cursor without reviving this historical first hop.
        }
        cmd.CommandText = "SELECT COUNT(*) FROM FollowLinks WHERE WatchId=$watch AND FirstKey=$key AND State='Valid'";
        if ((long)cmd.ExecuteScalar()! > 0)
        {
            if (priority) { cmd.CommandText = "UPDATE FollowLinks SET Priority=(Priority | $priority) WHERE WatchId=$watch AND FirstKey=$key"; cmd.Parameters.AddWithValue("$priority", realtime ? 2 : 1); cmd.ExecuteNonQuery(); }
            return true;
        }
        cmd.CommandText = "SELECT COUNT(*) FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId WHERE l.State='Valid' AND l.UntilUtc>=$retain AND s.CoveredUtc<l.UntilUtc AND " + ActiveFollowParent;
        cmd.Parameters.AddWithValue("$retain", now - 7 * 86400000L);
        if ((long)cmd.ExecuteScalar()! >= options.MaxPending)
        {
            if (!realtime) return false;
            cmd.CommandText = "UPDATE FollowLinks SET State='Deferred' WHERE Id=(SELECT l.Id FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId WHERE l.State='Valid' AND (l.Priority & 1)=0 AND l.FirstUtc<$old AND s.CoveredUtc<l.UntilUtc AND " + ActiveFollowParent + " AND NOT EXISTS(SELECT 1 FROM CObservations o WHERE o.LinkId=l.Id AND o.DeadlineUtc>=$clock AND o.State NOT IN('Invalidated','Diverted','Excluded')) ORDER BY l.FirstUtc,l.Id LIMIT 1)";
            cmd.Parameters.AddWithValue("$old", now - 600000L); cmd.Parameters.AddWithValue("$clock", now);
            if (cmd.ExecuteNonQuery() == 0) return false;
        }
        var scope = ScopeIdentity(seed.MonitorId, seed.To);
        cmd.CommandText = """
            INSERT INTO AddressScopes(Id,DataId,Address,StartBlock,StartUtc,CoveredUtc) VALUES($scope,$data,$b,$height,$time,$time-1) ON CONFLICT(Id) DO NOTHING;
            DELETE FROM AddressJobs WHERE ScopeId=$scope AND EXISTS(SELECT 1 FROM AddressScopes WHERE Id=$scope AND StartBlock>$height);
            DELETE FROM AddressStaging WHERE ScopeId=$scope AND EXISTS(SELECT 1 FROM AddressScopes WHERE Id=$scope AND StartBlock>$height);
            UPDATE AddressScopes SET StartBlock=$height,StartUtc=$time,CoveredUtc=$time-1,BoundaryHeight=-1,BoundaryHash='',LastSuccessUtc=0,State='AwaitingCoverage',NextAttemptUtc=0 WHERE Id=$scope AND StartBlock>$height;
            INSERT INTO FollowLinks(WatchId,FirstKey,ScopeId,FirstHeight,FirstHash,FirstTxIndex,FirstOrdinal,FirstUtc,UntilUtc,FirstAmount,Priority)
            VALUES($watch,$key,$scope,$height,$hash,$index,$ordinal,$time,$until,$amount,$priority)
            ON CONFLICT(WatchId,FirstKey) DO UPDATE SET ScopeId=excluded.ScopeId,FirstHeight=excluded.FirstHeight,FirstHash=excluded.FirstHash,FirstTxIndex=excluded.FirstTxIndex,FirstOrdinal=excluded.FirstOrdinal,FirstUtc=excluded.FirstUtc,UntilUtc=excluded.UntilUtc,FirstAmount=excluded.FirstAmount,State='Valid',Priority=(FollowLinks.Priority | excluded.Priority),AbandonHash='',AbandonAddress='',AbandonedUtc=0;
            """;
        cmd.Parameters.AddWithValue("$scope", scope); cmd.Parameters.AddWithValue("$data", seed.MonitorId); cmd.Parameters.AddWithValue("$b", seed.To); cmd.Parameters.AddWithValue("$height", seed.Height);
        cmd.Parameters.AddWithValue("$time", seed.TimeUtc); cmd.Parameters.AddWithValue("$hash", seed.TxHash); cmd.Parameters.AddWithValue("$index", seed.TxIndex); cmd.Parameters.AddWithValue("$ordinal", seed.Ordinal);
        cmd.Parameters.AddWithValue("$until", checked(seed.TimeUtc + options.WindowMinutes * 60000L)); cmd.Parameters.AddWithValue("$amount", seed.RawAmount); cmd.Parameters.AddWithValue("$priority", realtime ? 2 : priority ? 1 : 0); cmd.ExecuteNonQuery();
        return true;
    }
    public IReadOnlyList<FollowWork> FollowWork(long? clockUtc = null, bool recent = false)
    {
        var options = FollowSettings(); if (!options.Enabled) return [];
        var captures = ReadConfigurations(true).ToDictionary(c => c.Id);
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.Id,s.DataId,s.Address,s.StartBlock,MAX(MAX(l.UntilUtc,{ObservationCoverageEnd})) FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId LEFT JOIN RecentAddressScopes r ON r.ScopeId=s.Id
            WHERE l.State='Valid' AND MAX(l.UntilUtc,{ObservationCoverageEnd})>=$retain AND s.CoveredUtc<MAX(l.UntilUtc,{ObservationCoverageEnd}) AND ($recent=1 OR s.NextAttemptUtc<=$now) AND
            """ + " " + ActiveFollowParent + " " + """
             AND NOT EXISTS(SELECT 1 FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId WHERE b.CaptureId=s.DataId AND json_extract(m.Config,'$.Address')=s.Address AND json_extract(m.Config,'$.Enabled')=1)
            GROUP BY s.Id ORDER BY CASE WHEN $recent=1 THEN COALESCE(r.LastCheckedUtc,0) ELSE 0 END,MAX(l.Priority) DESC,s.NextAttemptUtc,s.LastPageUtc,MIN(l.Id) LIMIT $limit
            """;
        var now = clockUtc ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); cmd.Parameters.AddWithValue("$recent", recent ? 1 : 0); cmd.Parameters.AddWithValue("$retain", now - (recent ? 300000L : 7 * 86400000L)); cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$limit", options.TargetsPerRound);
        using var r = cmd.ExecuteReader(); List<FollowWork> result = [];
        while (r.Read()) result.Add(new(r.GetString(0), captures[r.GetString(1)] with { Address = r.GetString(2), StartBlock = r.GetInt64(3) }, r.GetInt64(4)));
        return result;
    }
}
