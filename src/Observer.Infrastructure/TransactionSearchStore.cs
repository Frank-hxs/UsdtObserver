using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    public TransactionSlice SearchTransactions(TransactionSearch search, TransactionCursor? cursor = null,
        long? snapshotId = null, long? expectedRevision = null, CancellationToken token = default)
    {
        search = search.Validate(); token.ThrowIfCancellationRequested();
        var assets = ReadConfigurations(true).ToDictionary(a => a.Id);
        var watches = Configs().ToArray();
        var watchData = watches.ToDictionary(w => w.Id, w => DataId(w.Id));
        if (search.WatchId is not ("" or "@active") && !watchData.ContainsKey(search.WatchId)) throw new FormatException("该监控任务已移除，请重新选择筛选范围");
        var labels = watches.GroupBy(w => (watchData[w.Id], w.Address)).ToDictionary(g => g.Key, g => string.Join("、", g.Select(w => w.Label)));
        using var c = Open();
        using var budget = new QueryBudget(c, token);
        try
        {
            using var tx = c.BeginTransaction(deferred: true); using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "SELECT Value FROM Settings WHERE Key='CanonicalRevision'";
            var revision = Convert.ToInt64(cmd.ExecuteScalar() ?? "0", CultureInfo.InvariantCulture);
            var reset = expectedRevision != null && revision != expectedRevision;
            if (reset) { cursor = null; snapshotId = null; }
            cmd.CommandText = "SELECT COALESCE(MAX(Id),0) FROM Events";
            var snapshot = snapshotId ?? (long)cmd.ExecuteScalar()!;
            List<string> where = ["e.Id<=$snapshot"]; cmd.Parameters.AddWithValue("$snapshot", snapshot);
            void Parameter(string key, object value) => cmd.Parameters.AddWithValue(key, value);
            if (cursor != null) { where.Add("(e.TimeUtc<$cursorTime OR (e.TimeUtc=$cursorTime AND e.Id<$cursorId))"); Parameter("$cursorTime", cursor.TimeUtc); Parameter("$cursorId", cursor.Id); }
            if (search.FromUtc != null) { where.Add("e.TimeUtc>=$from"); Parameter("$from", search.FromUtc.Value); }
            if (search.ToUtcExclusive != null) { where.Add("e.TimeUtc<$to"); Parameter("$to", search.ToUtcExclusive.Value); }
            if (search.Network != null) { where.Add("s.Chain=$network"); Parameter("$network", (int)search.Network.Value); }
            if (search.WatchId != "")
            {
                var relation = search.Direction switch
                {
                    TransferDirection.Incoming => "e.Recipient=json_extract(w.Config,'$.Address')",
                    TransferDirection.Outgoing => "e.Sender=json_extract(w.Config,'$.Address')",
                    _ => "(e.Sender=json_extract(w.Config,'$.Address') OR e.Recipient=json_extract(w.Config,'$.Address'))"
                };
                where.Add("EXISTS(SELECT 1 FROM CaptureBindings b JOIN Monitors w ON w.Id=b.WatchId WHERE b.CaptureId=e.MonitorId AND e.Height>=json_extract(w.Config,'$.StartBlock') AND " + relation + (search.WatchId == "@active" ? "" : " AND b.WatchId=$watch") + ")");
                if (search.WatchId != "@active") Parameter("$watch", search.WatchId);
            }
            if (search.Keyword.Length > 0)
            {
                var address = search.Keyword.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? search.Keyword.ToLowerInvariant() : search.Keyword;
                var hash = search.Keyword.ToLowerInvariant();
                Parameter("$address", address); Parameter("$hash", hash);
                if (search.Match == TextMatch.Prefix) { Parameter("$addressEnd", address + '\uFFFF'); Parameter("$hashEnd", hash + '\uFFFF'); }
                string Match(string column, string value) => search.Match == TextMatch.Exact ? $"e.{column}={value}" : $"(e.{column}>={value} AND e.{column}<{value}End)";
                where.Add(search.Field switch
                {
                    TransactionField.Sender => Match("Sender", "$address"),
                    TransactionField.Recipient => Match("Recipient", "$address"),
                    TransactionField.Hash => Match("TxHash", "$hash"),
                    _ => "(" + Match("Sender", "$address") + " OR " + Match("Recipient", "$address") + " OR " + Match("TxHash", "$hash") + ")"
                });
            }
            if (search.Minimum.Length > 0 || search.Maximum.Length > 0)
            {
                List<string> ranges = []; var i = 0;
                foreach (var a in assets.Values.Where(a => search.Network == null || a.Chain == search.Network))
                {
                    var clauses = new List<string> { $"e.MonitorId=$asset{i}" }; Parameter($"$asset{i}", a.Id);
                    foreach (var minimum in new[] { true, false })
                    {
                        var text = minimum ? search.Minimum : search.Maximum; if (text.Length == 0) continue;
                        var bounds = DecimalAmount.Bounds(text, a.Decimals); var raw = (minimum ? bounds.Ceiling : bounds.Floor).ToString(CultureInfo.InvariantCulture);
                        var p = (minimum ? "$min" : "$max") + i; Parameter(p, raw); Parameter(p + "Length", raw.Length);
                        var cmp = minimum ? ">" : "<";
                        clauses.Add($"(length(e.Amount){cmp}{p}Length OR (length(e.Amount)={p}Length AND e.Amount{cmp}={p}))");
                    }
                    ranges.Add("(" + string.Join(" AND ", clauses) + ")"); i++;
                }
                where.Add(ranges.Count == 0 ? "0" : "(" + string.Join(" OR ", ranges) + ")");
            }
            cmd.CommandText = "SELECT e.Id,e.MonitorId,e.TimeUtc,e.Sender,e.Recipient,e.Amount,e.TxHash,e.Height FROM Events e JOIN CaptureStreams s ON s.Id=e.MonitorId WHERE " + string.Join(" AND ", where) + " ORDER BY e.TimeUtc DESC,e.Id DESC LIMIT 101";
            using var reader = cmd.ExecuteReader(); List<TransactionRow> rows = [];
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested(); var asset = assets[reader.GetString(1)]; var from = reader.GetString(3); var to = reader.GetString(4);
                labels.TryGetValue((asset.Id, from), out var fromLabel); labels.TryGetValue((asset.Id, to), out var toLabel);
                var direction = from == to && fromLabel != null ? "自转" : fromLabel != null && toLabel != null ? "监控间互转" : fromLabel != null ? "转出" : toLabel != null ? "转入" : "历史记录";
                rows.Add(new(reader.GetInt64(0), asset.Chain, DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    reader.GetInt64(2), from, to, Amount.Format(reader.GetString(5), asset.Decimals), reader.GetString(6), reader.GetInt64(7), asset.Contract, string.Join("、", new[] { fromLabel, toLabel }.Where(x => x != null).Distinct()), direction));
            }
            return new(rows.Take(100).ToArray(), rows.Count > 100, snapshot, revision, reset);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 9)
        {
            token.ThrowIfCancellationRequested(); throw new TimeoutException("筛选超过 3 秒，请缩小日期或填写更完整的地址/哈希", ex);
        }
    }
}
