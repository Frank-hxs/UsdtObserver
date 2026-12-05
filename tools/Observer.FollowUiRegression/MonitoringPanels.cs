#if MONITORING_EDITION
using System.IO;
using System.Net;
using System.Net.Http;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.FollowUiRegression;

internal static partial class Program
{
    private sealed class QuotaFixture : HttpMessageHandler
    {
        public bool Exhausted { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(Exhausted ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
            { Content = new StringContent(Exhausted ? "{\"error\":\"daily quota exceeded\"}" : "{}") });
    }
    private static async Task VerifyMonitoringPanelsAsync(ObserverStore store, string directory)
    {
        var file = Path.Combine(directory, "history.db");
        var archive = new DisbursementViewModel(file);
        await archive.Pages.RefreshAsync();
        Check(!File.Exists(file) && archive.Pages.Rows.Count == 0, "absent-history-stays-read-only");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString()))
        {
            db.Open(); using var seed = db.CreateCommand();
            seed.CommandText = """
                CREATE TABLE Disbursements(Id INTEGER PRIMARY KEY,CreatedUtc INTEGER,State INTEGER,AmountSun INTEGER,FirstHash TEXT,SecondHash TEXT);
                CREATE INDEX state_page ON Disbursements(State,Id DESC);
                WITH RECURSIVE nums(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM nums WHERE n<121)
                INSERT INTO Disbursements SELECT n,1000,CASE n%3 WHEN 0 THEN $done WHEN 1 THEN $cancel ELSE $pending END,123,'fixture','fixture' FROM nums;
                """;
            seed.Parameters.AddWithValue("$done", (int)DisbursementState.Completed);
            seed.Parameters.AddWithValue("$cancel", (int)DisbursementState.Cancelled);
            seed.Parameters.AddWithValue("$pending", (int)DisbursementState.AwaitingConfirmation);
            seed.ExecuteNonQuery();
        }
        await archive.Pages.FirstAsync(); var first = archive.Pages.Rows.Select(row => row.Id).ToArray();
        await archive.Pages.NextAsync(); var older = archive.Pages.Rows.Select(row => row.Id).ToArray();
        Check(first.Length == 50 && older.Length == 31 && first.Concat(older).All(id => id % 3 != 2), "completed-history-pages-without-pending-rows");
        archive.RequestShutdown();

        var fake = new QuotaFixture();
        using var http = new HttpClient(fake);
        var requests = new ReadOnlyRequestDispatcher(http);
        var shell = new ShellViewModel(store, new MonitorEngine(store, new ChainReader(http, requests), requests: requests));
        try
        {
            const string origin = "https://offline.example";
            for (int i = 0; i < 4; i++)
            {
                using var read = new HttpRequestMessage(HttpMethod.Get, origin + "/fixture/" + i);
                await requests.SendAsync(read, default, requestsPerSecond: 100, dailyWarningBudget: 5);
            }
            shell.SelectedTab = ShellTabs.Quality;
            Check(shell.HasQuotaWarning && shell.QuotaWarning.Contains("4 / 本机预算 5"), "80-percent-visible-without-real-provider-traffic");
            shell.SelectedTab = ShellTabs.Workbench;
            fake.Exhausted = true;
            using var denied = new HttpRequestMessage(HttpMethod.Get, origin + "/out");
            try { await requests.SendAsync(denied, default, requestsPerSecond: 100); }
            catch (SourceRequestException ex) when (ex.QuotaExhausted) { }
            for (var i = 0; i < 40 && !shell.QuotaWarning.Contains("额度已耗尽"); i++) await Task.Delay(10);
            Check(shell.SelectedTab == ShellTabs.Workbench && shell.QuotaWarning.Contains("额度已耗尽"), "provider-exhaustion-updates-global-banner-while-monitor-paused");
        }
        finally { await shell.ShutdownAsync(); }
    }
}
#endif
