using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    // SQL fragments passed here are fixed parameter names or column references supplied by the caller.
    private static string VerifiedRangeExists(string scopeId, string from, string until, string policy, string observationId) => $"""
        EXISTS(SELECT 1 FROM AddressScopes s WHERE s.Id={scopeId} AND s.StartUtc>0 AND s.StartUtc<={from} AND (
            (s.CoveredUtc>={until} AND s.LastSuccessUtc>0 AND s.LastError='' AND s.ConnectionStamp={policy}
              AND NOT EXISTS(SELECT 1 FROM AddressJobs j WHERE j.ScopeId=s.Id AND j.FromUtc<={until} AND j.ToUtc>={from}))
            OR EXISTS(SELECT 1 FROM RecentAddressScopes r WHERE r.ScopeId=s.Id AND r.FromUtc<={from} AND r.CoveredUtc>={until}
              AND r.LastCompleteUtc>0 AND r.State='Complete' AND r.Error='' AND r.ConnectionStamp={policy})
            OR EXISTS(SELECT 1 FROM CObservationCoverage p WHERE p.ObservationId={observationId} AND p.ScopeId=s.Id
              AND p.FromUtc<={from} AND p.CoveredUtc>={until} AND p.State='Complete' AND p.Error=''
              AND p.PolicyStamp={policy} AND p.Revision=$revision)))
        """;

    private static bool HasVerifiedObservationRange(DbConnection c, DbTransaction? tx, string scopeId,
        long from, long until, string policy, long observationId = 0)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT " + VerifiedRangeExists("$scope", "$from", "$until", "$policy", "$case");
        cmd.Parameters.AddWithValue("$scope", scopeId); cmd.Parameters.AddWithValue("$from", from); cmd.Parameters.AddWithValue("$until", until);
        cmd.Parameters.AddWithValue("$policy", policy); cmd.Parameters.AddWithValue("$case", observationId);
        cmd.Parameters.AddWithValue("$revision", SettingNumber(c, tx, "CanonicalRevision"));
        return (long)cmd.ExecuteScalar()! == 1;
    }

    private static bool IsObservationProbeActive(DbConnection c, DbTransaction? tx, long observationId,
        string scopeId, long from, long until)
    {
        if (!ReadFollowOptions(c, tx).Enabled) return false;
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId
                JOIN AddressScopes s ON s.Id=$scope AND s.DataId=o.DataId AND s.Address IN(o.B,o.C)
                WHERE o.Id=$case AND o.StartedUtc=$from AND o.DeadlineUtc=$until
                  AND o.State IN('Pending','AwaitingCoverage','Paused','CoverageGap','OrderUnknown') AND l.State='Valid'
            """ + " AND " + ActiveFollowParent + ")";
        cmd.Parameters.AddWithValue("$scope", scopeId); cmd.Parameters.AddWithValue("$case", observationId);
        cmd.Parameters.AddWithValue("$from", from); cmd.Parameters.AddWithValue("$until", until);
        return (long)cmd.ExecuteScalar()! == 1;
    }

    private static (bool Complete, string Coverage, string Error) ObservationRangeProgress(DbConnection c,
        string scopeId, long from, long until, string policy, long observationId)
    {
        var complete = HasVerifiedObservationRange(c, null, scopeId, from, until, policy, observationId);
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT s.CoveredUtc,s.LastError,r.FromUtc,r.CoveredUtc,r.State,r.Error,p.FromUtc,p.CoveredUtc,p.State,p.Error
            FROM AddressScopes s LEFT JOIN RecentAddressScopes r ON r.ScopeId=s.Id
            LEFT JOIN CObservationCoverage p ON p.ScopeId=s.Id AND p.ObservationId=$case WHERE s.Id=$scope;
            """;
        cmd.Parameters.AddWithValue("$case", observationId); cmd.Parameters.AddWithValue("$scope", scopeId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return (false, "尚未查询", "");
        List<string> progress = []; List<string> errors = [];
        if (r.GetInt64(0) > 0) progress.Add("历史至 " + FollowTime(r.GetInt64(0)));
        if (r.GetString(1).Length > 0) errors.Add(r.GetString(1));
        if (!r.IsDBNull(2) && r.GetInt64(3) > 0) progress.Add($"近期 {FollowTime(r.GetInt64(2))} → {FollowTime(r.GetInt64(3))}");
        if (!r.IsDBNull(4) && r.GetString(4) != "Complete") progress.Add("近期区间未齐");
        if (!r.IsDBNull(5) && r.GetString(5).Length > 0) errors.Add(r.GetString(5));
        if (!r.IsDBNull(8)) progress.Add(r.GetString(8) switch
        {
            "Complete" => "收尾至 " + FollowTime(r.GetInt64(7)),
            "Partial" => "收尾首屏未齐 · 等待历史补查",
            "Querying" => "正在核验到期窗口",
            "AwaitingBoundary" => "等待确认与索引安全边界",
            "SourceStale" => "来源链头滞后 · 等待恢复",
            "Waiting" => "核验退避 · 将自动重试",
            _ => "收尾尚未完成"
        });
        if (!r.IsDBNull(9) && r.GetString(9).Length > 0) errors.Add(r.GetString(9));
        return (complete, (complete ? "窗口已核验；" : "窗口未齐；") + (progress.Count > 0 ? string.Join("；", progress) : "尚未完成查询"), string.Join("；", errors.Distinct()));
    }
}
