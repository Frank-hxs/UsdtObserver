using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private const int StrictQuietPageSize = 100;

    public IReadOnlyList<StrictQuietRow> StrictQuietObservations(string watchId = "", int? windowMinutes = 5,
        CancellationToken token = default) => StrictQuietPage(watchId, windowMinutes, token: token).Rows;

    /// <summary>Returns verified fixed windows with no later positive outbound transfer from either B or C.</summary>
    public StrictQuietPageResult StrictQuietPage(string watchId = "", int? windowMinutes = 5,
        StrictQuietCursor? before = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(watchId);
        if (watchId.Length > 128) throw new ArgumentOutOfRangeException(nameof(watchId));
        if (windowMinutes is < 1 or > 1440) throw new ArgumentOutOfRangeException(nameof(windowMinutes));
        if (before is { DeadlineUtc: <= 0 } or { ObservationId: <= 0 }) throw new ArgumentOutOfRangeException(nameof(before));

        using var c = Open();
        // This page re-verifies evidence for every candidate row, so it needs a wider wall-clock allowance
        // than the default 3s read budget; the caller token still cancels immediately on refresh or tab switch.
        using var budget = new QueryBudget(c, token, TimeSpan.FromSeconds(15));
        // Pin settings, evidence, range certificates and both hops to one WAL read snapshot.
        using var tx = c.BeginTransaction(deferred: true);
        var node = ReadConnection(c, tx, Chain.Tron);
        if (node == null) return new([], null);
        var policies = ReadStrictQuietPolicies(c, tx, node, token);
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        var watchFilter = watchId.Length == 0 ? "" : "AND o.WatchId=$watch";
        var durationFilter = windowMinutes.HasValue ? "AND o.DeadlineUtc-o.StartedUtc=$duration" : "";
        var cursorFilter = before == null ? "" : "AND (o.DeadlineUtc,o.Id)<($beforeDeadline,$beforeId)";
        const string currentPolicy = "json_extract($policies,'$.'||o.DataId)";
        var bCovered = VerifiedRangeExists("bs.Id", "o.StartedUtc", "o.DeadlineUtc", currentPolicy, "o.Id");
        var cCovered = VerifiedRangeExists("cs.Id", "o.StartedUtc", "o.DeadlineUtc", currentPolicy, "o.Id");
        cmd.CommandText = $"""
            SELECT o.Id,l.Id,o.WatchId,m.Config,first.Sender,o.B,o.C,first.TxHash,receipt.TxHash,
                   first.Amount,receipt.Amount,o.StartedUtc,o.DeadlineUtc
            FROM CObservations o JOIN FollowLinks l ON l.Id=o.LinkId AND l.WatchId=o.WatchId
            JOIN Monitors m ON m.Id=o.WatchId
            JOIN Events first ON first.EventKey=l.FirstKey AND first.MonitorId=o.DataId AND first.Recipient=o.B
            JOIN Events receipt ON receipt.EventKey=o.SecondKey AND receipt.MonitorId=o.DataId
                AND receipt.Sender=o.B AND receipt.Recipient=o.C AND receipt.TxHash=o.SecondHash AND receipt.TimeUtc=o.StartedUtc
            JOIN AddressScopes bs ON bs.Id=l.ScopeId AND bs.DataId=o.DataId AND bs.Address=o.B
            JOIN AddressScopes cs ON cs.DataId=o.DataId AND cs.Address=o.C
            WHERE o.State='Quiet' AND l.State='Valid' AND o.CheckedUtc>=o.DeadlineUtc
              AND o.DeadlineUtc-o.StartedUtc BETWEEN 60000 AND 86400000
              AND (o.DeadlineUtc-o.StartedUtc)%60000=0
              {watchFilter} {durationFilter} {cursorFilter}
              AND NOT EXISTS(
                SELECT 1 FROM Events e
                WHERE e.MonitorId=o.DataId AND e.Sender=o.B
                  AND e.TimeUtc BETWEEN o.StartedUtc AND o.DeadlineUtc
                  AND e.Amount<>'0' AND e.Recipient<>e.Sender
                  AND (e.Height>receipt.Height OR (e.Height=receipt.Height AND (
                    (e.TxHash=receipt.TxHash AND e.Ordinal>receipt.Ordinal)
                    OR (e.TxHash<>receipt.TxHash AND
                      (e.TxIndex<0 OR receipt.TxIndex<0 OR e.TxIndex>=receipt.TxIndex))))))
              AND NOT EXISTS(
                SELECT 1 FROM Events e
                WHERE e.MonitorId=o.DataId AND e.Sender=o.C
                  AND e.TimeUtc BETWEEN o.StartedUtc AND o.DeadlineUtc
                  AND e.Amount<>'0' AND e.Recipient<>e.Sender
                  AND (e.Height>receipt.Height OR (e.Height=receipt.Height AND (
                    (e.TxHash=receipt.TxHash AND e.Ordinal>receipt.Ordinal)
                    OR (e.TxHash<>receipt.TxHash AND
                      (e.TxIndex<0 OR receipt.TxIndex<0 OR e.TxIndex>=receipt.TxIndex))))))
              AND {bCovered} AND {cCovered}
            ORDER BY o.DeadlineUtc DESC,o.Id DESC LIMIT $limit;
            """;
        if (watchId.Length > 0) cmd.Parameters.AddWithValue("$watch", watchId);
        if (windowMinutes.HasValue) cmd.Parameters.AddWithValue("$duration", windowMinutes.Value * 60000L);
        if (before != null)
        {
            cmd.Parameters.AddWithValue("$beforeDeadline", before.DeadlineUtc);
            cmd.Parameters.AddWithValue("$beforeId", before.ObservationId);
        }
        cmd.Parameters.AddWithValue("$policies", JsonSerializer.Serialize(policies));
        cmd.Parameters.AddWithValue("$revision", SettingNumber(c, tx, "CanonicalRevision"));
        cmd.Parameters.AddWithValue("$limit", StrictQuietPageSize + 1);

        List<StrictQuietRow> rows = [];
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (rows.Count == StrictQuietPageSize)
                return new(rows, new StrictQuietCursor(rows[^1].DeadlineUtc, rows[^1].ObservationId));
            var config = DecodeConfig(reader.GetString(3));
            var started = reader.GetInt64(11);
            var deadline = reader.GetInt64(12);
            rows.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), config.Label,
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8),
                Amount.Format(reader.GetString(9), config.Decimals), Amount.Format(reader.GetString(10), config.Decimals),
                started, deadline, checked((int)((deadline - started) / 60000L))));
        }
        return new(rows, null);
    }

    private Dictionary<string, string> ReadStrictQuietPolicies(DbConnection c, DbTransaction tx,
        NodeConnection node, CancellationToken token)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT m.Config FROM CaptureStreams s JOIN Monitors m ON m.Id=s.Id WHERE s.Chain=$tron";
        cmd.Parameters.AddWithValue("$tron", (int)Chain.Tron);
        using var reader = cmd.ExecuteReader();
        Dictionary<string, string> policies = [];
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var config = DecodeConfig(reader.GetString(0)) with { Endpoint = node.Endpoint, ApiKey = node.ApiKey };
            policies[config.Id] = AddressQueryStamp(config, node);
        }
        return policies;
    }
}
