using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    public RecentAddressState RecentAddress(string scopeId)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT ScopeId,FromUtc,CoveredUtc,BoundaryHeight,BoundaryHash,LastCheckedUtc,LastCompleteUtc,State,Error,NextAttemptUtc,ConnectionStamp FROM RecentAddressScopes WHERE ScopeId=$id";
        cmd.Parameters.AddWithValue("$id", scopeId); using var r = cmd.ExecuteReader();
        return r.Read() ? ReadRecentAddress(r) : new(scopeId, 0, 0, -1, "", 0, 0, "AwaitingRecent", "", 0, "");
    }
    private static RecentAddressState ReadRecentAddress(DbDataReader r) => new(r.GetString(0), r.GetInt64(1), r.GetInt64(2),
        r.GetInt64(3), r.GetString(4), r.GetInt64(5), r.GetInt64(6), r.GetString(7), r.GetString(8), r.GetInt64(9), r.GetString(10));

    /// <summary>Publishes verified positive evidence from the newest page. Only a page without a next cursor proves this recent range complete.</summary>
    public Task CommitRecentPageAsync(AddressWindow window, AddressHistoryPage page, CancellationToken token) =>
        CommitVerifiedAddressPageAsync(window, page, null, token);

    public Task CommitObservationPageAsync(long observationId, AddressWindow window, AddressHistoryPage page, CancellationToken token) =>
        CommitVerifiedAddressPageAsync(window, page, observationId, token);

    private async Task CommitVerifiedAddressPageAsync(AddressWindow window, AddressHistoryPage page, long? observationId, CancellationToken token)
    {
        if (observationId == null && window.OutgoingOnly) throw new InvalidDataException("出账专用查询不能签发全量近期覆盖");
        if (!window.NewestFirst || window.Fingerprint != null || window.PageCount != 0)
            throw new InvalidDataException("近期通道只接受倒序首屏，不能复用历史分页游标");
        if (page.SourceRows is < 0 or > 50 || page.NextFingerprint is { Length: > 4096 } || (page.SourceRows == 0 && page.NextFingerprint != null))
            throw new InvalidDataException("近期首屏响应范围或游标异常");
        await _writer.WaitAsync(token);
        try
        {
            var scope = AddressScope(window.ScopeId);
            var asset = StoredConfiguration(scope.DataId);
            var node = Connection(asset.Chain) ?? throw new InvalidOperationException("统一节点设置已移除");
            var current = asset with { Address = scope.Address, StartBlock = scope.StartBlock, Endpoint = node.Endpoint, ApiKey = node.ApiKey };
            var expectedStamp = AddressQueryStamp(current, node);
            if (window.PolicyStamp.Length == 0 || window.PolicyStamp != expectedStamp || window.Config.Confirmations != asset.Confirmations)
                throw new InvalidOperationException("近期查询对应的节点或确认策略已改变");
            if (window.Config.Id != scope.DataId || window.Config.Address != scope.Address || window.Config.StartBlock != scope.StartBlock ||
                window.Config.Contract != asset.Contract || window.Config.Chain != asset.Chain || window.Config.Decimals != asset.Decimals ||
                scope.StartUtc <= 0 || window.FromUtc < Math.Max(scope.StartUtc, SessionStartUtc) || window.ToUtc < window.FromUtc || window.BoundaryHeight < scope.StartBlock)
                throw new InvalidDataException("近期查询窗与地址、资产或起点不一致");

            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            CheckWindowStart(c, tx, window);
            if (window.Revision != SettingNumber(c, tx, "CanonicalRevision"))
                throw new InvalidOperationException("确认数据版本已改变，丢弃旧近期查询");
            if (observationId is { } id)
            {
                if (!IsObservationProbeActive(c, tx, id, scope.Id, window.FromUtc, window.ToUtc))
                    throw new InvalidOperationException("观察已结束、暂停或查询窗口已失去资格");
            }
            else RequireAddressSubscribers(c, tx, window.ScopeId);
            cmd.CommandText = "SELECT ScopeId,FromUtc,CoveredUtc,BoundaryHeight,BoundaryHash,LastCheckedUtc,LastCompleteUtc,State,Error,NextAttemptUtc,ConnectionStamp FROM RecentAddressScopes WHERE ScopeId=$id";
            cmd.Parameters.AddWithValue("$id", window.ScopeId);
            RecentAddressState? previous;
            using (var r = cmd.ExecuteReader()) previous = r.Read() ? ReadRecentAddress(r) : null;
            if (observationId == null && previous is { LastCheckedUtc: > 0 } && previous.ConnectionStamp == expectedStamp && previous.BoundaryHeight > window.BoundaryHeight)
                throw new InvalidDataException("近期来源确认边界落后于已核验边界");

            using var insert = c.CreateCommand(); insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO Events(EventKey,MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex)
                VALUES($key,$data,$height,$hash,$tx,$ordinal,$from,$to,$amount,$time,$index)
                ON CONFLICT(EventKey) DO UPDATE SET TxIndex=MAX(Events.TxIndex,excluded.TxIndex)
                WHERE Events.MonitorId=excluded.MonitorId AND Events.Height=excluded.Height AND Events.BlockHash=excluded.BlockHash
                  AND Events.TxHash=excluded.TxHash AND Events.Ordinal=excluded.Ordinal AND Events.Sender=excluded.Sender
                  AND Events.Recipient=excluded.Recipient AND Events.Amount=excluded.Amount AND Events.TimeUtc=excluded.TimeUtc;
                """;
            foreach (var name in new[] { "$key", "$data", "$height", "$hash", "$tx", "$ordinal", "$from", "$to", "$amount", "$time", "$index" }) insert.Parameters.AddWithValue(name, "");
            insert.Prepare();
            using var staging = c.CreateCommand(); staging.Transaction = tx;
            staging.CommandText = """
                SELECT EXISTS(SELECT 1 FROM AddressStaging s JOIN AddressScopes a ON a.Id=s.ScopeId
                  WHERE s.EventKey=$key AND a.DataId=$data AND
                    (s.Height<>$height OR s.BlockHash<>$hash OR s.TxHash<>$tx OR s.Ordinal<>$ordinal
                     OR s.Sender<>$from OR s.Recipient<>$to OR s.Amount<>$amount OR s.TimeUtc<>$time));
                """;
            foreach (var name in new[] { "$key", "$data", "$height", "$hash", "$tx", "$ordinal", "$from", "$to", "$amount", "$time" }) staging.Parameters.AddWithValue(name, "");
            staging.Prepare();
            foreach (var e in page.Events)
            {
                token.ThrowIfCancellationRequested();
                if (e.MonitorId != window.Config.Id || e.Key != $"{window.Config.Id}:{e.TxHash}:{e.Ordinal}" || e.Ordinal < 0 || e.TxIndex < -1 ||
                    e.Height < scope.StartBlock || e.Height > window.BoundaryHeight || e.TimeUtc < window.FromUtc || e.TimeUtc > window.ToUtc ||
                    (e.From != scope.Address && e.To != scope.Address) || (window.OutgoingOnly && e.From != scope.Address))
                    throw new InvalidDataException("核验事件不属于近期地址查询窗");
                object[] values = [e.Key, scope.DataId, e.Height, e.BlockHash, e.TxHash, e.Ordinal, e.From, e.To,
                    Amount.Parse(e.RawAmount).ToString(CultureInfo.InvariantCulture), e.TimeUtc, e.TxIndex];
                for (var i = 0; i < values.Length; i++) insert.Parameters[i].Value = values[i];
                for (var i = 0; i < staging.Parameters.Count; i++) staging.Parameters[i].Value = values[i];
                if ((long)staging.ExecuteScalar()! != 0) throw new InvalidDataException("近期事件与历史分页暂存证据冲突");
                if (insert.ExecuteNonQuery() != 1) throw new InvalidDataException("近期核验事件与已保存证据冲突");
                using var address = c.CreateCommand(); address.Transaction = tx;
                address.CommandText = "INSERT INTO ObservedAddresses VALUES($data,$from,substr($from,-4)) ON CONFLICT DO NOTHING; INSERT INTO ObservedAddresses VALUES($data,$to,substr($to,-4)) ON CONFLICT DO NOTHING;";
                address.Parameters.AddWithValue("$data", scope.DataId); address.Parameters.AddWithValue("$from", e.From); address.Parameters.AddWithValue("$to", e.To); address.ExecuteNonQuery();
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var complete = page.NextFingerprint == null && window.SourceFresh;
            var state = !window.SourceFresh ? "SourceStale" : complete ? "Complete" : "Partial";
            var error = window.SourceFresh ? "" : "来源链头滞后，不能证明近期完整覆盖";
            var samePolicy = previous?.ConnectionStamp == expectedStamp;
            var from = samePolicy ? previous!.FromUtc : 0; var to = samePolicy ? previous!.CoveredUtc : 0;
            var lastComplete = samePolicy ? previous!.LastCompleteUtc : 0;
            if (complete)
            {
                var overlapping = previous is { LastCompleteUtc: > 0 } && previous.ConnectionStamp == expectedStamp &&
                    previous.FromUtc <= window.ToUtc + 1 && window.FromUtc <= previous.CoveredUtc + 1;
                from = overlapping ? Math.Min(previous!.FromUtc, window.FromUtc) : window.FromUtc;
                to = overlapping ? Math.Max(previous!.CoveredUtc, window.ToUtc) : window.ToUtc;
                lastComplete = now;
            }
            if (observationId is { } caseId)
            {
                cmd.CommandText = """
                    INSERT INTO CObservationCoverage(ObservationId,ScopeId,FromUtc,CoveredUtc,BoundaryHeight,BoundaryHash,PolicyStamp,Revision,State,LastCheckedUtc,NextAttemptUtc,Error)
                    VALUES($case,$id,$from,$to,$height,$hash,$stamp,$revision,$state,$now,0,$error)
                    ON CONFLICT(ObservationId,ScopeId) DO UPDATE SET FromUtc=excluded.FromUtc,CoveredUtc=excluded.CoveredUtc,
                      BoundaryHeight=excluded.BoundaryHeight,BoundaryHash=excluded.BoundaryHash,PolicyStamp=excluded.PolicyStamp,
                      Revision=excluded.Revision,State=excluded.State,LastCheckedUtc=excluded.LastCheckedUtc,NextAttemptUtc=0,Error=excluded.Error;
                    """;
                cmd.Parameters.AddWithValue("$case", caseId); cmd.Parameters.AddWithValue("$revision", window.Revision);
                from = window.FromUtc; to = complete ? window.ToUtc : 0;
            }
            else cmd.CommandText = """
                INSERT INTO RecentAddressScopes(ScopeId,FromUtc,CoveredUtc,BoundaryHeight,BoundaryHash,LastCheckedUtc,LastCompleteUtc,State,Error,NextAttemptUtc,ConnectionStamp)
                VALUES($id,$from,$to,$height,$hash,$now,$complete,$state,$error,0,$stamp)
                ON CONFLICT(ScopeId) DO UPDATE SET FromUtc=excluded.FromUtc,CoveredUtc=excluded.CoveredUtc,
                    BoundaryHeight=excluded.BoundaryHeight,BoundaryHash=excluded.BoundaryHash,LastCheckedUtc=excluded.LastCheckedUtc,
                    LastCompleteUtc=excluded.LastCompleteUtc,State=excluded.State,Error=excluded.Error,NextAttemptUtc=0,ConnectionStamp=excluded.ConnectionStamp;
                """;
            cmd.CommandText += """
                UPDATE NotificationHistory SET State='Invalidated',InvalidationReason='近期索引迟到事件'
                WHERE State='Active' AND MonitorId IN(SELECT WatchId FROM CaptureBindings WHERE CaptureId=$data)
                  AND EXISTS(SELECT 1 FROM Events e JOIN Monitors m ON m.Id=NotificationHistory.MonitorId
                    WHERE e.MonitorId=$data AND e.TimeUtc>=$windowFrom AND e.TimeUtc<=$windowTo
                      AND e.Sender=json_extract(m.Config,'$.Address') AND e.Amount<>'0'
                      AND e.TimeUtc>NotificationHistory.AnchorUtc AND e.TimeUtc<=NotificationHistory.DeadlineUtc);
                """;
            cmd.Parameters.AddWithValue("$from", from); cmd.Parameters.AddWithValue("$to", to);
            cmd.Parameters.AddWithValue("$height", window.BoundaryHeight); cmd.Parameters.AddWithValue("$hash", window.BoundaryHash);
            cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$complete", lastComplete);
            cmd.Parameters.AddWithValue("$state", state); cmd.Parameters.AddWithValue("$error", error); cmd.Parameters.AddWithValue("$stamp", expectedStamp);
            cmd.Parameters.AddWithValue("$data", scope.DataId); cmd.Parameters.AddWithValue("$windowFrom", window.FromUtc); cmd.Parameters.AddWithValue("$windowTo", window.ToUtc); cmd.ExecuteNonQuery();
            QueueTransferAlerts(c, tx, scope.DataId, window.FromUtc, window.ToUtc, now);
            EvaluatePublishedObservationEvidence(c, tx, scope.DataId, scope.Address, window.FromUtc, window.ToUtc, now, token);
            QueueFollowAlerts(c, tx, scope.DataId, window.FromUtc, window.ToUtc, now);
            token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }

    public async Task ScheduleRecentAddressAsync(string scopeId, long nextUtc, CancellationToken token,
        string? state = null, string error = "", string stamp = "")
    {
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO RecentAddressScopes(ScopeId,NextAttemptUtc,State,Error,ConnectionStamp)
                SELECT $id,$next,COALESCE($state,'AwaitingRecent'),$error,$stamp FROM AddressScopes WHERE Id=$id
                ON CONFLICT(ScopeId) DO UPDATE SET NextAttemptUtc=excluded.NextAttemptUtc,
                    State=COALESCE($state,RecentAddressScopes.State),
                    Error=CASE WHEN $state IS NULL AND $error='' THEN RecentAddressScopes.Error ELSE excluded.Error END,
                    FromUtc=CASE WHEN $stamp<>'' AND RecentAddressScopes.ConnectionStamp<>$stamp THEN 0 ELSE RecentAddressScopes.FromUtc END,
                    CoveredUtc=CASE WHEN $stamp<>'' AND RecentAddressScopes.ConnectionStamp<>$stamp THEN 0 ELSE RecentAddressScopes.CoveredUtc END,
                    LastCompleteUtc=CASE WHEN $stamp<>'' AND RecentAddressScopes.ConnectionStamp<>$stamp THEN 0 ELSE RecentAddressScopes.LastCompleteUtc END,
                    ConnectionStamp=CASE WHEN $stamp='' THEN RecentAddressScopes.ConnectionStamp ELSE $stamp END;
                """;
            cmd.Parameters.AddWithValue("$id", scopeId); cmd.Parameters.AddWithValue("$next", nextUtc);
            cmd.Parameters.AddWithValue("$state", (object?)state ?? DBNull.Value); cmd.Parameters.AddWithValue("$error", error); cmd.Parameters.AddWithValue("$stamp", stamp);
            token.ThrowIfCancellationRequested(); cmd.ExecuteNonQuery(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
}
