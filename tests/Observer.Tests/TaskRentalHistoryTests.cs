using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class TaskRentalHistoryTests
{
    private static readonly string Owner = TronAddress.FromHex("41" + new string('2', 40));

    [Fact]
    public void LogReplayKeepsTheReceiptAndCanFillItsMissingQuote()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rental-history-{Guid.NewGuid():N}.db");
        try
        {
            using (var setup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                setup.Open();
                using var cmd = setup.CreateCommand();
                cmd.CommandText = "CREATE TABLE Disbursements(Id INTEGER PRIMARY KEY,CreatedUtc INTEGER); INSERT INTO Disbursements VALUES(7,1);";
                cmd.ExecuteNonQuery();
            }
            var journal = new TaskExpenseJournal(path);
            TaskRentalCharge LogReceipt(string id, string amounts)
            {
                var line = $"代付任务 #7 · 租赁下单成功 · {Owner} · 订单 {id} · 65,000 能量（{amounts}）";
                Assert.True(TaskExpenseJournal.TryReadRentalEntry(line, out var task, out var charge));
                Assert.Equal(7, task);
                journal.SaveLoggedRental(task, charge);
                return charge;
            }

            var first = new TaskRentalCharge("one", Owner, 2_700_000, 3_000_000);
            journal.SaveRental(7, first);
            Assert.Equal(first, LogReceipt("one", "实付 2.7 TRX，确认报价 3 TRX"));
            LogReceipt("one", "租金 3 TRX");
            LogReceipt("one", "实付 2.7 TRX，确认报价 4 TRX");

            var legacy = LogReceipt("two", "租金 4.112 TRX");
            Assert.Equal(0, legacy.QuotedSun);
            LogReceipt("two", "实付 1 TRX，确认报价 2 TRX");
            Assert.Equal(legacy, journal.Read(7, default).Rentals["two"]);
            var second = LogReceipt("two", "实付 4,112 TRX，确认报价 4,5 TRX");
            Assert.Equal(4_500_000, second.QuotedSun);
            LogReceipt("two", "租金 4.112 TRX");
            var rentals = new TaskExpenseJournal(path).Read(7, default).Rentals;
            Assert.Equal(2, rentals.Count);
            Assert.Equal(first, rentals["one"]);
            Assert.Equal(second, rentals["two"]);
            var free = LogReceipt("zero", "实付 0 TRX，确认报价 0 TRX");
            Assert.True(free.ConfirmedZeroQuote);
            LogReceipt("zero", "实付 0 TRX，确认报价 3 TRX");
            Assert.Equal(free, journal.Read(7, default).Rentals["zero"]);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false, "报价未记录，实付 6.812 TRX（2 单凭据）")]
    [InlineData(true, "已知报价 0 TRX（另有 1 单报价未记录），实付 6.812 TRX（2 单凭据）")]
    public void HistoryKeepsBothPaidAmountsAndDistinguishesAnExplicitZeroQuote(bool confirmedZero, string expected)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE Disbursements(Id INTEGER PRIMARY KEY,State INTEGER,CAddress TEXT,AmountSun INTEGER,CreatedUtc INTEGER,
                UpdatedUtc INTEGER,Error TEXT,FirstHash TEXT,SecondHash TEXT,FirstBroadcastUtc INTEGER,FirstConfirmedUtc INTEGER,SecondBroadcastUtc INTEGER);
            INSERT INTO Disbursements VALUES(7,$failed,'fixture',100000,10,11,'','','',0,0,0);
            CREATE TABLE TaskExpenseEvidence(TaskId INTEGER,Kind TEXT,Reference TEXT,Detail TEXT);
            INSERT INTO TaskExpenseEvidence VALUES(7,'rent','one','{"PaidSun":2700000}'),(7,'rent','two',$second);
            """;
        cmd.Parameters.AddWithValue("$failed", (int)DisbursementState.Failed);
        cmd.Parameters.AddWithValue("$second", confirmedZero
            ? """{"QuotedSun":0,"PaidSun":4112000,"ConfirmedZeroQuote":true}"""
            : """{"QuotedSun":0,"PaidSun":4112000}""");
        cmd.ExecuteNonQuery();
        cmd.CommandText = TaskTransferHistoryQuery.PageSql(false, false, false, hasExpense: true);
        cmd.Parameters.AddWithValue("$beforeTime", long.MaxValue);
        cmd.Parameters.AddWithValue("$beforeId", long.MaxValue);
        cmd.Parameters.AddWithValue("$take", 1);
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(expected, TaskExpenseStatement.FormatRentalSummary(reader.GetString(reader.GetOrdinal("RentEvidence"))));
    }

    [Theory]
    [InlineData("3000000:2700000|4500000:4112000", "预计 7.5 TRX，实付 6.812 TRX（2 单凭据）")]
    [InlineData("3000000:2700000|:4112000", "已知报价 3 TRX（另有 1 单报价未记录），实付 6.812 TRX（2 单凭据）")]
    [InlineData("3000000:0", "预计 3 TRX，实付 0 TRX（1 单凭据）")]
    [InlineData("3000000:", "预计 3 TRX，实付待核实（1 单凭据）")]
    [InlineData(":1000000|:", "报价未记录，已核实实付 1 TRX（另有 1 单实付待核实）（2 单凭据）")]
    [InlineData("", "")]
    public void SummarySeparatesKnownAmountsFromMissingEvidence(string evidence, string expected) =>
        Assert.Equal(expected, TaskExpenseStatement.FormatRentalSummary(evidence));
}
