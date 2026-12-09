using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed partial class ShellViewModel : INotifyPropertyChanged
{
    private readonly ObserverStore _store;
    private readonly MonitorEngine _engine;
    private readonly MonitorSnapshotQueue _monitorSnapshots;
    private readonly System.Windows.Threading.DispatcherTimer _quotaTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly IChainReader? _probe;
    private readonly string? _configurationPath;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private Task? _refreshWorker;
    private Task? _startup, _shutdown;
    private Task _shutdownCallbacks = Task.CompletedTask;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private bool _shutdownRequested;
    private bool _refreshing;
    private bool _running;
    private string _status = "准备就绪 · 添加监控地址后即可启动";
    public string Status { get => _status; private set { _status = value; Changed(); } }
    public string RunState => _running ? "自动运行中" : "已暂停";
    public int MonitorCount => Monitors.Count;
    public ObservableCollection<MonitorTaskRow> Monitors { get; } = [];
    public TransactionBrowserViewModel Transactions { get; }
    public NotificationCenterViewModel Notifications { get; }
    public FollowTrackingViewModel Follow { get; }
    public PriorityObservationViewModel PriorityObservations { get; }
    public OwnWalletCatalogViewModel WalletCatalog { get; }
    public WalletGenerationViewModel WalletGeneration { get; }
    public MainWalletViewModel MainWallets { get; }
    public WalletTransferHistoryViewModel WalletTransfers { get; }
    public ICommand OpenMainWalletCommand { get; }
    public DisbursementViewModel Disbursements { get; }
    public string DatabaseLocation => StorageBackend.Location(_store.DatabasePath);
    public string ApplicationVersion
    {
        get
        {
            var assembly = typeof(ShellViewModel).Assembly;
            var version = assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version;
            return "当前版本 · " + (Version.TryParse(version, out var release) ? release : assembly.GetName().Version)?.ToString(3);
        }
    }
    private int _selectedTab;
    public int SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (_selectedTab == value) return;
            if (_selectedTab == ShellTabs.Priority) PriorityObservations.Deactivate();
            if (_selectedTab == ShellTabs.Risks) RiskPages.Cancel();
            if (_selectedTab == ShellTabs.Notices) NoticePages.Cancel();
            if (_selectedTab == ShellTabs.Quality) HealthPages.Cancel();
            if (_selectedTab == ShellTabs.WalletTransfers) WalletTransfers.SetVisible(false);
            if (_selectedTab == ShellTabs.ReceiptWatch) WalletTransfers.ReceiptObservation.SetVisible(false);
            if (_selectedTab == ShellTabs.Follow) Follow.Cancel();
            Notifications.SetVisible(value == ShellTabs.Notifications);
            _selectedTab = value; Changed();
            if (_shutdownRequested || CleanupRunning) return;
            if (value == ShellTabs.Follow) _ = RefreshFollowPanelAsync();
            if (value == ShellTabs.Priority) _ = PriorityObservations.ActivateAsync();
            if (value is ShellTabs.MainWallets or ShellTabs.Disbursement) MainWallets.RefreshOutgoingWhenVisible();
            if (value == ShellTabs.Disbursement) Disbursements.OnTabActivated();
            if (value == ShellTabs.WalletTransfers) WalletTransfers.SetVisible(true);
            if (value == ShellTabs.ReceiptWatch) WalletTransfers.ReceiptObservation.SetVisible(true);
            if (value == ShellTabs.Risks) _ = RiskPages.RefreshAsync();
            if (value == ShellTabs.Notices) _ = NoticePages.RefreshAsync();
            if (value == ShellTabs.Quality) { UpdateRequestHealth(); _ = HealthPages.RefreshAsync(); }
        }
    }
    public ICommand OpenNotificationsCommand { get; }
    public ICommand ViewAlertTransactionCommand { get; }
    public LocalListPage<MonitorTaskRow> TaskPages { get; }
    public CursorList<RiskRow,long> RiskPages { get; }
    public CursorList<NoticeRow,long> NoticePages { get; }
    public CursorList<AddressQualityRow,string> HealthPages { get; }
    public LocalListPage<RequestQualityRow> NodePages { get; }
    public IReadOnlyList<RiskRow> Risks => RiskPages.Rows;
    public IReadOnlyList<NoticeRow> Notices => NoticePages.Rows;
    public IReadOnlyList<AddressQualityRow> AddressHealth => HealthPages.Rows;
    public ObservableCollection<RequestQualityRow> RequestHealth { get; } = [];
    public int PendingTaskCount => AddressHealth.Count(r => r.State != "索引窗已完成");
    public long RequestCount => RequestHealth.Sum(r => r.Requests);
    public string QuotaWarning { get; private set; } = "";
    public bool HasQuotaWarning => QuotaWarning.Length > 0;
    public ICommand AddCommand { get; }
    public ICommand NodeSettingsCommand { get; }
    public ICommand EditCommand { get; }
    public ICommand DeleteCommand { get; }
    public bool HasSelectedMonitor => SelectedMonitor != null;
    private MonitorTaskRow? _selectedMonitor;
    public MonitorTaskRow? SelectedMonitor { get => _selectedMonitor; set { _selectedMonitor = value; Changed(); Changed(nameof(HasSelectedMonitor)); Changed(nameof(MonitorDetails)); } }
    public string MonitorDetails => SelectedMonitor is not { } row ? "选中任务可查看完整钱包地址与同步详情。" : $"钱包：{row.Address}\n{row.Detail} · 确认参考高度 {row.Cursor} · 链头 {row.Head}";
    private RiskRow? _selectedRisk;
    public RiskRow? SelectedRisk { get => _selectedRisk; set { _selectedRisk = value; Changed(); Changed(nameof(SelectedRiskEvidence)); } }
    public string SelectedRiskEvidence
    {
        get
        {
            if (SelectedRisk == null) return "选择一条风险线索，查看完整地址、规则版本、交易哈希和覆盖边界。";
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(SelectedRisk.Evidence);
                return System.Text.Json.JsonSerializer.Serialize(doc.RootElement, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            }
            catch (System.Text.Json.JsonException) { return "证据格式异常，无法展示；请保留诊断数据。"; }
        }
    }
    public HistoryRetentionViewModel HistoryRetention { get; }
    private async Task RefreshRetainedViewAsync(DataClearScope scope)
    {
        if (_shutdownRequested || CleanupRunning) return;
        if (SelectedTab == ShellTabs.Risks && scope.HasFlag(DataClearScope.Risks)) await RiskPages.RefreshAsync();
        if (SelectedTab == ShellTabs.Notices && scope.HasFlag(DataClearScope.Observations)) await NoticePages.RefreshAsync();
        if (SelectedTab == ShellTabs.Notifications && scope.HasFlag(DataClearScope.Notifications)) await Notifications.RefreshAsync();
    }
    public ICommand ExportRiskCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand BackupCommand { get; }
    public ShellViewModel(ObserverStore store, MonitorEngine engine, IChainReader? probe = null,
        OwnWalletCatalogStore? walletCatalog = null, string? configurationPath = null, IAddressHistoryReader? walletHistory = null)
    {
        _store = store; _engine = engine; _probe = probe;
        // CatFee 无感能量节点配置来自「设置与维护 → CatFee 能量租赁」里保存的节点域名/密钥。
        try
        {
            new CatFeeNodeCredential(new ApplicationPaths(AppContext.BaseDirectory).ConfigurationDirectory).Read().Apply();
            App.LogActivity(DirectPaymentService.SeamlessEndpoint is { Length: > 0 }
                ? "无感节点 · 已启用（免费带宽不足时带宽费由平台承担）"
                : "无感节点 · 未配置（主钱包需自备每笔约 0.35 TRX 带宽费，否则广播会被节点拒绝）");
        }
        catch (Exception ex) when (ex is RentalIssue or System.IO.IOException or UnauthorizedAccessException)
        {
            DirectPaymentService.ConfigureSeamlessNode(null, null);
            App.LogActivity("无感节点 · 配置读取失败：" + ex.Message);
        }
        TaskPages = new(Monitors, 50); NodePages = new(RequestHealth, 10);
        Monitors.CollectionChanged += (_, _) => TaskPages.Refresh();
        RiskPages = new(long.MaxValue, (key, take, ct) => Task.Run(() => store.RiskEvidencePage(key, take, ct), ct), row => row.Id, Report);
        NoticePages = new(long.MaxValue, (key, take, ct) => Task.Run(() => store.NoticePage(key, take, ct), ct), row => row.Id, Report);
        HealthPages = new("", (key, take, ct) => Task.Run(() => store.AddressQualityPage(key, take, ct), ct), row => row.ScopeId, Report);
        long? selectedRiskId = null;
        RiskPages.Applying += () => selectedRiskId = SelectedRisk?.Id;
        RiskPages.Applied += () => { Changed(nameof(Risks)); SelectedRisk = Risks.FirstOrDefault(r => r.Id == selectedRiskId); };
        NoticePages.Applied += () => Changed(nameof(Notices));
        HealthPages.Applied += () => { Changed(nameof(AddressHealth)); Changed(nameof(PendingTaskCount)); };
        if (engine.ReadOnlyRequests != null)
        {
            engine.ReadOnlyRequests.QuotaChanged += OnQuotaChanged;
            _quotaTimer.Tick += (_, _) => UpdateRequestHealth();
            _quotaTimer.Start();
        }
        _configurationPath = configurationPath == null ? null : System.IO.Path.GetFullPath(configurationPath);
        Transactions = new(store); Notifications = new(store); Follow = new(store); InitializeFollowCommands();
        HistoryRetention = new(store);
        HistoryRetention.Pruned += RefreshRetainedViewAsync;
        PriorityObservations = new(store, ShowPriorityPathAsync);
        var publicCatalog = walletCatalog ?? new OwnWalletCatalogStore(
            System.IO.Path.Combine(System.IO.Path.GetDirectoryName(store.DatabasePath)!, "Wallets", "catalog.db"),
            store.DatabasePath);
        // 地址库查找：命中后按跨分片（含旧版基础钱包库）读取私钥并显示。
        var catalogVaultPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(publicCatalog.DatabasePath)!, "wallet-vault.db");
        WalletCatalog = new(publicCatalog, (address, token) =>
            MySqlPlainWalletStore.ReadPrivateKeyByAddressAcrossShardsAsync(catalogVaultPath, address, token));
        var vaultPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(publicCatalog.DatabasePath)!, "wallet-vault.db");
        MainWallets = new(vaultPath, store, engine.ReadOnlyRequests);
        var historyStore = WalletHistoryStore.ForMainWallets(vaultPath);
        var sync = historyStore != null && probe != null && walletHistory != null
            ? new WalletTransferSync(historyStore, MainWallets.PublicPageAsync, () => store.Connection(Chain.Tron), probe, walletHistory)
            : null;
        var directPayments = historyStore != null && probe != null
            ? new DirectPaymentService(new MySqlMainWalletStore(vaultPath), historyStore, () => store.Connection(Chain.Tron), probe, engine.ReadOnlyRequests) { ActivityLog = App.LogActivity }
            : null;
        WalletTransfers = new(historyStore, sync, directPayments,
            System.IO.Path.Combine(System.IO.Path.GetDirectoryName(store.DatabasePath)!, "disbursements.db"),
            () => store.Connection(Chain.Tron));
        WalletTransfers.OpenHistory += () => SelectedTab = ShellTabs.WalletTransfers;
        MainWallets.WalletImported += WalletTransfers.RequestSync;
        OpenMainWalletCommand = new UiCommand(_ => SelectedTab = ShellTabs.MainWallets);
        var vault = new WalletVaultStore(vaultPath, store.DatabasePath, publicCatalog.DatabasePath);
        WalletGeneration = new(vault, new WalletGenerationProcess(
            System.IO.Path.Combine(AppContext.BaseDirectory, "wallet-worker"), vaultPath, publicCatalog.DatabasePath, store.DatabasePath,
            StorageRegistry.IsMySql(store.DatabasePath) ? MySqlStorageConfiguration.ActiveConfigurationPath : null, App.LogWalletExit),
            WalletCatalog.NotifyDirectoryChanged);
        Disbursements = CreateDisbursements(vault, vaultPath);
        InitializeDatabaseSettings();
        OpenNotificationsCommand = new UiCommand(_ => SelectedTab = ShellTabs.Notifications);
        ViewAlertTransactionCommand = new AsyncCommand(async () =>
        {
            if (Notifications.Selected is not { } alert) return;
            await Transactions.FindAsync(alert.Hash); SelectedTab = 1; await Task.Run(() => _store.MarkAlertsReadAsync(alert.Id)); await Notifications.RefreshAsync();
        }, Report);
        AddCommand = new AsyncCommand(AddAsync, Report);
        NodeSettingsCommand = new AsyncCommand(() =>
        {
            var dialog = new NodeSettingsWindow(_store, _probe) { Owner = Application.Current.MainWindow };
            if (dialog.ShowDialog() == true && dialog.SavedConnection is { } saved)
            {
                _engine.ReadOnlyRequests?.SetWarningBudget(saved);
                if (saved.Chain == Chain.Tron) { MainWallets.NodeChanged(); WalletTransfers.RequestSync(); }
                UpdateRequestHealth();
                Status = "统一节点设置已保存，所有同链地址共享使用";
            }
            return Task.CompletedTask;
        }, Report);
        ExportRiskCommand = new AsyncCommand(async () =>
        {
            if (SelectedRisk is not { } selected) { Status = "请先选择一条风险线索"; return; }
            var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "JSON 证据|*.json", FileName = $"risk-evidence-{selected.Id}.json" };
            if (dialog.ShowDialog() == true)
            {
                var evidence = SelectedRiskEvidence;
                await System.IO.File.WriteAllTextAsync(dialog.FileName, evidence);
                Status = "已导出所选风险证据；文件包含公开地址及交易哈希";
            }
        }, Report);
        EditCommand = new AsyncParameterCommand(p => EditTaskAsync(p as MonitorTaskRow ?? SelectedMonitor), Report);
        DeleteCommand = new AsyncParameterCommand(p => DeleteTaskAsync(p as MonitorTaskRow ?? SelectedMonitor), Report);
        StartCommand = new AsyncCommand(StartAsync, Report);
        StopCommand = new AsyncCommand(StopAsync, Report);
        InitializeTaskCommands(); InitializeMaintenanceCommands();
        BackupCommand = new AsyncCommand(async () =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "SQLite 备份|*.db", FileName = $"observer-backup-{DateTime.Now:yyyyMMdd-HHmmss}.db" };
            if (dialog.ShowDialog() == true) { await Task.Run(() => _store.BackupAsync(dialog.FileName)); Status = "一致性备份已完成"; }
        }, Report);
        var ui = Application.Current.Dispatcher;
        _monitorSnapshots = new(action => ui.BeginInvoke(action), snapshot =>
        {
            var old = Monitors.FirstOrDefault(x => x.Id == snapshot.Id);
            if (old == null || !old.Enabled || TaskBusy || _shutdownRequested || _worker is not { IsCompleted: false }) return;
            old.ApplySnapshot(snapshot);
            if (SelectedMonitor == old) Changed(nameof(MonitorDetails));
            Status = snapshot.Label + " · " + snapshot.Detail;
        });
        engine.Changed += _monitorSnapshots.Publish;
    }
    internal bool IsShuttingDown => _shutdownRequested;
    public Task InitializeAsync() => _shutdownRequested ? Task.CompletedTask : _startup ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        try
        {
            var configs = await Task.Run(_store.Configs);
            if (_shutdownRequested) return;
            foreach (var c in configs) AddSnapshot(c);
            if (_engine.ReadOnlyRequests is { } requests)
                foreach (var node in await Task.Run(() => Enum.GetValues<Chain>().Select(_store.Connection).OfType<NodeConnection>().ToArray()))
                    requests.SetWarningBudget(node);
            if (_shutdownRequested) return;
            await Transactions.ReloadTasksAsync();
            if (_shutdownRequested) return;
            await Follow.ReloadTasksAsync();
            if (_shutdownRequested) return;
            await Notifications.InitializeAsync();
            if (_shutdownRequested) return;
            ShowCleanupReceipt(await Task.Run(_store.LastCleanup));
            if (_shutdownRequested) return;
            HistoryRetention.Start();
            await RefreshAsync();
            await ReloadParticipationAsync(); RenderTaskStates();
            if (await Task.Run(() => _store.AutoStart)) await StartCoreAsync();
            if (_shutdownRequested) return;
            await WalletGeneration.InitializeStorageAsync();
            if (_shutdownRequested) return;
            await WalletCatalog.InitializeStorageAsync();
            if (_shutdownRequested) return;
            await MainWallets.InitializeStorageAsync();
            if (_shutdownRequested) return;
            WalletTransfers.Start();
            await Disbursements.InitializeAsync();
        }
        catch (Exception ex) { Report(ex); }
    }
    private void AddSnapshot(MonitorConfig c)
    {
        Monitors.Add(new(new(c.Id, c.Label, c.Chain.ToString(), c.Address, "待启动", -1, 0, "等待运行", "等待覆盖"), c.Enabled));
        NotifyTaskCounts();
    }
    private async Task AddAsync()
    {
        var dialog = new AddMonitorWindow(_store, probe: _probe) { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true || dialog.Config is not { } c) return;
        await Task.Run(() => _store.AddAsync(c)); AddSnapshot(c); Monitors.Last().SetIdleState(false); await ReloadParticipationAsync(); Status = "任务已保存；请勾选后点击「开始所勾选任务」";
        await Transactions.ReloadTasksAsync();
    }
    private async Task StartCoreAsync()
    {
        if (_shutdownRequested) return;
        if (_worker is { IsCompleted: false }) return;
        await ReloadParticipationAsync();
        if (_shutdownRequested) return;
        if (!Monitors.Any(row => row.Enabled)) { await Task.Run(() => _store.SetAutoStartAsync(false)); RenderTaskStates(); Status = "没有正在运行的任务；勾选后点击开始"; return; }
        await Task.Run(() => _store.SetAutoStartAsync(true));
        if (_shutdownRequested) return;
        _cts?.Dispose(); _cts = new(); var token = _cts.Token;
        _running = true;
        _worker = Task.Run(async () =>
        {
            try
            {
                var attempts = 0;
                while (!token.IsCancellationRequested)
                {
                    try { await _engine.RunAsync(token); if (!token.IsCancellationRequested) throw new InvalidOperationException("监控引擎意外结束"); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception ex)
                    {
                        attempts = Math.Min(attempts + 1, 6); var seconds = Math.Min(60, 1 << attempts);
                        await Application.Current.Dispatcher.InvokeAsync(() => { App.Log(ex); Status = $"引擎自动恢复中 · {ex.GetType().Name} · {seconds} 秒后重试，已提交进度保留"; });
                        await Task.Delay(TimeSpan.FromSeconds(seconds), token);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally { await Application.Current.Dispatcher.InvokeAsync(() => { _running = false; Changed(nameof(RunState)); NotifyTaskCounts(); }); }
        });
        RenderTaskStates(); Changed(nameof(RunState)); Status = $"已启动 {Monitors.Count(row => row.Enabled)} 个任务。重开程序后只扫描启动以来的交易。";
        _refreshWorker = RefreshLoop(token);
    }
    private async Task RefreshLoop(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(5000, token);
                try { await RefreshAsync(); }
                catch (Exception ex) when (ex is System.IO.IOException or DbException or TimeoutException) { Report(ex); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex); }
    }
    private async Task HaltWorkerAsync()
    {
        await UiCancellation.Signal(_cts);
        await Task.WhenAll(_worker ?? Task.CompletedTask, _refreshWorker ?? Task.CompletedTask);
    }
    public void RequestShutdown()
    {
        if (_shutdownRequested) return;
        _shutdownRequested = true;
        Status = "正在关闭 · 正在停止后台任务…";
        _quotaTimer.Stop();
        _engine.Changed -= _monitorSnapshots.Publish;
        if (_engine.ReadOnlyRequests != null) _engine.ReadOnlyRequests.QuotaChanged -= OnQuotaChanged;
        _shutdownCallbacks = Task.WhenAll(UiCancellation.Signal(_cts), UiCancellation.Signal(_cleanupCancellation));
        RiskPages.Cancel(); NoticePages.Cancel(); HealthPages.Cancel(); Notifications.SetVisible(false);
        Transactions.Cancel(); Follow.Cancel(); PriorityObservations.Deactivate();
        WalletCatalog.RequestShutdown(); WalletGeneration.RequestShutdown(); MainWallets.RequestShutdown();
        WalletTransfers.RequestShutdown(); HistoryRetention.RequestShutdown(); Disbursements.RequestShutdown();
    }

    public Task ShutdownAsync()
    {
        if (_shutdown == null || _shutdown.IsFaulted || _shutdown.IsCanceled) _shutdown = ShutdownCoreAsync();
        return _shutdown;
    }

    private async Task ShutdownCoreAsync()
    {
        RequestShutdown();
        var stages = new (string Name, Task Work)[] {
            ("监控", StopMonitorAsync()), ("启动检查", _startup ?? Task.CompletedTask),
            ("地址目录", WalletCatalog.ShutdownAsync()), ("钱包生成", WalletGeneration.ShutdownAsync()),
            ("主钱包", MainWallets.ShutdownAsync()), ("转账记录", WalletTransfers.ShutdownAsync()),
            ("历史清理", HistoryRetention.ShutdownAsync()), ("观察记录", Disbursements.ShutdownAsync()) };
        var finished = Task.WhenAll(stages.Select(s => s.Work));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string lastLogged = "";
        while (!finished.IsCompleted && await Task.WhenAny(finished, Task.Delay(1000)) != finished)
        {
            var pending = string.Join("、", stages.Where(s => !s.Work.IsCompleted).Select(s => s.Name));
            Status = $"正在关闭 · 等待{pending} · {clock.Elapsed.TotalSeconds:0} 秒";
            if (clock.Elapsed.TotalSeconds >= 3 && pending != lastLogged)
            {
                App.LogShutdown(pending, clock.Elapsed);
                lastLogged = pending;
            }
        }
        try { await finished; }
        catch (OperationCanceledException) when (finished.IsCanceled) { }
        if (lastLogged.Length > 0) App.LogShutdown("已完成", clock.Elapsed);
    }

    private async Task StopMonitorAsync()
    {
        await _lifecycle.WaitAsync();
        try { await Task.WhenAll(_shutdownCallbacks, HaltWorkerAsync()); }
        finally { _lifecycle.Release(); }
    }
    private async Task RefreshAsync()
    {
        if (_refreshing || CleanupRunning || _shutdownRequested) return; _refreshing = true;
        try
        {
            UpdateRequestHealth();
            if (SelectedTab == ShellTabs.Risks) await RiskPages.RefreshFirstIfIdleAsync();
            if (SelectedTab == ShellTabs.Notices) await NoticePages.RefreshFirstIfIdleAsync();
            if (SelectedTab == ShellTabs.Quality) await HealthPages.RefreshFirstIfIdleAsync();
            if (SelectedTab == ShellTabs.Follow) await Follow.RefreshLiveAsync();
            if (SelectedTab == ShellTabs.Priority) await PriorityObservations.RefreshLiveAsync();
        }
        finally { _refreshing = false; }
    }
    private void OnQuotaChanged()
    {
        var ui = Application.Current?.Dispatcher;
        if (ui != null && !ui.HasShutdownStarted) _ = ui.BeginInvoke(new Action(UpdateRequestHealth));
    }
    private void UpdateRequestHealth()
    {
        if (_shutdownRequested) return;
        var rows = _engine.RequestQuality().OrderBy(row => row.Node, StringComparer.Ordinal).ToArray();
        if (!RequestHealth.SequenceEqual(rows)) { Replace(RequestHealth, rows); NodePages.Refresh(); Changed(nameof(RequestCount)); }
        var warning = string.Join("  ·  ", rows.Where(row => row.QuotaExhausted || row.TemporarilyRateLimited || row.WarningBudget > 0 && row.TodayRequests >= (row.WarningBudget * 4L + 4) / 5)
            .Select(row => row.QuotaExhausted || row.TemporarilyRateLimited ? row.Node + "  " + row.State : $"{row.Node}  今日只读请求 {row.TodayRequests:N0} / 本机预算 {row.WarningBudget:N0}"));
        if (warning != QuotaWarning) { QuotaWarning = warning; Changed(nameof(QuotaWarning)); Changed(nameof(HasQuotaWarning)); }
    }
    private static void Replace<T>(ObservableCollection<T> target, IReadOnlyList<T> values) { target.Clear(); foreach (var v in values) target.Add(v); }
    private void Report(Exception ex) { Status = "操作未完成：" + ex.GetType().Name + "。请检查配置或本地数据目录。"; App.Log(ex); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}
