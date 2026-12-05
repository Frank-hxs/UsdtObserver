using System.IO;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Desktop;

namespace Observer.FollowUiRegression;

internal static partial class Program
{
    private static async Task VerifyTaskTransferHistoryAsync(string directory)
    {
        var path = Path.Combine(directory, "transfer-history-test.db");
        var history = new TaskTransferHistoryViewModel(path);
        await history.Pages.FirstAsync();
        Check(history.ShowEmpty && !File.Exists(path), "missing-task-ledger-is-read-only");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var seed = db.CreateCommand();
        // An older ledger has neither the fee hash nor the task-wallet audit table.
        seed.CommandText = """
            CREATE TABLE Disbursements(Id INTEGER PRIMARY KEY,State INTEGER,CAddress TEXT DEFAULT 'recipient',
                AmountSun INTEGER DEFAULT 100000,UpdatedUtc INTEGER DEFAULT 0,CreatedUtc INTEGER DEFAULT 1000,
                Error TEXT DEFAULT '',FirstHash TEXT DEFAULT '',SecondHash TEXT DEFAULT '',FirstBroadcastUtc INTEGER DEFAULT 0,
                FirstConfirmedUtc INTEGER DEFAULT 0,SecondBroadcastUtc INTEGER DEFAULT 0);
            CREATE INDEX ix_disbursements_state ON Disbursements(State,Id DESC);
            WITH RECURSIVE ids(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM ids WHERE i<60)
                INSERT INTO Disbursements(Id,State) SELECT i,$completed FROM ids;
            INSERT INTO Disbursements(Id,State) VALUES(61,$unmatched),(62,$awaiting),(63,$observed),
                (64,$failed),(65,$first),(66,$second),(67,$review),(68,$balance),(69,$cancelled),(70,$paying),(71,$fee);
            UPDATE Disbursements SET Error='test failure' WHERE Id=64;
            UPDATE Disbursements SET FirstConfirmedUtc=1100,FirstHash='first',SecondHash='second' WHERE Id=66;
            """;
        var parameters = new (string Name, DisbursementState State)[] {
            ("completed",DisbursementState.Completed),("unmatched",DisbursementState.Unmatched),("awaiting",DisbursementState.AwaitingConfirmation),
            ("observed",DisbursementState.Observed),("failed",DisbursementState.Failed),("first",DisbursementState.FirstPending),
            ("second",DisbursementState.SecondPending),("review",DisbursementState.ManualReview),("balance",DisbursementState.InsufficientFunds),
            ("cancelled",DisbursementState.Cancelled),("paying",DisbursementState.Paying),("fee",DisbursementState.FeeShortage) };
        foreach (var (name, state) in parameters) seed.Parameters.AddWithValue("$" + name, (int)state);
        seed.ExecuteNonQuery();
        await history.Pages.FirstAsync();
        var page = history.Pages.Rows;
        Check(page.Count == 25 && history.Pages.CanNext && !history.ShowEmpty, "bounded-task-transfer-history");
        var byId = page.ToDictionary(row => row.Id);
        Check(byId[60].ResultText == "成功" && byId[64].ResultText == "失败" && byId[64].Note == "test failure" && byId[64].Details.Contains("台账未记录广播")
            && byId[65].ResultText == "等待回执" && byId[66].ResultText == "部分已确认" && byId[66].Details.Contains("second")
            && byId[67].ResultText == "待核实" && byId[68].ResultText == "未提交" && byId[69].ResultText == "已取消"
            && byId[70].ResultText == "处理中" && byId[71].ResultText == "未提交", "attempts-distinguish-final-uncertain-and-unsubmitted-results");
        var ids = page.Select(r => r.Id).ToList();
        while (history.Pages.CanNext) { await history.Pages.NextAsync(); ids.AddRange(history.Pages.Rows.Select(r => r.Id)); }
        Check(ids.Count == 68 && ids.Distinct().Count() == ids.Count && !ids.Any(id => id is 61 or 62 or 63)
            && ids.SequenceEqual(ids.OrderDescending()), "all-history-pages-exclude-queue-and-passive-observations");

        using var change = db.CreateCommand();
        change.CommandText = """
            ALTER TABLE Disbursements ADD COLUMN FeeHash TEXT DEFAULT '';
            CREATE TABLE TaskWalletChecks(Id INTEGER PRIMARY KEY,TaskId INTEGER,Address TEXT,FirstUtc INTEGER,LastUtc INTEGER);
            INSERT INTO TaskWalletChecks VALUES(1,64,'checked-wallet',1,1);
            UPDATE Disbursements SET FeeHash='fee-hash' WHERE Id=64;
            """;
        change.ExecuteNonQuery();
        await history.Pages.FirstAsync();
        var evidence = history.Pages.Rows.Single(row => row.Id == 64);
        Check(evidence.ResultText == "待核实" && evidence.Details.Contains("fee-hash") && evidence.Details.Contains("checked-wallet"),
            "fee-evidence-and-wallet-audit-remain-visible");
        history.Selected = evidence;
        change.CommandText = "UPDATE Disbursements SET Error='updated reason' WHERE Id=64"; change.ExecuteNonQuery();
        await history.Pages.RefreshAsync();
        Check(history.Selected?.Note == "updated reason", "refresh-preserves-selected-task-and-updates-details");
        change.CommandText = "ALTER TABLE Disbursements RENAME TO UnknownLedger"; change.ExecuteNonQuery();
        await history.Pages.RefreshAsync();
        Check(history.Error.Length > 0 && !history.ShowEmpty, "read-failure-is-not-an-empty-ledger");
    }
}
