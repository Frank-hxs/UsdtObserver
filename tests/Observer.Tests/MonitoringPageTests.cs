using System.Data.Common;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;
using Xunit.Abstractions;

namespace Observer.Tests;

public sealed class MonitoringPageTests(ITestOutputHelper output)
{
    private const long BaseId = 3000000000L;

    [Fact]
    public async Task SqlitePagesStayInOrderAcrossCommits()
    {
        var temp = Directory.CreateTempSubdirectory("observer-page-regression-");
        try
        {
            var store = new ObserverStore(Path.Combine(temp.FullName, "fixture.db"));
            store.Initialize();
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.DatabasePath, Pooling = false }.ToString());
            db.Open();
            await VerifyAsync(store, db);
        }
        finally { SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }

    [MySqlFact]
    public async Task MySqlPagesStayInOrderAcrossCommits()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var store = fixture.Monitor;
        store.Initialize();
        using var db = fixture.OpenNative(RelationalStoreRole.Monitor);
        await VerifyAsync(store, db);
    }

    [MySqlFact]
    public async Task DeepMySqlNotificationPageUsesTimeAndStateIndexes()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var store = fixture.Monitor;
        store.Initialize();
        await store.AddAsync(new("plan", "离线分页", Chain.Tron, "https://example.invalid", "contract", "address", 6, 1));
        using var db = fixture.OpenNative(RelationalStoreRole.Monitor);
        using var seed = db.CreateCommand();
        seed.CommandText = """
            INSERT INTO TransferAlerts(Id,WatchId,EventKey,Direction,Network,Decimals,Sender,Recipient,Amount,TxHash,TimeUtc,CreatedUtc,ReadUtc,State)
            WITH digits(n) AS (SELECT 0 UNION ALL SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 UNION ALL SELECT 4
                UNION ALL SELECT 5 UNION ALL SELECT 6 UNION ALL SELECT 7 UNION ALL SELECT 8 UNION ALL SELECT 9),
            numbers(i) AS (SELECT d.n*10000+c.n*1000+b.n*100+a.n*10+u.n FROM digits d CROSS JOIN digits c CROSS JOIN digits b CROSS JOIN digits a CROSS JOIN digits u WHERE d.n<2)
            SELECT 3000000000+i,'plan',CONCAT('key',i),'Out',2,6,'sender','recipient','1',CONCAT('tx',i),1000+(i DIV 6),500,
                IF(MOD(i,4)=0,0,800),ELT(1+MOD(i,3),'Active','Stopped','Historical') FROM numbers
            """;
        Assert.Equal(20000, await seed.ExecuteNonQueryAsync());
        using var stats = db.CreateCommand(); stats.CommandText = "ANALYZE TABLE TransferAlerts"; await stats.ExecuteNonQueryAsync();
        using var plan = db.CreateCommand();
        plan.CommandText = "EXPLAIN ANALYZE " + MySqlSqlDialect.GetPlan(ObserverStore.AlertPageSql(true, false)).CommandText;
        var cursor = new TransactionCursor(1000 + 2000 / 6, BaseId + 2000);
        plan.Parameters.AddWithValue("@time", cursor.TimeUtc); plan.Parameters.AddWithValue("@id", cursor.Id); plan.Parameters.AddWithValue("@take", 51);
        var tree = (string)(await plan.ExecuteScalarAsync())!;
        Assert.Contains("ix_alerts_state_unread_time", tree);
        Assert.DoesNotContain("Table scan on TransferAlerts", tree, StringComparison.OrdinalIgnoreCase);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var page = store.AlertPage(true, false, cursor, 51);
        Assert.Equal(51, page.Count); Assert.All(page, row => Assert.True(row.Id < cursor.Id));
        output.WriteLine($"MySQL scratch fixture · 20,000 notifications · deep cursor · {page.Count} rows · {watch.Elapsed.TotalMilliseconds:F1} ms");
        output.WriteLine(tree);
    }

    private static async Task VerifyAsync(ObserverStore store, DbConnection db)
    {
        var watch = new MonitorConfig("page-fixture", "分页测试", Chain.Tron, "https://example.invalid", "contract", "address", 6, 1);
        await store.AddAsync(watch);
        Assert.Equal(watch.Contract, store.FirstWatchContract(Chain.Tron));
        Assert.Null(store.FirstWatchContract(Chain.Ethereum));
        for (int i = 0; i < 3; i++)
        {
            var config = watch with { Id = $"health-{i}", Address = $"address-{i}" };
            await store.AddAsync(config);
            await store.EnsureAddressScopeAsync([config], default);
        }
        var allScopes = store.AddressQualityPage("", 10);
        var firstScopes = store.AddressQualityPage("", 2);
        Assert.Equal(2, firstScopes.Count);
        Assert.Equal(allScopes.Select(row => row.ScopeId), firstScopes.Concat(store.AddressQualityPage(firstScopes[^1].ScopeId, 10)).Select(row => row.ScopeId));

        using (var transaction = db.BeginTransaction())
        {
            for (int i = 1; i <= 121; i++) Insert(db, transaction, i);
            transaction.Commit();
        }
        var risk = store.RiskEvidencePage(long.MaxValue, 50);
        var notices = store.NoticePage(long.MaxValue, 50);
        Assert.Equal(50, risk.Count); Assert.Equal(50, notices.Count);
        Assert.Equal(BaseId + 121, risk[0].Id); Assert.Equal(risk.Select(r => r.Id), notices.Select(r => r.Id));
        using (var transaction = db.BeginTransaction()) { Insert(db, transaction, 122); transaction.Commit(); }
        var remainingRisks = store.RiskEvidencePage(risk[^1].Id, 100);
        var remainingNotices = store.NoticePage(notices[^1].Id, 100);
        var original = Enumerable.Range(1, 121).Reverse().Select(i => BaseId + i).ToArray();
        Assert.Equal(original, risk.Concat(remainingRisks).Select(r => r.Id));
        Assert.Equal(original, notices.Concat(remainingNotices).Select(r => r.Id));
        Assert.Equal(BaseId + 122, store.NoticePage(long.MaxValue, 1)[0].Id);
        foreach (bool unread in new[] { false, true })
        foreach (bool historical in new[] { false, true })
        {
            List<long> actual = [];
            var cursor = new TransactionCursor(long.MaxValue, long.MaxValue);
            while (true)
            {
                var page = store.AlertPage(unread, historical, cursor, 13);
                if (page.Count == 0) break;
                Assert.True(actual.Count < 130);
                actual.AddRange(page.Select(row => row.Id));
                cursor = new(page[^1].TimeUtc, page[^1].Id);
            }
            var expected = Enumerable.Range(1, 122).Reverse().Where(i => (historical || i % 4 != 0) && (!unread || i % 3 != 0)).Select(i => BaseId + i);
            Assert.Equal(expected, actual);
        }
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => store.NoticePage(long.MaxValue, 1, cancelled.Token));
    }

    private static void Insert(DbConnection db, DbTransaction transaction, int index)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO NotificationHistory(Id,MonitorId,Kind,AnchorUtc,DeadlineUtc,CoveredHeight,Message,State,CreatedUtc)
                VALUES(@id,'page-fixture','fixture',@id,@id,1,'sample','Active',1000);
            INSERT INTO RiskEvidence(Id,MonitorId,ReferenceAddress,ObservedAddress,RuleVersion,SuffixLength,Level,Explanation,EvidenceJson,CoveredHeight,State,UpdatedUtc)
                VALUES(@id,'page-fixture','fixture',@tag,'test',0,'info','sample','{}',1,'Active',1000);
            INSERT INTO TransferAlerts(Id,WatchId,EventKey,Direction,Network,Decimals,Sender,Recipient,Amount,TxHash,TimeUtc,CreatedUtc,ReadUtc,State)
                VALUES(@id,'page-fixture',@tag,'Out',2,6,'sender','recipient','1',@tag,@time,1000,@read,@state);
            """;
        void Parameter(string name, object value)
        {
            var parameter = cmd.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; cmd.Parameters.Add(parameter);
        }
        Parameter("@id", BaseId + index); Parameter("@tag", $"fixture-{index}");
        Parameter("@time", 1000 + index / 16); Parameter("@read", index % 3 == 0 ? 500 : 0);
        Parameter("@state", (index % 4) switch { 0 => "Historical", 1 => "Active", 2 => "Invalidated", _ => "Stopped" });
        cmd.ExecuteNonQuery();
    }
}
