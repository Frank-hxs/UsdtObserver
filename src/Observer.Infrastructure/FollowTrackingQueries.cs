using System.Globalization;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    // Unknown same-block order is excluded. These paths show temporal association, never ownership of the same funds.
    private const string AfterFollowSeed = """
        e.MonitorId=s.DataId AND e.Sender=s.Address AND e.Recipient<>e.Sender AND e.Amount<>'0'
        AND e.TimeUtc>=l.FirstUtc AND e.TimeUtc<=l.UntilUtc
        AND (e.Height>l.FirstHeight OR (e.Height=l.FirstHeight AND (
            (e.TxHash=l.FirstHash AND e.Ordinal>l.FirstOrdinal)
            OR (e.TxIndex>=0 AND l.FirstTxIndex>=0 AND (
                e.TxIndex>l.FirstTxIndex OR (e.TxIndex=l.FirstTxIndex AND e.Ordinal>l.FirstOrdinal)
            ))
        )))
        """;
    private static string FollowTime(long utc) => utc <= 0 ? "等待完整覆盖" : DateTimeOffset.FromUnixTimeMilliseconds(utc).ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    public FollowSummary FollowSummary(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var c = Open(); using var cmd = c.CreateCommand();
        using var budget = new QueryBudget(c, token);
        cmd.CommandText = "SELECT COUNT(*),COALESCE(SUM(CASE WHEN l.State='Valid' AND s.CoveredUtc<l.UntilUtc THEN 1 ELSE 0 END),0) FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId";
        int total, pending;
        using (var r = cmd.ExecuteReader()) { r.Read(); total = r.GetInt32(0); pending = r.GetInt32(1); }
        cmd.CommandText = "SELECT COUNT(*) FROM FollowCursors f JOIN CaptureBindings b ON b.WatchId=f.WatchId JOIN Monitors m ON m.Id=b.WatchId WHERE f.Limited=1 AND json_extract(m.Config,'$.Enabled')=1";
        var limited = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        var options = ReadFollowOptions(c, null);
        var cPending = PendingCObservationCount(c, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return new(total, pending, limited, cPending, cPending >= options.MaxPending);
    }
    public IReadOnlyList<FollowTargetRow> FollowTargets(string watchId = "", string address = "", bool outgoingOnly = false, CancellationToken token = default, string firstHash = "", long? linkId = null, long beforeId = long.MaxValue, int take = 100)
    {
        address = address.Trim();
        if (firstHash.Length > 128 || address.Length > 128 || watchId.Length > 128 || (address.Length is > 0 and < 4)) throw new FormatException("请输入至少 4 位的接收地址开头，或粘贴完整 B 地址");
        var options = FollowSettings(); using var c = Open(); using var cmd = c.CreateCommand();
        using var budget = new QueryBudget(c, token);
        cmd.CommandText = """
            SELECT l.Id,l.WatchId,m.Config,s.Address,l.FirstHash,l.FirstAmount,l.FirstUtc,l.UntilUtc,l.State,s.CoveredUtc,s.LastSuccessUtc,s.State,s.LastError,
                EXISTS(SELECT 1 FROM CaptureBindings b WHERE b.WatchId=l.WatchId),EXISTS(SELECT 1 FROM AddressJobs j WHERE j.ScopeId=s.Id),
            """ + "(SELECT COUNT(*) FROM(SELECT 1 FROM Events e WHERE " + AfterFollowSeed + " LIMIT 1000)) AS Outgoing,l.AbandonHash,l.AbandonAddress " + """
            FROM FollowLinks l JOIN AddressScopes s ON s.Id=l.ScopeId JOIN Monitors m ON m.Id=l.WatchId
            WHERE ($watch='' OR l.WatchId=$watch) AND ($firstHash='' OR l.FirstHash=$firstHash) AND ($address='' OR (s.Address>=$address AND s.Address<$end))
            """ + (linkId.HasValue ? " AND l.Id=$linkId" : "") + (outgoingOnly ? " AND EXISTS(SELECT 1 FROM Events e WHERE " + AfterFollowSeed + ")" : "") + " AND l.Id<$before ORDER BY l.Id DESC LIMIT $take";
        cmd.Parameters.AddWithValue("$before", beforeId); cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 101));
        if (linkId.HasValue) cmd.Parameters.AddWithValue("$linkId", linkId.Value);
        cmd.Parameters.AddWithValue("$firstHash", firstHash); cmd.Parameters.AddWithValue("$watch", watchId); cmd.Parameters.AddWithValue("$address", address); cmd.Parameters.AddWithValue("$end", address + '\uFFFF');
        using var r = cmd.ExecuteReader(); List<FollowTargetRow> rows = [];
        while (r.Read())
        {
            token.ThrowIfCancellationRequested(); var config = DecodeConfig(r.GetString(2)); var coverage = r.GetInt64(9); var outgoing = r.GetInt32(15);
            var state = r.GetString(8) == "Abandoned" ? "已放弃 · B分流，整链停止" : r.GetString(8) == "Deferred" ? "已让位近期任务 · 可手动恢复" : r.GetString(8) != "Valid" ? "已失效 · 等待重建" : r.GetInt32(13) == 0 ? "任务已删除" : !config.Enabled ? "父任务已暂停" : !options.Enabled ? "二层跟踪已关闭"
                : coverage >= r.GetInt64(7) && r.GetInt64(10) > 0 ? (outgoing > 0 ? "窗口完成 · 有后续转出" : "窗口完成 · 未见后续转出")
                : r.GetInt64(7) < DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds() ? "超出补查保留期 · 未完成"
                : outgoing > 0 ? "已发现后续转出 · 继续跟踪" : r.GetString(12).Length > 0 ? "异常退避 · 尚未完成" : r.GetInt32(14) == 1 ? "分页补查中" : r.GetInt64(10) == 0 ? "排队 · 等待首次完整查询" : "跟踪中 · 当前覆盖内未见转出";
            rows.Add(new(r.GetInt64(0), config.Id, config.Label, config.Address, r.GetString(3), r.GetString(4), Amount.Format(r.GetString(5), config.Decimals),
                FollowTime(r.GetInt64(6)), FollowTime(r.GetInt64(7)), state, FollowTime(coverage), outgoing, r.GetString(8) == "Abandoned" ? $"B分流交易：{r.GetString(16)}；去向：{r.GetString(17)}" : r.GetString(12)));
        }
        return rows;
    }
    public IReadOnlyList<FollowPathRow> FollowPaths(long linkId, CancellationToken token = default, long? observationId = null, TransactionCursor? after = null, int take = 100)
    {
        var options = FollowSettings(); using var c = Open(); using var budget = new QueryBudget(c, token); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT m.Config,s.Address,l.FirstHash,l.FirstAmount,l.FirstUtc,e.Recipient,e.TxHash,e.Amount,e.TimeUtc,o.State,o.DeadlineUtc,o.ReasonHash,o.ReasonAddress," + "(" + ActiveFollowParent + "),e.Height,cs.CoveredUtc,cs.LastError,o.Id,s.Id,cs.Id,s.DataId,l.State,l.AbandonHash,l.AbandonAddress,e.Id FROM FollowLinks l JOIN Monitors m ON m.Id=l.WatchId JOIN AddressScopes s ON s.Id=l.ScopeId JOIN Events e ON " + AfterFollowSeed + " LEFT JOIN CObservations o ON o.WatchId=l.WatchId AND o.SecondKey=e.EventKey LEFT JOIN AddressScopes cs ON cs.DataId=s.DataId AND cs.Address=e.Recipient WHERE l.Id=$id AND l.State IN('Valid','Abandoned') " + (observationId.HasValue ? " AND o.Id=$observation AND o.LinkId=l.Id " : "") + (after == null ? "" : " AND (e.TimeUtc>$time OR (e.TimeUtc=$time AND e.Id>$event))") + " ORDER BY e.TimeUtc,e.Id LIMIT $take";
        cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 101));
        if (after != null) { cmd.Parameters.AddWithValue("$time", after.TimeUtc); cmd.Parameters.AddWithValue("$event", after.Id); }
        if (observationId.HasValue) cmd.Parameters.AddWithValue("$observation", observationId.Value);
        cmd.Parameters.AddWithValue("$id", linkId);
        List<(FollowPathRow Row, long Id, long Started, long Deadline, string State, string Data, string BScope, string CScope)> saved = [];
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var r = cmd.ExecuteReader()) while (r.Read())
        {
            token.ThrowIfCancellationRequested(); var config = DecodeConfig(r.GetString(0));
            var started = r.GetInt64(8); var deadline = r.IsDBNull(10) ? started + options.CObservationMinutes * 60000L : r.GetInt64(10);
            var state = r.IsDBNull(9) ? "" : r.GetString(9);
            if (r.GetString(21) == "Abandoned") state = "Abandoned";
            else if (state.Length == 0 && deadline <= now) state = "Skipped";
            if (state == "Pending" && now >= deadline) state = "AwaitingCoverage";
            var label = state.Length == 0 ? !options.Enabled ? "二层跟踪已关闭" : r.GetInt32(13) == 0 ? "父任务已暂停或删除" : "等待自动建立观察" : ObservationStateLabel(state, deadline - started);
            FollowPathRow row = new(config.Address, r.GetString(1), r.GetString(5), r.GetString(2), r.GetString(6), FollowTime(r.GetInt64(4)), FollowTime(started), Amount.Format(r.GetString(3), config.Decimals), Amount.Format(r.GetString(7), config.Decimals),
                label, FollowTime(deadline), state == "Abandoned" ? r.GetString(22) : r.IsDBNull(11) ? "" : r.GetString(11), state == "Abandoned" ? r.GetString(23) : r.IsDBNull(12) ? "" : r.GetString(12), r.GetInt64(14)) { SecondUtc = started, EventId = r.GetInt64(24) };
            saved.Add((row, r.IsDBNull(17) ? 0 : r.GetInt64(17), started, deadline, state, r.GetString(20), r.GetString(18), r.IsDBNull(19) ? "" : r.GetString(19)));
        }
        List<FollowPathRow> rows = []; Dictionary<string, string> policies = [];
        foreach (var item in saved)
        {
            token.ThrowIfCancellationRequested();
            if (!policies.TryGetValue(item.Data, out var policy))
            {
                var asset = StoredConfiguration(item.Data); var node = Connection(asset.Chain);
                policy = AddressQueryStamp(node == null ? asset : asset with { Endpoint = node.Endpoint, ApiKey = node.ApiKey }, node); policies[item.Data] = policy;
            }
            var b = ObservationRangeProgress(c, item.BScope, item.Started, item.Deadline, policy, item.Id);
            var target = ObservationRangeProgress(c, item.CScope, item.Started, item.Deadline, policy, item.Id);
            var missing = string.Join("、", new[] { b.Complete ? "" : "B", target.Complete ? "" : "C" }.Where(s => s.Length > 0));
            var window = $"固定窗口 {FollowTime(item.Started)} → {FollowTime(item.Deadline)}";
            var progress = item.State == "Incomplete" ? $"本条已结束，补查超期且数据不足，不能判断未转出；{window}。"
                : item.State is "Abandoned" or "Skipped" ? $"本条不再查询；{window}；{item.Row.Observation}。"
                : item.State is "Quiet" or "Diverted" or "CSpent" ? $"本条已结束；{window}；后续活动不延长窗口。"
                : now >= item.Deadline ? $"已到期；{window}；" + (missing.Length > 0 ? $"待{missing}完整核验，正在收尾补查；不能据此判断未转出。" : "B/C窗口已核验，等待生成完成结果。")
                : $"剩余 {Math.Max(0, (item.Deadline - now + 999) / 1000)} 秒；{window}；到期后核验完整再结束提醒。";
            rows.Add(item.Row with { CCoverage = target.Coverage, CError = target.Error, BCoverage = b.Coverage, BError = b.Error, Progress = progress });
        }
        return rows;
    }
}
