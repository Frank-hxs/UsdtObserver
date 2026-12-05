using System.Data.Common;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    // Hidden C observations belong to their running parent; no separate address registration is required.
    private const string AutoCNeedsCoverage = "o.State IN('Pending','AwaitingCoverage','Paused','CoverageGap','OrderUnknown') AND o.DeadlineUtc>=$retain AND s.CoveredUtc<o.DeadlineUtc";
    private static void EnsureAutomaticCScope(DbConnection c, DbTransaction tx, Observation item)
    {
        var id = ScopeIdentity(item.DataId, item.C);
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO AddressScopes(Id,DataId,Address,StartBlock,StartUtc,CoveredUtc)
            VALUES($id,$data,$address,$height,$time,$time-1) ON CONFLICT(Id) DO NOTHING;
            DELETE FROM AddressJobs WHERE ScopeId=$id AND EXISTS(SELECT 1 FROM AddressScopes WHERE Id=$id AND StartBlock>$height);
            DELETE FROM AddressStaging WHERE ScopeId=$id AND EXISTS(SELECT 1 FROM AddressScopes WHERE Id=$id AND StartBlock>$height);
            UPDATE AddressScopes SET StartBlock=$height,StartUtc=$time,CoveredUtc=$time-1,BoundaryHeight=-1,BoundaryHash='',LastSuccessUtc=0,
              State='AwaitingCoverage',NextAttemptUtc=0,LastError='' WHERE Id=$id AND StartBlock>$height;
            """;
        cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$data", item.DataId); cmd.Parameters.AddWithValue("$address", item.C);
        cmd.Parameters.AddWithValue("$height", item.Height); cmd.Parameters.AddWithValue("$time", item.Started); cmd.ExecuteNonQuery();
    }
    public IReadOnlyList<FollowWork> AutomaticCWork(long? clockUtc = null, CancellationToken token = default, bool recent = false)
    {
        var options = FollowSettings(); if (!options.Enabled) return [];
        var captures = ReadConfigurations(true).ToDictionary(c => c.Id);
        using var c = Open(); using var budget = new QueryBudget(c, token); using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT s.Id,s.DataId,s.Address,s.StartBlock,MAX(o.DeadlineUtc)
            FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId JOIN AddressScopes s ON s.DataId=o.DataId AND s.Address=o.C LEFT JOIN RecentAddressScopes r ON r.ScopeId=s.Id
            WHERE o.C<>'' AND l.State='Valid' AND ($recent=1 OR s.NextAttemptUtc<=$now) AND
            """ + " " + AutoCNeedsCoverage + " AND " + ActiveFollowParent + """
             AND NOT EXISTS(SELECT 1 FROM CaptureBindings b JOIN Monitors m ON m.Id=b.WatchId
                WHERE b.CaptureId=s.DataId AND json_extract(m.Config,'$.Address')=s.Address AND json_extract(m.Config,'$.Enabled')=1)
            GROUP BY s.Id ORDER BY CASE WHEN $recent=1 THEN COALESCE(r.LastCheckedUtc,0) ELSE 0 END,s.NextAttemptUtc,s.LastPageUtc,MIN(o.Id) LIMIT $limit
            """;
        var now = clockUtc ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$recent", recent ? 1 : 0); cmd.Parameters.AddWithValue("$retain", now - (recent ? 300000L : 86400000L)); cmd.Parameters.AddWithValue("$limit", options.TargetsPerRound);
        using var r = cmd.ExecuteReader(); List<FollowWork> result = [];
        while (r.Read()) result.Add(new(r.GetString(0), captures[r.GetString(1)] with { Address = r.GetString(2), StartBlock = r.GetInt64(3) }, r.GetInt64(4)));
        return result;
    }
    private static bool HasAutomaticCSubscriber(DbConnection c, DbTransaction tx, string scopeId)
    {
        var options = ReadFollowOptions(c, tx); if (!options.Enabled) return false;
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId JOIN AddressScopes s ON s.DataId=o.DataId AND s.Address=o.C WHERE s.Id=$id AND s.Address<>'' AND l.State='Valid' AND " + AutoCNeedsCoverage + " AND " + ActiveFollowParent + ")";
        cmd.Parameters.AddWithValue("$id", scopeId);
        cmd.Parameters.AddWithValue("$retain", DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds());
        return (long)cmd.ExecuteScalar()! == 1;
    }
}
