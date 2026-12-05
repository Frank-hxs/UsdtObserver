using System.Diagnostics;
using System.Text.Json;
using Observer.Core;
using Observer.Infrastructure;

if (args.Length == 2 && args[0] == "--follow-inspect")
{
    TronAddress.ToHex(args[1]);
    var inspectStore = new ObserverStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsdtObserver", "observer.db"));
    using var inspectDb = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsdtObserver", "observer.db"), Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly }.ToString());
    inspectDb.Open(); using var inspectCmd = inspectDb.CreateCommand(); inspectCmd.CommandText = "SELECT Id,DataId,StartBlock FROM AddressScopes WHERE Address=$address"; inspectCmd.Parameters.AddWithValue("$address", args[1]);
    string scopeId, dataId; long start;
    using (var r = inspectCmd.ExecuteReader()) { if (!r.Read()) throw new InvalidOperationException("No saved scope"); scopeId = r.GetString(0); dataId = r.GetString(1); start = r.GetInt64(2); }
    var inspectConfig = inspectStore.CaptureConfigs().Single(c => c.Id == dataId) with { Address = args[1], StartBlock = start };
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) }; var requests = new ReadOnlyRequestDispatcher(http);
    var chain = new ChainReader(http, requests, inspectStore.Connection); var reader = new TronAddressHistoryReader(requests, chain, inspectStore.Connection);
    try
    {
        var head = await chain.GetHeadAsync(inspectConfig, default);
        var tip = await chain.ReadHeaderAsync(inspectConfig, head, default);
        var boundary = await chain.ReadHeaderAsync(inspectConfig, head - inspectConfig.Confirmations, default);
        var scope = inspectStore.AddressScope(scopeId);
        if (scope.BoundaryHeight > 0) await chain.ReadHeaderAsync(inspectConfig, scope.BoundaryHeight, default);
        var from = Math.Max(scope.StartUtc, scope.CoveredUtc - 120000);
        var window = inspectStore.PendingAddressWindow(scopeId, inspectConfig) ?? new AddressWindow(scopeId, inspectConfig, from, Math.Min(boundary.TimeUtc - 30000, Math.Max(scope.StartUtc, scope.CoveredUtc) + 300000), boundary.Height, boundary.Hash, null);
        var page = await reader.ReadPageAsync(window, default); Console.WriteLine(JsonSerializer.Serialize(new { page.SourceRows, Verified = page.Events.Count, HasNext = page.NextFingerprint != null }));
    }
    catch (Exception ex) { Console.WriteLine(ex.GetType().Name); Console.WriteLine(ex.StackTrace); Environment.ExitCode = 2; }
    return;
}

if (args.Contains("--health"))
{
    var healthPath = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsdtObserver", "observer.db");
    using var healthDb = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = healthPath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly }.ToString());
    healthDb.Open();
    foreach (var sql in new[] { "SELECT sqlite_version()", "PRAGMA quick_check", "PRAGMA foreign_key_check", "SELECT State,LastSuccessUtc,CoveredUtc,LastError FROM AddressScopes" })
    {
        using var query = healthDb.CreateCommand(); query.CommandText = sql;
        try
        {
            using var rows = query.ExecuteReader(); var result = new List<object[]>();
            while (rows.Read()) { var row = new object[rows.FieldCount]; rows.GetValues(row); result.Add(row); }
            Console.WriteLine(JsonSerializer.Serialize(new { Query = sql, Result = result }));
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { Query = sql, ErrorCode = ex.SqliteErrorCode }));
            Environment.ExitCode = 2;
        }
    }
    return;
}
if (args.Length == 3 && args[0] == "--upgrade-copy")
{
    var sourcePath = Path.GetFullPath(args[1]); var destinationPath = Path.GetFullPath(args[2]);
    if (!File.Exists(sourcePath) || File.Exists(destinationPath)) throw new InvalidOperationException("需要已有来源与不存在的目标文件");
    using (var sourceDb = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = sourcePath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly }.ToString()))
    using (var destinationDb = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = destinationPath }.ToString()))
    {
        sourceDb.Open(); destinationDb.Open(); sourceDb.BackupDatabase(destinationDb);
    }
    var copiedStore = new ObserverStore(destinationPath); copiedStore.ValidateIntegrity(); copiedStore.Initialize(); copiedStore.ValidateIntegrity();
    Console.WriteLine(JsonSerializer.Serialize(new { Mode = "Validated migration copy", Watches = copiedStore.Configs().Count, HasTronConnection = copiedStore.Connection(Chain.Tron) != null }));
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    return;
}

