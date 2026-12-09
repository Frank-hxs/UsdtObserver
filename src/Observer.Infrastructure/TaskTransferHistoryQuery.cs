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

    public static string PageSql(bool hasFeeColumn, bool hasAudit) => PageSql(hasFeeColumn, hasDetail: false, hasAudit);

    /// <summary>代付记录的筛选分组：成功、失败、执行中、待核实、已取消；states 为 null 表示全部。
    /// hasExpense 为真时附带结构化租赁凭据（预计报价:实付金额），详情据此显示「预计 X，实付 Y」。</summary>
    public static string PageSql(bool hasFeeColumn, bool hasDetail, bool hasAudit,
        IReadOnlyList<DisbursementState>? states = null, bool hasExpense = false)
    {
        var expense = hasExpense
            ? """
                ,(SELECT GROUP_CONCAT(CASE WHEN json_valid(e.Detail)
                    THEN COALESCE(CASE WHEN json_extract(e.Detail,'$.ConfirmedZeroQuote')=1 THEN json_extract(e.Detail,'$.QuotedSun')
                                       ELSE NULLIF(json_extract(e.Detail,'$.QuotedSun'),0) END,'')
                         || ':' || COALESCE(json_extract(e.Detail,'$.PaidSun'),'')
                    ELSE ':' END,'|')
                  FROM TaskExpenseEvidence e WHERE e.TaskId=Disbursements.Id AND e.Kind='rent') AS RentEvidence
                """
            : "";
        var detail = hasDetail
            ? "MainAddress,MatchedAddress,RentNote,FirstFeeSun,FirstNetUsage,SecondFeeSun,SecondNetUsage,FirstEnergyUsage,SecondEnergyUsage"
            : "'' AS MainAddress,'' AS MatchedAddress,'' AS RentNote,0 AS FirstFeeSun,0 AS FirstNetUsage,0 AS SecondFeeSun,0 AS SecondNetUsage,0 AS FirstEnergyUsage,0 AS SecondEnergyUsage";
        var stateFilter = states is { Count: > 0 }
            ? " AND State IN (" + string.Join(',', states.Select(s => (int)s)) + ")"
            : "";
        var page = $"""
            SELECT Id,State,CAddress,AmountSun,{SortTime} AS SortUtc,Error,FirstHash,SecondHash,
                   {(hasFeeColumn ? "FeeHash" : "'' AS FeeHash")},FirstBroadcastUtc,FirstConfirmedUtc,SecondBroadcastUtc,
                   {detail}{expense}
            FROM Disbursements
            WHERE {HistoryFilter}{stateFilter} AND {SortTime}<=$beforeTime AND ({SortTime},Id)<($beforeTime,$beforeId)
            ORDER BY SortUtc DESC,Id DESC LIMIT $take
            """;
        return hasAudit ? TaskWalletAudit.AddToPage(page, orderByTime: true) : page;
    }
}
