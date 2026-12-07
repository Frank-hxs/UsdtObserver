using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class TaskTransferHistoryOrderTests
{
    [Fact]
    public void ExistingLedgerGetsItsHistoryIndexWhenFirstViewed()
    {
        var path = Path.Combine(Path.GetTempPath(), $"task-history-index-{Guid.NewGuid():N}.db");
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
            using (var setup = new SqliteConnection(connection.ToString()))
            {
                setup.Open();
                using var schema = setup.CreateCommand();
                schema.CommandText = "CREATE TABLE Disbursements(Id INTEGER PRIMARY KEY,State INTEGER,UpdatedUtc INTEGER,CreatedUtc INTEGER)";
                schema.ExecuteNonQuery();
            }
            connection.Mode = SqliteOpenMode.ReadOnly;
            using var reader = new SqliteConnection(connection.ToString());
            reader.Open();
            Assert.True(TaskTransferHistoryQuery.PrepareIndex(reader, default));
            Assert.True(TaskTransferHistoryQuery.PrepareIndex(reader, default));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LatestUpdateFirstAcrossPagesAndLegacyRows(bool audit)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE Disbursements(Id INTEGER PRIMARY KEY,State INTEGER,CAddress TEXT,AmountSun INTEGER,UpdatedUtc INTEGER,
                CreatedUtc INTEGER,Error TEXT,FirstHash TEXT,SecondHash TEXT,FirstBroadcastUtc INTEGER,FirstConfirmedUtc INTEGER,SecondBroadcastUtc INTEGER);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = TaskTransferHistoryQuery.IndexSql;
        cmd.ExecuteNonQuery();
        if (audit)
        {
            cmd.CommandText = TaskWalletAudit.Schema + "ALTER TABLE Disbursements ADD COLUMN FeeHash TEXT DEFAULT '';";
            cmd.ExecuteNonQuery();
        }
        using var seed = db.CreateCommand();
        seed.CommandText = """
            INSERT INTO Disbursements(Id,State,CAddress,AmountSun,UpdatedUtc,CreatedUtc,Error,FirstHash,SecondHash,
               FirstBroadcastUtc,FirstConfirmedUtc,SecondBroadcastUtc)
            VALUES (1,$history,'a',1,400,5,'','','',0,0,0),(2,$history,'b',1,200,10,'','','',0,0,0),
              (3,$history,'c',1,0,300,'','','',0,0,0),(4,$history,'d',1,200,20,'','','',0,0,0),
              (5,$other,'e',1,500,30,'','','',0,0,0)
            """;
        seed.Parameters.AddWithValue("$history", (int)DisbursementState.Failed);
        seed.Parameters.AddWithValue("$other", (int)DisbursementState.AwaitingConfirmation);
        seed.ExecuteNonQuery();
        if (audit)
        {
            cmd.CommandText = "INSERT INTO TaskWalletChecks(TaskId,Address,FirstUtc,LastUtc) VALUES(1,'payer',1,2)";
            cmd.ExecuteNonQuery();
        }
        var sql = TaskTransferHistoryQuery.PageSql(audit, false, audit);
        cmd.Parameters.AddWithValue("$beforeTime", long.MaxValue);
        cmd.Parameters.AddWithValue("$beforeId", long.MaxValue);
        cmd.Parameters.AddWithValue("$take", 3);
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        using (var plan = cmd.ExecuteReader())
        {
            var steps = new List<string>();
            while (plan.Read()) steps.Add(plan.GetString(3));
            Assert.Contains(steps, step => step.Contains("ix_disbursements_history_time", StringComparison.Ordinal));
        }
        cmd.CommandText = sql;
        List<(long Id, long Time)> Page()
        {
            var rows = new List<(long, long)>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                rows.Add((reader.GetInt64(0), reader.GetInt64(4)));
                if (audit && reader.GetInt64(0) == 1) Assert.Equal("payer", TaskWalletAudit.Read(reader, 21)?.Address);
            }
            return rows;
        }
        var first = Page();
        Assert.Equal(new[] { (1L, 400L), (3L, 300L), (4L, 200L) }, first);
        cmd.Parameters["$beforeTime"].Value = first[^1].Time;
        cmd.Parameters["$beforeId"].Value = first[^1].Id;
        Assert.Equal((2L, 200L), Assert.Single(Page()));
    }

    [Fact]
    public void StateFilterKeepsOnlyTheSelectedGroup()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE Disbursements(Id INTEGER PRIMARY KEY,State INTEGER,CAddress TEXT,AmountSun INTEGER,UpdatedUtc INTEGER,
                CreatedUtc INTEGER,Error TEXT,FirstHash TEXT,SecondHash TEXT,FirstBroadcastUtc INTEGER,FirstConfirmedUtc INTEGER,SecondBroadcastUtc INTEGER);
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = """
            INSERT INTO Disbursements(Id,State,CAddress,AmountSun,UpdatedUtc,CreatedUtc,Error,FirstHash,SecondHash,FirstBroadcastUtc,FirstConfirmedUtc,SecondBroadcastUtc)
            VALUES (1,$done,'a',1,100,0,'','','',0,0,0),(2,$failed,'b',1,90,0,'','','',0,0,0),
                   (3,$first,'c',1,80,0,'','','',0,0,0),(4,$manual,'d',1,70,0,'','','',0,0,0);
            """;
        cmd.Parameters.AddWithValue("$done", (int)DisbursementState.Completed);
        cmd.Parameters.AddWithValue("$failed", (int)DisbursementState.Failed);
        cmd.Parameters.AddWithValue("$first", (int)DisbursementState.FirstPending);
        cmd.Parameters.AddWithValue("$manual", (int)DisbursementState.ManualReview);
        cmd.ExecuteNonQuery();
        List<long> Read(long? _, int take, IReadOnlyList<DisbursementState>? states)
        {
            using var read = db.CreateCommand();
            read.CommandText = TaskTransferHistoryQuery.PageSql(false, false, false, states);
            read.Parameters.AddWithValue("$beforeTime", long.MaxValue);
            read.Parameters.AddWithValue("$beforeId", long.MaxValue);
            read.Parameters.AddWithValue("$take", take);
            using var reader = read.ExecuteReader();
            var ids = new List<long>();
            while (reader.Read()) ids.Add(reader.GetInt64(0));
            return ids;
        }
        Assert.Equal([1L, 2L, 3L, 4L], Read(null, 10, null));
        Assert.Equal([1L], Read(null, 10, [DisbursementState.Completed]));
        Assert.Equal([2L], Read(null, 10, [DisbursementState.Failed, DisbursementState.InsufficientFunds]));
        Assert.Equal([3L], Read(null, 10, [DisbursementState.Paying, DisbursementState.FirstPending, DisbursementState.SecondPending]));
        Assert.Equal([4L], Read(null, 10, [DisbursementState.ManualReview]));
    }
}
