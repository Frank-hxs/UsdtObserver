using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private const string ObservationColumns = "o.Id,o.WatchId,o.DataId,o.B,o.C,o.SecondHash,o.Height,o.TxIndex,o.Ordinal,o.StartedUtc,o.DeadlineUtc,o.State";
    private static Observation ReadObservation(DbDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetInt32(7), r.GetInt32(8), r.GetInt64(9), r.GetInt64(10), r.GetString(11));

    private void EvaluatePublishedObservationEvidence(DbConnection c, DbTransaction tx, string dataId, string address,
        long from, long until, long now, CancellationToken token)
    {
        if (!ReadFollowOptions(c, tx).Enabled) return;
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT " + ObservationColumns + " FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId " +
            "WHERE o.DataId=$data AND (o.B=$address OR o.C=$address) AND o.StartedUtc<=$until AND o.DeadlineUtc>=$from " +
            "AND o.State NOT IN('Abandoned','Invalidated','Incomplete') AND l.State='Valid' AND " + ActiveFollowParent + " ORDER BY o.CheckedUtc,o.Id LIMIT 256";
        cmd.Parameters.AddWithValue("$data", dataId); cmd.Parameters.AddWithValue("$address", address);
        cmd.Parameters.AddWithValue("$from", from); cmd.Parameters.AddWithValue("$until", until);
        List<Observation> cases = []; using (var r = cmd.ExecuteReader()) while (r.Read()) cases.Add(ReadObservation(r));
        foreach (var item in cases) { token.ThrowIfCancellationRequested(); EvaluateObservation(c, tx, item, now); }
    }

    internal async Task RefreshObservationProbesAsync(IReadOnlyList<long> ids, CancellationToken token)
    {
        if (ids.Count == 0) return;
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            if (!ReadFollowOptions(c, tx).Enabled) return;
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "SELECT " + ObservationColumns + " FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId " +
                "WHERE o.Id IN(SELECT value FROM json_each($ids)) AND l.State='Valid' " +
                "AND o.State NOT IN('Abandoned','Invalidated','Incomplete') AND " + ActiveFollowParent + " LIMIT 256";
            cmd.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(ids.Take(256)));
            List<Observation> cases = []; using (var r = cmd.ExecuteReader()) while (r.Read()) cases.Add(ReadObservation(r));
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var item in cases) { token.ThrowIfCancellationRequested(); EvaluateObservation(c, tx, item, now); }
            token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }

    internal bool IsAddressScopeSubscribed(string scopeId)
    {
        using var c = Open(); using var tx = c.BeginTransaction(deferred: true);
        try { RequireAddressSubscribers(c, tx, scopeId); return true; }
        catch (InvalidOperationException) { return false; }
    }
}
