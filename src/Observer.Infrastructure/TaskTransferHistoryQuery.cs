using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public static class TaskTransferHistoryQuery
{
    private const string SortTime = "CASE WHEN UpdatedUtc>0 THEN UpdatedUtc ELSE CreatedUtc END";
    private static readonly string HistoryFilter = "State IN (" + string.Join(',', new[]
    {
        DisbursementState.InsufficientFunds, DisbursementState.FeeShortage, DisbursementState.Paying,
        DisbursementState.FirstPending, DisbursementState.SecondPending, DisbursementState.Completed,
        DisbursementState.Failed, DisbursementState.ManualReview, DisbursementState.Cancelled
    }.Select(state => (int)state)) + ")";

    internal static string IndexSql =>
        $"CREATE INDEX IF NOT EXISTS ix_disbursements_history_time ON Disbursements(({SortTime}) DESC,Id DESC) WHERE {HistoryFilter}";

    // The first visit to history runs this migration on its paging worker, away from monitor startup.
    public static bool PrepareIndex(SqliteConnection reader, CancellationToken token)
    {
        using var check = reader.CreateCommand();
        check.CommandText = "SELECT 1 FROM sqlite_master WHERE type='index' AND name='ix_disbursements_history_time'";
        if (check.ExecuteScalar() != null) return true;
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder(reader.ConnectionString)
                { Mode = SqliteOpenMode.ReadWrite, Pooling = false, DefaultTimeout = 1 }.ToString());
            db.Open();
            using var budget = new QueryBudget(db, token, enforceReadLimit: false);
            using var create = db.CreateCommand();
            create.CommandText = IndexSql;
            create.ExecuteNonQuery();
            return true;
        }
        // A read-only copy or a busy writer can still serve a correctly ordered page.
        catch (SqliteException e) when (e.SqliteErrorCode is 5 or 6 or 8 or 14) { return false; }
    }

    public static string PageSql(bool hasFeeColumn, bool hasAudit)
    {
        var page = $"""
            SELECT Id,State,CAddress,AmountSun,{SortTime} AS SortUtc,Error,FirstHash,SecondHash,
                   {(hasFeeColumn ? "FeeHash" : "'' AS FeeHash")},FirstBroadcastUtc,FirstConfirmedUtc,SecondBroadcastUtc
            FROM Disbursements
            WHERE {HistoryFilter} AND {SortTime}<=$beforeTime AND ({SortTime},Id)<($beforeTime,$beforeId)
            ORDER BY SortUtc DESC,Id DESC LIMIT $take
            """;
        return hasAudit ? TaskWalletAudit.AddToPage(page, orderByTime: true) : page;
    }
}
