using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private string _observationCloseoutRuntimeError = "";
    public string ObservationCloseoutRuntimeError => Volatile.Read(ref _observationCloseoutRuntimeError);
    internal void SetObservationCloseoutRuntimeError(string value) => Volatile.Write(ref _observationCloseoutRuntimeError, value);

    /// <summary>Due windows retain a full day of bounded closeout attempts, independently of the five-minute recent lane.</summary>
    public async Task<IReadOnlyList<CObservationProbe>> ObservationCloseoutWorkAsync(long? clockUtc = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var options = FollowSettings(); if (!options.Enabled) return [];
        var now = clockUtc ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var captures = ReadConfigurations(true).Where(c => c.Chain == Chain.Tron).ToDictionary(c => c.Id);
        var policies = captures.ToDictionary(pair => pair.Key, pair => AddressQueryStamp(pair.Value));
        List<(long Id, string Scope, string Data, string Address, long Height, long From, long Until)> candidates = [];
        List<(long Id, AddressWindow Window)> alreadyCovered = [];
        List<CObservationProbe> groups = [];
        using (var c = Open())
        using (var budget = new QueryBudget(c, token))
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                SELECT o.Id,s.Id,s.DataId,s.Address,s.StartBlock,o.StartedUtc,o.DeadlineUtc
                FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId
                JOIN AddressScopes s ON s.DataId=o.DataId AND s.Address IN(o.B,o.C)
                LEFT JOIN CObservationCoverage p ON p.ObservationId=o.Id AND p.ScopeId=s.Id
                WHERE o.State IN('Pending','AwaitingCoverage','Paused','CoverageGap','OrderUnknown') AND l.State='Valid'
                  AND o.StartedUtc>=$session AND o.DeadlineUtc<=$now AND o.DeadlineUtc>=$retain AND
                """ + " " + ActiveFollowParent + """
                  AND (p.ObservationId IS NULL OR p.NextAttemptUtc<=$now OR p.Revision<>$revision
                    OR p.PolicyStamp<>COALESCE(json_extract($policies,'$.'||s.DataId),''))
                  AND NOT (COALESCE(p.State,'')='Complete' AND p.FromUtc<=o.StartedUtc AND p.CoveredUtc>=o.DeadlineUtc
                    AND p.Error='' AND p.Revision=$revision AND p.PolicyStamp=COALESCE(json_extract($policies,'$.'||s.DataId),''))
                ORDER BY COALESCE(p.LastCheckedUtc,0),o.DeadlineUtc,o.Id,s.Id LIMIT $scan;
                """;
            cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$retain", now - 86400000L);
            cmd.Parameters.AddWithValue("$session", SessionStartUtc);
            cmd.Parameters.AddWithValue("$revision", SettingNumber(c, null, "CanonicalRevision"));
            cmd.Parameters.AddWithValue("$policies", JsonSerializer.Serialize(policies));
            cmd.Parameters.AddWithValue("$scan", Math.Clamp(options.TargetsPerRound * 32, 32, 256));
            using (var r = cmd.ExecuteReader())
                while (r.Read()) candidates.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6)));
            foreach (var item in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!captures.TryGetValue(item.Data, out var capture)) continue;
                var config = capture with { Address = item.Address, StartBlock = item.Height };
                var policy = policies[item.Data];
                if (HasVerifiedObservationRange(c, null, item.Scope, item.From, item.Until, policy, item.Id))
                {
                    alreadyCovered.Add((item.Id, new(item.Scope, config, item.From, item.Until, -1, "", null,
                        PolicyStamp: policy, NewestFirst: true, Revision: SettingNumber(c, null, "CanonicalRevision"))));
                    continue;
                }
                var existing = groups.FindIndex(g => g.ScopeId == item.Scope && g.FromUtc == item.From && g.UntilUtc == item.Until);
                if (existing >= 0)
                {
                    var group = groups[existing]; groups[existing] = group with { ObservationIds = group.ObservationIds.Append(item.Id).ToArray() };
                }
                else if (groups.Count < options.TargetsPerRound)
                    groups.Add(new(item.Scope, config, item.From, item.Until, [item.Id]));
            }
        }
        // Covered histories may await evaluator ordering checks. Advance only scheduling metadata so they cannot monopolize the candidate scan.
        foreach (var item in alreadyCovered)
            await ScheduleObservationProbeAsync(item.Id, item.Window, now + options.PollSeconds * 1000L, "CoveredElsewhere", "", token);
        return groups;
    }

    internal bool IsObservationProbePending(long observationId, AddressWindow window)
    {
        using var c = Open(); return IsObservationProbeActive(c, null, observationId, window.ScopeId, window.FromUtc, window.ToUtc);
    }

    /// <summary>Updates retry metadata only. A scheduler cannot issue a complete coverage certificate.</summary>
    public async Task ScheduleObservationProbeAsync(long observationId, AddressWindow window, long nextAttemptUtc,
        string? state = null, string error = "", CancellationToken token = default)
    {
        if (state is not (null or "Querying" or "Waiting" or "Partial" or "SourceStale" or "AwaitingBoundary" or "CoveredElsewhere"))
            throw new ArgumentException("调度不能签发完整覆盖", nameof(state));
        await _writer.WaitAsync(token);
        try
        {
            var scope = AddressScope(window.ScopeId); var asset = StoredConfiguration(scope.DataId); var node = Connection(asset.Chain);
            var live = node == null ? asset : asset with { Endpoint = node.Endpoint, ApiKey = node.ApiKey };
            if (window.Config.Id != scope.DataId || window.Config.Address != scope.Address || window.Config.StartBlock != scope.StartBlock ||
                window.Config.Chain != asset.Chain || window.Config.Contract != asset.Contract || window.Config.Decimals != asset.Decimals ||
                window.Config.Confirmations != asset.Confirmations) return;
            if (window.PolicyStamp.Length == 0 || window.PolicyStamp != AddressQueryStamp(live, node)) return;
            using var c = Open(); using var tx = c.BeginTransaction();
            if (window.Revision != SettingNumber(c, tx, "CanonicalRevision") ||
                !IsObservationProbeActive(c, tx, observationId, window.ScopeId, window.FromUtc, window.ToUtc)) return;
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO CObservationCoverage(ObservationId,ScopeId,FromUtc,CoveredUtc,PolicyStamp,Revision,State,LastCheckedUtc,NextAttemptUtc,Error)
                VALUES($case,$scope,$from,$from-1,$policy,$revision,COALESCE($state,'Waiting'),$now,$next,$error)
                ON CONFLICT(ObservationId,ScopeId) DO UPDATE SET
                    FromUtc=CASE WHEN CObservationCoverage.PolicyStamp<>$policy OR CObservationCoverage.Revision<>$revision THEN $from ELSE CObservationCoverage.FromUtc END,
                    CoveredUtc=CASE WHEN CObservationCoverage.PolicyStamp<>$policy OR CObservationCoverage.Revision<>$revision THEN $from-1 ELSE CObservationCoverage.CoveredUtc END,
                    State=COALESCE($state,CObservationCoverage.State),LastCheckedUtc=$now,NextAttemptUtc=$next,
                    Error=CASE WHEN $state IS NULL AND $error='' THEN CObservationCoverage.Error ELSE $error END,
                    PolicyStamp=$policy,Revision=$revision;
                """;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            cmd.Parameters.AddWithValue("$case", observationId); cmd.Parameters.AddWithValue("$scope", window.ScopeId);
            cmd.Parameters.AddWithValue("$from", window.FromUtc); cmd.Parameters.AddWithValue("$policy", window.PolicyStamp);
            cmd.Parameters.AddWithValue("$revision", window.Revision); cmd.Parameters.AddWithValue("$state", (object?)state ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now); cmd.Parameters.AddWithValue("$next", Math.Max(now, nextAttemptUtc));
            cmd.Parameters.AddWithValue("$error", error.Length <= 512 ? error : error[..512]);
            token.ThrowIfCancellationRequested(); cmd.ExecuteNonQuery(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
}
