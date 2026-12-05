using System.Globalization;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    public IReadOnlyList<EventRow> Recent(long before = long.MaxValue) => RecentPage(before).Rows;
    public EventPage RecentPage(long before = long.MaxValue, long? expectedRevision = null)
    {
        var configs = ReadConfigurations(true).ToDictionary(x => x.Id);
        using var c = Open(); using var transaction = c.BeginTransaction(deferred: true);
        using var revisionCommand = c.CreateCommand(); revisionCommand.Transaction = transaction;
        revisionCommand.CommandText = "SELECT Value FROM Settings WHERE Key='CanonicalRevision'";
        var revision = Convert.ToInt64(revisionCommand.ExecuteScalar() ?? "0", CultureInfo.InvariantCulture);
        var invalidated = expectedRevision.HasValue && expectedRevision.Value != revision;
        if (invalidated) before = long.MaxValue;
        using var cmd = c.CreateCommand(); cmd.Transaction = transaction; cmd.CommandText = "SELECT Id,MonitorId,TimeUtc,Sender,Recipient,Amount,TxHash FROM Events WHERE Id<$before ORDER BY Id DESC LIMIT 100"; cmd.Parameters.AddWithValue("$before", before);
        using var r = cmd.ExecuteReader(); List<EventRow> list = [];
        while (r.Read()) { var cfg = configs[r.GetString(1)]; list.Add(new(r.GetInt64(0), cfg.Chain.ToString(), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2)).ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture), r.GetString(3), r.GetString(4), Amount.Format(r.GetString(5), cfg.Decimals), r.GetString(6))); }
        return new(list, revision, invalidated);
    }
    public IReadOnlyList<PathRow> Paths()
    {
        List<PathRow> list = [];
        using var c = Open();
        foreach (var cfg in Configs())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                WITH first AS (SELECT * FROM Events WHERE MonitorId=$m AND Sender=$address AND Height>=$start AND Height<=$end AND TimeUtc<=$time ORDER BY Height DESC LIMIT 100)
                SELECT a.Sender,a.Recipient,b.Recipient,a.TxHash,b.TxHash FROM first a
                JOIN Events b ON b.MonitorId=a.MonitorId AND b.Sender=a.Recipient
                  AND (b.Height>a.Height OR (b.Height=a.Height AND a.TxHash=b.TxHash AND b.Ordinal>a.Ordinal)
                    OR (b.Height=a.Height AND a.TxIndex>=0 AND b.TxIndex>=0 AND (b.TxIndex>a.TxIndex OR (b.TxIndex=a.TxIndex AND b.Ordinal>a.Ordinal))))
                  AND b.TimeUtc>=a.TimeUtc AND b.TimeUtc<=a.TimeUtc+86400000
                  AND b.Height<=$end AND b.TimeUtc<=$time
                WHERE a.Amount<>'0' AND b.Amount<>'0'
                AND a.Sender<>a.Recipient AND b.Sender<>b.Recipient
                AND a.Recipient<>$zero AND b.Recipient<>$zero
                LIMIT 101
                """;
            cmd.Parameters.AddWithValue("$m", DataId(cfg.Id)); cmd.Parameters.AddWithValue("$address", cfg.Address);
            cmd.Parameters.AddWithValue("$start", cfg.StartBlock); cmd.Parameters.AddWithValue("$end", Position(cfg.Id).Height);
            cmd.Parameters.AddWithValue("$time", Position(cfg.Id).TimeUtc);
            cmd.Parameters.AddWithValue("$zero", cfg.Chain == Chain.Tron ? TronAddress.FromHex("41" + new string('0', 40)) : "0x" + new string('0', 40));
            using var r = cmd.ExecuteReader(); while (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        }
        return list.Take(100).ToArray();
    }
    public IReadOnlyList<RiskRow> Risks() => RiskEvidenceRows();
}
