using System.Data.Common;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>Public evidence of a task starting a main-wallet balance check. Never consulted by payment decisions.</summary>
public static class TaskWalletAudit
{
    internal const string Schema = """
        CREATE TABLE IF NOT EXISTS TaskWalletChecks(
            Id INTEGER PRIMARY KEY, TaskId INTEGER NOT NULL REFERENCES Disbursements(Id),
            Address TEXT NOT NULL, FirstUtc INTEGER NOT NULL, LastUtc INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_task_wallet_check ON TaskWalletChecks(TaskId,Id DESC);
        """;

    // Bound the page using the existing ledger index before looking up the latest wallet for each visible row.
    public static string AddToPage(string pageSql) => AddToPage(pageSql, orderByTime: false);
    internal static string AddToPage(string pageSql, bool orderByTime) => $"""
        SELECT p.*,a.Address,a.LastUtc FROM ({pageSql}) p
        LEFT JOIN TaskWalletChecks a ON a.Id=(SELECT b.Id FROM TaskWalletChecks b WHERE b.TaskId=p.Id ORDER BY b.Id DESC LIMIT 1)
        ORDER BY {(orderByTime ? "p.SortUtc DESC," : "")}p.Id DESC
        """;

    public static bool Exists(SqliteConnection db)
    {
        using var check = db.CreateCommand();
        check.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='TaskWalletChecks'";
        return check.ExecuteScalar() != null;
    }

    public static TaskWalletCheck? Read(DbDataReader row, int column) =>
        row.FieldCount > column && !row.IsDBNull(column) ? new(row.GetString(column), row.GetInt64(column + 1)) : null;
}
