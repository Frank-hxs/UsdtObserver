using System.Data.Common;
using System.Globalization;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record HistoryCleanupBatch(DataClearScope Scope, int Deleted, bool More);

public sealed partial class ObserverStore
{
    private const string RetentionKey = "TwoHourHistoryScopes";
    private const DataClearScope RetentionChoices = DataClearScope.Notifications | DataClearScope.Risks | DataClearScope.Observations;
    private const int RetentionBatchSize = 200;
    private static readonly (DataClearScope Scope, string? RiskState)[] HistorySlices =
    [
        (DataClearScope.Notifications, null), (DataClearScope.Observations, null),
        (DataClearScope.Risks, "Invalidated"), (DataClearScope.Risks, "Superseded")
    ];
    public static readonly TimeSpan HistoryRetentionPeriod = TimeSpan.FromHours(2);

    public DataClearScope HistoryRetentionScopes()
    {
        using var db = Open();
        return ReadRetentionScopes(db);
    }

    private static DataClearScope ReadRetentionScopes(DbConnection db, DbTransaction? tx = null, bool lockRow = false)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT Value FROM Settings WHERE Key=$key" +
            (lockRow && RelationalConnection.IsMySqlConnection(db) ? " FOR UPDATE" : "");
        cmd.Parameters.AddWithValue("$key", RetentionKey);
        if (cmd.ExecuteScalar() is not string value || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var bits)) return 0;
        var scope = (DataClearScope)bits;
        return (scope & ~RetentionChoices) == 0 ? scope : 0;
    }

    public async Task SaveHistoryRetentionAsync(DataClearScope scope, CancellationToken token = default)
    {
        if ((scope & ~RetentionChoices) != 0) throw new ArgumentOutOfRangeException(nameof(scope));
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            WriteRetentionValue(db, tx, RetentionKey, (int)scope);
            token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }

    private static void WriteRetentionValue(DbConnection db, DbTransaction tx, string key, long value)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO Settings(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value";
        cmd.Parameters.AddWithValue("$key", key); cmd.Parameters.AddWithValue("$value", value.ToString(CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    public async Task<HistoryCleanupBatch> PruneExpiredHistoryAsync(CancellationToken token = default, TimeProvider? clock = null)
    {
        if (!await _writer.WaitAsync(0, token).ConfigureAwait(false)) return new(0, 0, true);
        try
        {
            using var db = Open();
            if (ReadRetentionScopes(db) == 0) return new(0, 0, false);
            using var budget = new QueryBudget(db, token, TimeSpan.FromSeconds(2));
            using var tx = db is MySqlRelationalConnection mysql ? mysql.TryBeginWriter(0) : db.BeginTransaction();
            if (tx == null) return new(0, 0, true);
            var scope = ReadRetentionScopes(db, tx, lockRow: true);
            long cutoff = RetentionCutoff(db, tx, clock);
            int deleted = 0; bool more = false;
            foreach (var (category, riskState) in HistorySlices)
            {
                if (!scope.HasFlag(category)) continue;
                token.ThrowIfCancellationRequested();
                var slice = PruneHistorySlice(db, tx, category, riskState, cutoff);
                deleted += slice.Deleted; more |= slice.More;
            }
            token.ThrowIfCancellationRequested(); tx.Commit();
            return new(scope, deleted, more);
        }
        catch (DbException e) when (token.IsCancellationRequested) { throw new OperationCanceledException("历史清理已取消", e, token); }
        finally { _writer.Release(); }
    }

    private static long RetentionCutoff(DbConnection db, DbTransaction tx, TimeProvider? clock)
    {
        if (clock != null || !RelationalConnection.IsMySqlConnection(db))
            return ((clock ?? TimeProvider.System).GetUtcNow() - HistoryRetentionPeriod).ToUnixTimeMilliseconds();
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT TIMESTAMPDIFF(MICROSECOND,'1970-01-01',UTC_TIMESTAMP(3)) DIV 1000";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) - (long)HistoryRetentionPeriod.TotalMilliseconds;
    }

    // Alerts already have a time index. Other results use bounded primary-key pages on existing databases.
    // Each deletion rechecks eligibility and commits its deduplication markers in the same transaction.
    private static (int Deleted, bool More) PruneHistorySlice(DbConnection db, DbTransaction tx, DataClearScope category, string? riskState, long cutoff)
    {
        var (table, expired) = category switch
        {
            DataClearScope.Notifications => ("TransferAlerts", "TimeUtc<$cutoff"),
            DataClearScope.Observations => ("NotificationHistory", "CreatedUtc<$cutoff"),
            DataClearScope.Risks => ("RiskEvidence", "UpdatedUtc<$cutoff AND State=$state"),
            _ => throw new ArgumentOutOfRangeException(nameof(category))
        };
        bool timeIndexed = category == DataClearScope.Notifications;
        var cursorKey = "TwoHourHistoryCursor." + category + riskState;
        long after = timeIndexed ? 0 : SettingNumber(db, tx, cursorKey);
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = $"SELECT Id,CASE WHEN {expired} THEN 1 ELSE 0 END FROM {table} " +
            (timeIndexed ? $"WHERE {expired} ORDER BY TimeUtc,Id" : riskState != null ? "WHERE State=$state AND Id>$after ORDER BY Id" : "WHERE Id>$after ORDER BY Id") +
            " LIMIT $take" + (RelationalConnection.IsMySqlConnection(db) ? " FOR UPDATE" : "");
        cmd.Parameters.AddWithValue("$cutoff", cutoff); cmd.Parameters.AddWithValue("$take", RetentionBatchSize);
        if (!timeIndexed) cmd.Parameters.AddWithValue("$after", after);
        if (riskState != null) cmd.Parameters.AddWithValue("$state", riskState);
        List<long> ids = []; int inspected = 0;
        long lastId = after;
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
            {
                lastId = rows.GetInt64(0); inspected++;
                if (rows.GetInt64(1) == 1) ids.Add(lastId);
            }
        bool more = inspected == RetentionBatchSize;
        if (!timeIndexed && after != (more ? lastId : 0)) WriteRetentionValue(db, tx, cursorKey, more ? lastId : 0);
        if (ids.Count == 0) return (0, more);

        cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$cutoff", cutoff);
        if (riskState != null) cmd.Parameters.AddWithValue("$state", riskState);
        var parameters = new string[ids.Count];
        for (int i = 0; i < ids.Count; i++)
        {
            parameters[i] = "$id" + i.ToString(CultureInfo.InvariantCulture);
            cmd.Parameters.AddWithValue(parameters[i], ids[i]);
        }
        string predicate = $" FROM {table} WHERE Id IN ({string.Join(',', parameters)}) AND {expired}";
        if (category == DataClearScope.Notifications || category == DataClearScope.Observations)
        {
            cmd.CommandText = category == DataClearScope.Notifications
                ? "INSERT OR IGNORE INTO ClearedAlertKeys(WatchId,EventKey) SELECT WatchId,EventKey" + predicate
                : "INSERT OR IGNORE INTO ClearedAlertKeys(WatchId,EventKey) SELECT MonitorId,'notice-history:'||Kind||':'||AnchorUtc||':'||DeadlineUtc" + predicate + " AND State='Active'";
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = "DELETE" + predicate;
        return (cmd.ExecuteNonQuery(), more);
    }
}