if (args.Length == 2 && args[0] == "--verify-transaction")
{
    var source = new ObserverStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsdtObserver", "observer.db"));
    var timer = Stopwatch.StartNew();
    var slice = source.SearchTransactions(new TransactionSearch(args[1], TransactionField.Hash, TextMatch.Exact, WatchId: ""));
    Console.WriteLine(JsonSerializer.Serialize(new { Mode = "Read-only transaction search", Matches = slice.Rows.Count, Rows = slice.Rows.Select(r => new { r.Hash, r.Amount, r.Time, r.Height }), ElapsedMs = timer.Elapsed.TotalMilliseconds }));
    return;
}

var config = new MonitorConfig("diagnostic", "离线基准", Chain.Tron, "https://api.trongrid.io", "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", TronAddress.FromHex("41" + new string('1', 40)), 6, 100);
if (args.Contains("--address-smoke"))
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    var requests = new ReadOnlyRequestDispatcher(http);
    NodeConnection? Connection(Chain network) => new(network, config.Endpoint, "", RequestsPerSecond: 1);
    var chain = new ChainReader(http, requests, Connection);
    var accounts = new TronAddressHistoryReader(requests, chain, Connection);
    var head = await chain.GetHeadAsync(config, default);
    var boundary = await chain.ReadHeaderAsync(config, head - 20, default);
    // Public example from TRON's official history documentation; no user data or keys.
    var target = config with { Address = "TJmmqjb1DK9TTZbQXzRQ2AuA94z4gKAPFh", StartBlock = 1 };
    AddressHistoryPage page;
    try
    {
        page = await accounts.ReadPageAsync(new("smoke", target, 1785406889999, 1785406890001, boundary.Height, boundary.Hash, null), default);
    }
    catch (SourceRequestException ex)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { Mode = "TRON targeted address smoke", Status = "ProviderLimited", HttpStatus = (int?)ex.StatusCode, RetryAfterSeconds = ex.RetryAfter?.TotalSeconds }));
        Environment.ExitCode = 2; return;
    }
    Console.WriteLine(JsonSerializer.Serialize(new { Mode = "TRON targeted address read-only smoke", page.SourceRows, VerifiedEvents = page.Events.Count, HasNextPage = page.NextFingerprint != null, Requests = requests.Snapshot().Sum(r => r.Requests), Timestamp = DateTimeOffset.UtcNow }));
    return;
}
if (args.Contains("--smoke"))
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    var reader = new ChainReader(http);
    var head = await reader.GetHeadAsync(config, default);
    var batch = await reader.ReadBlockAsync(config, head - 20, default);
    Console.WriteLine(JsonSerializer.Serialize(new { Mode = "TRON read-only public smoke", Head = head, Height = batch.Height, batch.Hash, EventCount = batch.Events.Count, Timestamp = DateTimeOffset.UtcNow }));
    return;
}
var count = args.Length > 0 ? int.Parse(args[0]) : 100000;
if (count is < 1000 or > 10000000) throw new ArgumentOutOfRangeException(nameof(count));
var dir = Path.Combine(Path.GetTempPath(), "ObserverBenchmark", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
var path = Path.Combine(dir, "benchmark.db");
var store = new ObserverStore(path); store.Initialize(); await store.AddAsync(config);
var clock = Stopwatch.StartNew(); var height = 100L;
for (var offset = 0; offset < count; offset += 1000, height++)
{
    var events = Enumerable.Range(offset, Math.Min(1000, count - offset)).Select(i => new Transfer($"bench:{i}", config.Id, height, $"hash{height}", $"tx{i}", 0, config.Address, TronAddress.FromHex("41" + i.ToString("x40")), "1000000", height * 1000)).ToArray();
    await store.CommitAsync(config, new(height, $"hash{height}", $"hash{height - 1}", height * 1000, events), default);
}
clock.Stop();
var timings = new List<double>();
for (var i = 0; i < 20; i++) { var timer = Stopwatch.StartNew(); store.Recent(); timer.Stop(); timings.Add(timer.Elapsed.TotalMilliseconds); }
using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT sqlite_version()"; var version = cmd.ExecuteScalar();
Console.WriteLine(JsonSerializer.Serialize(new { Mode = "Synthetic local actual store", Count = count, Seconds = clock.Elapsed.TotalSeconds, EventsPerSecond = count / clock.Elapsed.TotalSeconds, RecentPageP95Ms = timings.Order().ElementAt(18), DatabaseBytes = new FileInfo(path).Length, SqliteVersion = version, Database = path, Runtime = Environment.Version.ToString(), PeakWorkingSet = Process.GetCurrentProcess().PeakWorkingSet64 }));

