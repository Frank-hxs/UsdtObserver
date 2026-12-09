using System.IO;
using System.Net.Http;
using System.Windows;
using Observer.Infrastructure;
namespace Observer.Desktop;

public partial class App : Application
{
    private static readonly ApplicationPaths Paths = new(AppContext.BaseDirectory);
    private Mutex? _mutex;
    private HttpClient? _http;
    private ReadOnlyRequestDispatcher? _readOnlyRequests;
    private DesktopNotificationService? _notifications;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--database-settings"))
        {
            // This editor only saves pending settings. It may run alongside the monitor.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                PrepareRuntimeDirectories();
                var configuration = Paths.MySqlConfigurationPath;
                new MySqlSettingsWindow(configuration, ReadWalletMode(configuration)).ShowDialog();
            }
            catch (Exception exception)
            {
                Log(exception);
                MessageBox.Show("数据库设置未能打开，请检查配置文件及目录权限。", "澄镜");
            }
            Shutdown(); return;
        }
        _mutex = new Mutex(true, "Local\\UsdtObserver.Desktop", out var created);
        if (!created) { MessageBox.Show("澄镜已经在运行。"); Shutdown(); return; }
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var sessionStartUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var startupStage = "准备程序目录";
        try
        {
            PrepareRuntimeDirectories();
            var databasePath = Paths.MonitoringDatabasePath;
            var mySqlProfile = Paths.MySqlConfigurationPath;
            startupStage = "连接 MySQL 数据库";
            var startup = await OpenDatabaseAsync(mySqlProfile, databasePath);
            if (startup == null) { Shutdown(); return; }
            var store = startup.Store;
            store.BeginLiveSession(sessionStartUtc);
            LogActivity($"启动监控会话 · 仅扫描 {DateTimeOffset.FromUnixTimeMilliseconds(sessionStartUtc).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff zzz} 以来的交易");
            startupStage = "创建监控界面";
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 32 * 1024 * 1024 };
            var requests = _readOnlyRequests = new ReadOnlyRequestDispatcher(_http, Path.Combine(Paths.DataDirectory, "api-usage.json"));
            var chain = new ChainReader(_http, requests, store.Connection);
            var accounts = new TronAddressHistoryReader(requests, chain, store.Connection);
            var vm = new ShellViewModel(store, new MonitorEngine(store, chain, accounts, requests), chain,
                configurationPath: Paths.MySqlConfigurationPath, walletHistory: accounts);
            if (startup.PendingDeferred)
                vm.SetDatabaseStartupWarning("待生效数据库配置未能通过启动检查，本次继续使用原连接。待生效文件已保留，可在数据库设置中修正后重启。");
            MainWindow = new MainWindow(vm);
            ShutdownMode = ShutdownMode.OnLastWindowClose;
            MainWindow.Show();
            await vm.InitializeAsync();
            if (!MainWindow.IsLoaded || vm.IsShuttingDown) return;
            _notifications = new DesktopNotificationService(vm.Notifications, () =>
            {
                MainWindow.WindowState = WindowState.Normal; MainWindow.Show(); MainWindow.Activate(); vm.SelectedTab = 4;
            });
        }
        catch (Exception ex)
        {
            Log(ex);
            MessageBox.Show($"启动未完成：{startupStage}。\n错误类型：{ex.GetType().Name}\n请确保程序目录可写。\n诊断日志：{Paths.DiagnosticLogPath}", "澄镜");
            Shutdown(1);
        }
    }

    private static void PrepareRuntimeDirectories()
    {
        Paths.EnsureRuntimeDirectories();
        Paths.MigrateLegacyConfiguration(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsdtObserver"));
    }

    private static bool ReadWalletMode(string profilePath)
    {
        try
        {
            return File.Exists(profilePath)
                ? MySqlStorageConfiguration.ReadOptions(profilePath).WalletPrivateKeysPlaintext : true;
        }
        catch (Exception exception) { Log(exception); return true; }
    }

    private static async Task<MySqlMonitoringStartupResult?> OpenDatabaseAsync(string profilePath, string databasePath)
    {
        while (true)
        {
            try
            {
                // Startup owns the single-instance mutex. No stores, engine or wallet worker exist yet.
                return await MySqlMonitoringStartup.OpenAsync(profilePath, databasePath,
                    Paths.CatalogDatabasePath, Paths.WalletDatabasePath);
            }
            catch (Exception exception)
            {
                Log(exception);
                var dialog = new MySqlSettingsWindow(profilePath, ReadWalletMode(profilePath),
                    "数据库配置尚未就绪或连接失败，请检查连接并保存。当前数据未被迁移或覆盖；取消将退出程序。");
                if (dialog.ShowDialog() != true) return null;
            }
        }
    }
    private static readonly object DiagnosticGate = new();
    public static void Log(Exception ex) => AppendDiagnostic($"{ex.GetType().Name} {ex.StackTrace}");
    internal static void LogActivity(string line)
    {
        try
        {
            lock (DiagnosticGate)
            {
                Directory.CreateDirectory(Paths.LogsDirectory);
                var file = Path.Combine(Paths.LogsDirectory, "activity.log");
                if (File.Exists(file) && new FileInfo(file).Length >= 4 * 1024 * 1024)
                    File.Move(file, file + ".1", true);
                File.AppendAllText(file, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {line}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (TaskExpenseJournal.TryReadRentalEntry(line, out var taskId, out var charge))
        {
            // Retain the settled order after the activity log rotates. Only the history view reads this archive.
            try { new TaskExpenseJournal(Path.Combine(Paths.DataDirectory, "disbursements.db")).SaveLoggedRental(taskId, charge); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
            { Log(ex); }
        }
    }
    internal static void LogShutdown(string stage, TimeSpan elapsed) =>
        AppendDiagnostic(FormattableString.Invariant($"shutdown stage={stage} elapsedMs={elapsed.TotalMilliseconds:0}"));
    internal static void LogWalletExit(WalletWorkerExit exit) => AppendDiagnostic(FormattableString.Invariant(
        $"wallet-stop run={exit.RunId} durationSeconds={exit.DurationSeconds} request={Field(exit.StopRequest)} code={Field(exit.Code)} cause={Field(exit.Cause)} mysql={exit.MySqlNumber?.ToString() ?? "-"} exitCode={exit.ExitCode?.ToString() ?? "-"} countVerified={exit.CountVerified}"));
    private static string Field(string value) => value.Length == 0 ? "-" : value;
    private static void AppendDiagnostic(string line)
    {
        try
        {
            lock (DiagnosticGate)
            {
                Directory.CreateDirectory(Paths.LogsDirectory);
                File.AppendAllText(Paths.DiagnosticLogPath, $"{DateTimeOffset.UtcNow:O} {line}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    protected override void OnExit(ExitEventArgs e) { _notifications?.Dispose(); _readOnlyRequests?.SaveUsage(); _http?.Dispose(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _mutex?.Dispose(); base.OnExit(e); }
}
