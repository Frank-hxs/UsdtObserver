using System.Globalization;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    public IReadOnlyDictionary<string, long> UninitializedAddressStarts(string scopeId)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT b.WatchId,m.Config FROM AddressBindings b JOIN Monitors m ON m.Id=b.WatchId WHERE b.ScopeId=$id AND b.StartUtc=0"; cmd.Parameters.AddWithValue("$id", scopeId);
        using var r = cmd.ExecuteReader(); Dictionary<string, long> starts = [];
        while (r.Read()) starts[r.GetString(0)] = DecodeConfig(r.GetString(1)).StartBlock;
        return starts;
    }
    public async Task ScheduleAddressAsync(string scopeId, long nextUtc, CancellationToken token, string? state = null)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE AddressScopes SET NextAttemptUtc=$next,State=COALESCE($state,State) WHERE Id=$id"; cmd.Parameters.AddWithValue("$id", scopeId); cmd.Parameters.AddWithValue("$next", nextUtc); cmd.Parameters.AddWithValue("$state", (object?)state ?? DBNull.Value); cmd.ExecuteNonQuery();
        }
        finally { _writer.Release(); }
    }
    public static string ConnectionStamp(MonitorConfig config) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(config.Endpoint + "|" + config.ApiKey)));
    public string AddressQueryStamp(MonitorConfig config, NodeConnection? snapshot = null)
    {
        var node = snapshot ?? Connection(config.Chain);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ConnectionStamp(config) + $"|{config.Confirmations}|{node?.IndexLagSeconds ?? 30}|{node?.OverlapSeconds ?? 120}|address-v1")));
    }
    private static string ScopeIdentity(string dataId, string address) => "a_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataId + ":" + address)))[..24];
    public async Task<AddressScope> EnsureAddressScopeAsync(IReadOnlyList<MonitorConfig> watches, CancellationToken token)
    {
        if (watches.Count == 0) throw new ArgumentException("观察列表为空");
        var dataId = DataId(watches[0].Id); var address = watches[0].Address; var start = watches.Min(w => w.StartBlock); var id = ScopeIdentity(dataId, address);
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            foreach (var watch in watches)
                if (!SameObservation(StoredConfiguration(watch.Id), watch with { Endpoint = "", ApiKey = "" }) || DataId(watch.Id) != dataId || watch.Address != address)
                    throw new InvalidOperationException("观察配置已改变");
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO AddressScopes(Id,DataId,Address,StartBlock) VALUES($id,$data,$address,$start) ON CONFLICT(Id) DO NOTHING;
                DELETE FROM AddressStaging WHERE ScopeId=$id AND EXISTS(SELECT 1 FROM AddressScopes WHERE Id=$id AND StartBlock>$start);
                DELETE FROM AddressJobs WHERE ScopeId=$id AND EXISTS(SELECT 1 FROM AddressScopes WHERE Id=$id AND StartBlock>$start);
                UPDATE AddressScopes SET StartBlock=$start,StartUtc=0,CoveredUtc=0,State='AwaitingCoverage',NextAttemptUtc=0 WHERE Id=$id AND StartBlock>$start;
                """;
            cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$data", dataId); cmd.Parameters.AddWithValue("$address", address); cmd.Parameters.AddWithValue("$start", start); cmd.ExecuteNonQuery();
            foreach (var watch in watches)
            {
                cmd.Parameters.Clear(); cmd.CommandText = "INSERT INTO AddressBindings(WatchId,ScopeId) VALUES($w,$s) ON CONFLICT(WatchId) DO UPDATE SET ScopeId=excluded.ScopeId,StartUtc=CASE WHEN AddressBindings.ScopeId=excluded.ScopeId THEN AddressBindings.StartUtc ELSE 0 END";
                cmd.Parameters.AddWithValue("$w", watch.Id); cmd.Parameters.AddWithValue("$s", id); cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        finally { _writer.Release(); }
        return AddressScope(id);
    }
    public AddressScope AddressScope(string scopeId)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT Id,DataId,Address,StartBlock,StartUtc,CoveredUtc,BoundaryHeight,BoundaryHash,LastSuccessUtc,LastPageUtc,State,LastError,NextAttemptUtc,ConnectionStamp FROM AddressScopes WHERE Id=$id"; cmd.Parameters.AddWithValue("$id", scopeId);
        using var r = cmd.ExecuteReader(); if (!r.Read()) throw new InvalidOperationException("地址同步任务不存在");
        return new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetString(7), r.GetInt64(8), r.GetInt64(9), r.GetString(10), r.GetString(11), r.GetInt64(12), r.GetString(13));
    }
    public async Task InitializeAddressBoundaryAsync(string scopeId, BlockHeader start, IReadOnlyDictionary<string, long> watchStartTimes, CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "UPDATE AddressScopes SET StartUtc=$time,CoveredUtc=$time-1,BoundaryHeight=$height,BoundaryHash=$hash WHERE Id=$id AND StartUtc=0 AND StartBlock=$height";
            cmd.Parameters.AddWithValue("$id", scopeId); cmd.Parameters.AddWithValue("$time", Math.Max(start.TimeUtc, SessionStartUtc)); cmd.Parameters.AddWithValue("$height", start.Height); cmd.Parameters.AddWithValue("$hash", start.Hash); cmd.ExecuteNonQuery();
            foreach (var pair in watchStartTimes)
            {
                cmd.Parameters.Clear(); cmd.CommandText = "UPDATE AddressBindings SET StartUtc=$time WHERE WatchId=$w AND ScopeId=$s AND StartUtc=0";
                cmd.Parameters.AddWithValue("$time", Math.Max(pair.Value, SessionStartUtc)); cmd.Parameters.AddWithValue("$w", pair.Key); cmd.Parameters.AddWithValue("$s", scopeId); cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        finally { _writer.Release(); }
    }
    internal async Task<AddressScope> RestrictAddressSessionAsync(AddressScope scope, CancellationToken token)
    {
        if (scope.StartUtc == 0 || scope.StartUtc >= SessionStartUtc) return scope;
        await _writer.WaitAsync(token);
        try
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE AddressScopes SET StartUtc=$start,CoveredUtc=$start-1,LastSuccessUtc=0,LastPageUtc=0,
                    BoundaryHeight=-1,BoundaryHash='',NextAttemptUtc=0,State='AwaitingCoverage',LastError='',ConnectionStamp=''
                WHERE Id=$id AND StartUtc>0 AND StartUtc<$start AND CoveredUtc<$start
                """;
            cmd.Parameters.AddWithValue("$start", SessionStartUtc); cmd.Parameters.AddWithValue("$id", scope.Id);
            var reset = cmd.ExecuteNonQuery();
            cmd.CommandText = "UPDATE AddressScopes SET StartUtc=$start WHERE Id=$id AND StartUtc>0 AND StartUtc<$start";
            if (cmd.ExecuteNonQuery() + reset > 0)
            {
                // Discard incomplete paging buffers. Published events and prior coverage certificates are history.
                cmd.CommandText = """
                    DELETE FROM AddressStaging WHERE ScopeId=$id AND EXISTS(SELECT 1 FROM AddressJobs j WHERE j.ScopeId=$id AND j.FromUtc<$start);
                    DELETE FROM AddressJobs WHERE ScopeId=$id AND FromUtc<$start;
                    DELETE FROM RecentAddressScopes WHERE ScopeId=$id AND CoveredUtc<$start;
                    UPDATE AddressBindings SET StartUtc=$start WHERE ScopeId=$id AND StartUtc>0 AND StartUtc<$start;
                    """;
                cmd.ExecuteNonQuery();
            }
            token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
        return AddressScope(scope.Id);
    }
    public AddressWindow? PendingAddressWindow(string scopeId, MonitorConfig config, string? expectedStamp = null)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT FromUtc,ToUtc,BoundaryHeight,BoundaryHash,Fingerprint,PageCount FROM AddressJobs WHERE ScopeId=$id AND ConnectionStamp=$stamp";
        if (SessionStartUtc > 0)
        {
            cmd.CommandText += " AND FromUtc>=$session";
            cmd.Parameters.AddWithValue("$session", SessionStartUtc);
        }
        var stamp = expectedStamp ?? AddressQueryStamp(config);
        cmd.Parameters.AddWithValue("$id", scopeId); cmd.Parameters.AddWithValue("$stamp", stamp); using var r = cmd.ExecuteReader();
        return r.Read() ? new(scopeId, config, r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5), stamp) : null;
    }
    private static void CheckWindowStart(DbConnection db, DbTransaction tx, AddressWindow window)
    {
        using var check = db.CreateCommand(); check.Transaction = tx;
        check.CommandText = "SELECT StartUtc FROM AddressScopes WHERE Id=$id";
        check.Parameters.AddWithValue("$id", window.ScopeId);
        if (check.ExecuteScalar() is not long start || window.FromUtc < start)
            throw new InvalidOperationException("扫描会话已改变，旧分页不能提交");
    }

    public async Task BeginAddressWindowAsync(AddressWindow window, CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            var scope = AddressScope(window.ScopeId);
            var asset = StoredConfiguration(scope.DataId);
            if (window.Config.Confirmations != asset.Confirmations || (window.PolicyStamp.Length > 0 && window.PolicyStamp != AddressQueryStamp(window.Config))) throw new InvalidOperationException("节点查询策略已改变");
            if (window.Config.Id != scope.DataId || window.Config.Address != scope.Address || window.Config.Contract != asset.Contract || window.Config.Chain != asset.Chain || window.Config.Decimals != asset.Decimals || window.FromUtc < Math.Max(scope.StartUtc, SessionStartUtc) || window.ToUtc < window.FromUtc || window.BoundaryHeight < scope.StartBlock)
                throw new InvalidDataException("查询窗与地址、合约或范围不一致");
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            CheckWindowStart(c, tx, window);
            RequireAddressSubscribers(c, tx, window.ScopeId);
            cmd.CommandText = "DELETE FROM AddressStaging WHERE ScopeId=$id; DELETE FROM AddressJobs WHERE ScopeId=$id; INSERT INTO AddressJobs(ScopeId,FromUtc,ToUtc,BoundaryHeight,BoundaryHash,ConnectionStamp) VALUES($id,$from,$to,$h,$hash,$stamp); UPDATE AddressScopes SET State='Paging',LastError='',ConnectionStamp=$stamp WHERE Id=$id;";
            cmd.Parameters.AddWithValue("$id", window.ScopeId); cmd.Parameters.AddWithValue("$from", window.FromUtc); cmd.Parameters.AddWithValue("$to", window.ToUtc); cmd.Parameters.AddWithValue("$h", window.BoundaryHeight); cmd.Parameters.AddWithValue("$hash", window.BoundaryHash); cmd.Parameters.AddWithValue("$stamp", AddressQueryStamp(window.Config));
            token.ThrowIfCancellationRequested(); cmd.ExecuteNonQuery(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
    public async Task<bool> CommitAddressPageAsync(AddressWindow window, AddressHistoryPage page, CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            if ((window.PolicyStamp.Length > 0 && window.PolicyStamp != AddressQueryStamp(window.Config)) || StoredConfiguration(window.Config.Id).Confirmations != window.Config.Confirmations) throw new InvalidOperationException("分页对应的确认策略已改变");
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            RequireAddressSubscribers(c, tx, window.ScopeId);
            cmd.CommandText = "SELECT SeenJson,Fingerprint,PageCount FROM AddressJobs WHERE ScopeId=$id AND FromUtc=$from AND ToUtc=$to AND BoundaryHash=$hash AND ConnectionStamp=$stamp AND EXISTS(SELECT 1 FROM AddressScopes s WHERE s.Id=$id AND s.StartUtc<=$from)";
            cmd.Parameters.AddWithValue("$id", window.ScopeId); cmd.Parameters.AddWithValue("$from", window.FromUtc); cmd.Parameters.AddWithValue("$to", window.ToUtc); cmd.Parameters.AddWithValue("$hash", window.BoundaryHash); cmd.Parameters.AddWithValue("$stamp", AddressQueryStamp(window.Config));
            List<string> seen;
            using (var r = cmd.ExecuteReader())
            {
                if (!r.Read() || (r.IsDBNull(1) ? null : r.GetString(1)) != window.Fingerprint || r.GetInt32(2) != window.PageCount) throw new InvalidOperationException("分页快照已过期");
                seen = JsonSerializer.Deserialize<List<string>>(r.GetString(0))!;
            }
            if (seen.Count >= 5000) throw new InvalidDataException("分页上限已达到，未宣告范围完整");
            if (page.NextFingerprint != null)
            {
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(page.NextFingerprint)));
                if (seen.Contains(digest)) throw new InvalidDataException("分页游标重复，未推进完成检查点");
                seen.Add(digest);
            }
            foreach (var e in page.Events)
            {
                token.ThrowIfCancellationRequested();
                if (e.MonitorId != window.Config.Id || e.Key != $"{window.Config.Id}:{e.TxHash}:{e.Ordinal}" || e.Ordinal < 0 || e.Height < window.Config.StartBlock || e.TimeUtc < window.FromUtc || e.TimeUtc > window.ToUtc || e.Height > window.BoundaryHeight || (e.From != window.Config.Address && e.To != window.Config.Address)) throw new InvalidDataException("核验事件不属于当前地址查询窗");
                using var stage = c.CreateCommand(); stage.Transaction = tx;
                stage.CommandText = "INSERT INTO AddressStaging VALUES($scope,$key,$height,$hash,$tx,$ordinal,$from,$to,$amount,$time,$order) ON CONFLICT(ScopeId,EventKey) DO UPDATE SET EventKey=excluded.EventKey WHERE AddressStaging.Height=excluded.Height AND AddressStaging.BlockHash=excluded.BlockHash AND AddressStaging.TxHash=excluded.TxHash AND AddressStaging.Ordinal=excluded.Ordinal AND AddressStaging.Sender=excluded.Sender AND AddressStaging.Recipient=excluded.Recipient AND AddressStaging.Amount=excluded.Amount AND AddressStaging.TimeUtc=excluded.TimeUtc";
                object[] values = [window.ScopeId, e.Key, e.Height, e.BlockHash, e.TxHash, e.Ordinal, e.From, e.To, Amount.Parse(e.RawAmount).ToString(CultureInfo.InvariantCulture), e.TimeUtc, e.TxIndex];
                var names = new[] { "$scope", "$key", "$height", "$hash", "$tx", "$ordinal", "$from", "$to", "$amount", "$time", "$order" };
                for (var i = 0; i < values.Length; i++) stage.Parameters.AddWithValue(names[i], values[i]);
                if (stage.ExecuteNonQuery() != 1) throw new InvalidDataException("同一事件在分页间内容冲突");
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$id", window.ScopeId); cmd.Parameters.AddWithValue("$now", now);
            if (page.NextFingerprint != null)
            {
                cmd.CommandText = "UPDATE AddressJobs SET Fingerprint=$fp,SeenJson=$seen,PageCount=PageCount+1,RowCount=RowCount+$count WHERE ScopeId=$id; UPDATE AddressScopes SET LastPageUtc=$now,State='Paging',LastError='',NextAttemptUtc=0 WHERE Id=$id";
                cmd.Parameters.AddWithValue("$fp", page.NextFingerprint); cmd.Parameters.AddWithValue("$seen", JsonSerializer.Serialize(seen)); cmd.Parameters.AddWithValue("$count", page.SourceRows); cmd.ExecuteNonQuery(); tx.Commit(); return false;
            }
            cmd.CommandText = "SELECT COUNT(*) FROM AddressStaging s JOIN Events e ON e.EventKey=s.EventKey WHERE s.ScopeId=$id AND (s.Height<>e.Height OR s.BlockHash<>e.BlockHash OR s.TxHash<>e.TxHash OR s.Sender<>e.Sender OR s.Recipient<>e.Recipient OR s.Amount<>e.Amount OR s.TimeUtc<>e.TimeUtc)";
            if ((long)cmd.ExecuteScalar()! > 0) throw new InvalidDataException("核验事件与已保存证据冲突，等待重新校验");
            cmd.CommandText = """
                INSERT INTO Events(EventKey,MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex)
                SELECT s.EventKey,$data,s.Height,s.BlockHash,s.TxHash,s.Ordinal,s.Sender,s.Recipient,s.Amount,s.TimeUtc,s.TxIndex FROM AddressStaging s WHERE ScopeId=$id
                ON CONFLICT(EventKey) DO UPDATE SET TxIndex=MAX(Events.TxIndex,excluded.TxIndex);
                INSERT INTO ObservedAddresses SELECT $data,Sender,substr(Sender,-4) FROM AddressStaging WHERE ScopeId=$id ON CONFLICT DO NOTHING;
                INSERT INTO ObservedAddresses SELECT $data,Recipient,substr(Recipient,-4) FROM AddressStaging WHERE ScopeId=$id ON CONFLICT DO NOTHING;
                UPDATE NotificationHistory SET State='Invalidated',InvalidationReason='索引迟到事件'
                WHERE State='Active' AND MonitorId IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$data)
                AND EXISTS(SELECT 1 FROM AddressStaging e JOIN Monitors m ON m.Id=NotificationHistory.MonitorId
                  WHERE e.ScopeId=$id AND e.Sender=json_extract(m.Config,'$.Address') AND e.Amount<>'0' AND e.TimeUtc>NotificationHistory.AnchorUtc AND e.TimeUtc<=NotificationHistory.DeadlineUtc);
                UPDATE AddressScopes SET CoveredUtc=$to,BoundaryHeight=$height,BoundaryHash=$hash,LastSuccessUtc=$now,LastPageUtc=$now,State='Following',LastError='',NextAttemptUtc=0 WHERE Id=$id;
                INSERT INTO AddressWindows(ScopeId,FromUtc,ToUtc,BoundaryHeight,BoundaryHash,CompletedUtc) VALUES($id,$from,$to,$height,$hash,$now);
                DELETE FROM AddressWindows WHERE ScopeId=$id AND Id NOT IN(SELECT Id FROM AddressWindows WHERE ScopeId=$id ORDER BY Id DESC LIMIT 256);
                DELETE FROM AddressJobs WHERE ScopeId=$id; DELETE FROM AddressStaging WHERE ScopeId=$id;
                """;
            cmd.Parameters.AddWithValue("$data", window.Config.Id); cmd.Parameters.AddWithValue("$to", window.ToUtc); cmd.Parameters.AddWithValue("$from", window.FromUtc); cmd.Parameters.AddWithValue("$height", window.BoundaryHeight); cmd.Parameters.AddWithValue("$hash", window.BoundaryHash); cmd.ExecuteNonQuery();
            QueueTransferAlerts(c, tx, window.Config.Id, window.FromUtc, window.ToUtc, now);
            EvaluatePublishedObservationEvidence(c, tx, window.Config.Id, window.Config.Address, window.FromUtc, window.ToUtc, now, token);
            QueueFollowAlerts(c, tx, window.Config.Id, window.FromUtc, window.ToUtc, now);
            tx.Commit(); return true;
        }
        finally { _writer.Release(); }
    }
    public async Task AddressFailureAsync(string scopeId, string error, long retryUtc, CancellationToken token, string stamp = "")
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE AddressScopes SET State='Waiting',LastError=$error,NextAttemptUtc=$retry,ConnectionStamp=$stamp WHERE Id=$id";
            cmd.Parameters.AddWithValue("$id", scopeId); cmd.Parameters.AddWithValue("$error", error); cmd.Parameters.AddWithValue("$retry", retryUtc); cmd.Parameters.AddWithValue("$stamp", stamp); cmd.ExecuteNonQuery();
        }
        finally { _writer.Release(); }
    }
    private ScanPosition? IndexedWatchPosition(string watchId)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT s.DataId,s.CoveredUtc,s.BoundaryHeight,s.BoundaryHash,b.StartUtc FROM AddressBindings b JOIN AddressScopes s ON s.Id=b.ScopeId WHERE b.WatchId=$id"; cmd.Parameters.AddWithValue("$id", watchId);
        string dataId, hash; long covered, height, start;
        using (var r = cmd.ExecuteReader()) { if (!r.Read()) return null; dataId = r.GetString(0); covered = r.GetInt64(1); height = r.GetInt64(2); hash = r.GetString(3); start = r.GetInt64(4); }
        if (start == 0 || covered < Math.Max(start, SessionStartUtc)) return new(height, hash, covered, 0);
        start = Math.Max(start, SessionStartUtc);
        var config = StoredConfiguration(watchId);
        cmd.CommandText = "SELECT TimeUtc FROM Events WHERE MonitorId=$data AND Sender=$address AND Height>=$height AND TimeUtc>=$start AND TimeUtc<=$covered AND Amount<>'0' ORDER BY TimeUtc DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$data", dataId); cmd.Parameters.AddWithValue("$address", config.Address); cmd.Parameters.AddWithValue("$start", start); cmd.Parameters.AddWithValue("$covered", covered); cmd.Parameters.AddWithValue("$height", config.StartBlock);
        var last = cmd.ExecuteScalar(); return new(height, hash, covered, Math.Max(start, last is long time ? time : 0));
    }
    public bool UsesAddressIndex(string watchId)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM AddressBindings WHERE WatchId=$id"; cmd.Parameters.AddWithValue("$id", watchId); return (long)cmd.ExecuteScalar()! != 0;
    }
    public IReadOnlyList<AddressQualityRow> AddressQuality() => AddressQualityPage("", 500);
    public IReadOnlyList<AddressQualityRow> AddressQualityPage(string after, int take, CancellationToken token = default)
    {
        using var c = Open(); using var budget = new QueryBudget(c, token); using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT s.Address,s.State,s.CoveredUtc,s.LastSuccessUtc,COALESCE(j.PageCount,0),s.LastError,s.Id
            FROM (SELECT DISTINCT b.ScopeId FROM AddressBindings b JOIN Monitors m ON m.Id=b.WatchId
                  WHERE b.ScopeId>$after AND json_extract(m.Config,'$.Enabled')=1 ORDER BY b.ScopeId LIMIT $take) p
            JOIN AddressScopes s ON s.Id=p.ScopeId LEFT JOIN AddressJobs j ON j.ScopeId=s.Id ORDER BY p.ScopeId
            """;
        cmd.Parameters.AddWithValue("$after", after); cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 501));
        using var r = cmd.ExecuteReader(); List<AddressQualityRow> rows = [];
        static string Format(long value) => value <= 0 ? "尚未完成" : DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime().ToString("MM-dd HH:mm:ss");
        while (r.Read()) rows.Add(new(r.GetString(0), r.GetString(1) switch { "Following" => "索引窗已完成", "Backfilling" => "历史补齐中", "SourceStale" => "来源数据滞后", "Paging" => "分页未完成", "Waiting" => "等待恢复", _ => "等待覆盖" }, Format(r.GetInt64(2)), Format(r.GetInt64(3)), r.GetInt64(2) <= 0 ? "未知" : $"{Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - r.GetInt64(2)) / 1000)} 秒", r.GetInt32(4), r.GetString(5)) { ScopeId = r.GetString(6) });
        return rows;
    }
}
