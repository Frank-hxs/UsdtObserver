using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

/// <summary>Imported wallets have an independent store and never enter the generated-wallet directory.</summary>
public sealed partial class MainWalletViewModel : BindableModel
{
    private readonly MySqlMainWalletStore? _store;
    private readonly ObserverStore? _chainStore;
    private readonly string _databaseLocation = "尚未配置 MySQL 主钱包库";
    private readonly BackgroundOperation _operation = new();
    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;
    private HttpClient? _balanceHttp;
    private ReadOnlyWalletBalances? _balanceClient;
    private CancellationTokenSource? _balanceQuery;
    private bool _balanceBusy;
    private bool _shutdownRequested, _initialized;
    private long? _nextCursor;
    private readonly List<long?> _pageStarts = [null];
    private string _status, _summary = "尚未读取主钱包";
    private string _lastImportedAddress = "";
    private MainWalletRow? _selected;

    public MainWalletViewModel(string baseVaultPath, ObserverStore? chainStore = null, ReadOnlyRequestDispatcher? requests = null)
    {
        _chainStore = chainStore;
        if (requests != null) _balanceClient = new(requests);
        if (StorageRegistry.TryGet(baseVaultPath, out var target) && target.Role == RelationalStoreRole.PlainVault)
        {
            try
            {
                _store = new(baseVaultPath);
                _databaseLocation = _store.DatabaseLocation;
                _status = "正在读取独立主钱包库…";
            }
            catch (Exception exception) { _store = null; _status = DescribeFailure(exception); }
        }
        else _status = "主钱包导入需要当前 MySQL 明文钱包配置；原监控和钱包功能可继续使用";
        ImportCommand = new UiCommand(_ => OpenImportWindow());
        RefreshCommand = new AsyncCommand(RefreshAsync, ReportCommandError);
        LoadMoreCommand = new AsyncCommand(LoadMoreAsync, ReportCommandError);
        PreviousCommand = new AsyncCommand(() => MovePageAsync(true), ReportCommandError);
        CopyAddressCommand = new UiCommand(_ => CopyAddress());
        DeleteCommand = new AsyncCommand(ConfirmDeleteAsync, ReportCommandError);
        BackupCommand = new AsyncCommand(ChooseBackupAsync, ReportCommandError);
        QueryBalanceCommand = new AsyncCommand(QueryBalancesAsync, ReportCommandError);
        VerifyCurrentCommand = new AsyncCommand(VerifyCurrentAsync, ReportCommandError);
        SetOutgoingCommand = new AsyncCommand(SetSelectedOutgoingAsync, ReportCommandError);
        VerifySelectedCommand = new AsyncCommand(() => CanVerifySelected && Selected is { } row ? BeginRead([row]) : Task.CompletedTask, ReportCommandError);
        _balanceTimer.Tick += BalanceTick;
        _operation.Changed += OperationChanged;
    }

    public ObservableCollection<MainWalletRow> Rows { get; } = [];
    public string DatabaseLocation => _databaseLocation;
    public string LastImportedAddress { get => _lastImportedAddress; private set { Set(ref _lastImportedAddress, value); Notify(nameof(HasImportedAddress)); } }
    public bool HasImportedAddress => LastImportedAddress.Length > 0;
    public string Summary { get => _summary; private set => Set(ref _summary, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public MainWalletRow? Selected
    {
        get => _selected;
        set
        {
            Set(ref _selected, value); Notify(nameof(CanCopy)); Notify(nameof(CanSetOutgoing)); Notify(nameof(CanVerifySelected)); Notify(nameof(CanDelete));
            if (_store == null && !_preferenceLoaded && value != null) TrackWallet(value);
        }
    }
    public bool IsBusy => _operation.Snapshot.State is BackgroundOperationState.Running or BackgroundOperationState.Stopping;
    public bool CanImport => !_shutdownRequested && _store != null && !IsBusy;
    public bool CanRefresh => CanImport;
    public bool CanLoadMore => CanImport && _nextCursor.HasValue;
    public bool CanPrevious => CanImport && _pageStarts.Count > 1;
    public bool CanNext => CanLoadMore;
    public string PageSummary => $"第 {_pageStarts.Count} 页 · 本页 {Rows.Count} 个";
    public ICommand PreviousCommand { get; }
    public ICommand NextCommand => LoadMoreCommand;
    public bool CanBackup => CanImport && _initialized && Rows.Count > 0;
    public bool CanCopy => !_shutdownRequested && Selected != null;
    public bool CanDelete => CanImport && !_settingOutgoing && Selected != null;
    public ICommand DeleteCommand { get; }
    public ICommand ImportCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand LoadMoreCommand { get; }
    public ICommand CopyAddressCommand { get; }
    public ICommand BackupCommand { get; }
    public ICommand QueryBalanceCommand { get; }
    /// <summary>余额查询只读链上，与主钱包库写入互不影响，可与其他操作并行。</summary>
    public bool CanQueryBalance => !_shutdownRequested && _chainStore != null && Rows.Count > 0 && !IsBalanceBusy && DateTimeOffset.UtcNow >= _resumeAfter;
    public bool IsBalanceBusy
    {
        get => _balanceBusy;
        private set
        {
            if (_balanceBusy == value) return;
            _balanceBusy = value;
            Notify(nameof(IsBalanceBusy)); Notify(nameof(CanQueryBalance));
        }
    }

    public async Task InitializeStorageAsync()
    {
        await RefreshAsync();
        if (_shutdownRequested) return;
        _autoVerify = true;
        _balanceTimer.Start();
        _ = RefreshPlatformAsync();
        CheckWhenDue();
        NotifyHeader();
    }

    internal Task<MainWalletPage> PublicPageAsync(long? after, int take, CancellationToken token) =>
        _store?.ReadPageAsync(after, take, token) ?? Task.FromResult(new MainWalletPage([], null, false));

    /// <summary>是否有可用的 MySQL 主钱包库。</summary>
    public bool HasStore => _store != null;

#if !MONITORING_EDITION
    /// <summary>读取主钱包私钥（32 字节，调用方负责清零）；库不可用或地址不存在返回 null。</summary>
    public Task<byte[]?> ReadPrivateKeyAsync(string address, CancellationToken token = default) =>
        _store == null ? Task.FromResult<byte[]?>(null) : _store.ReadPrivateKeyAsync(address, token);

    /// <summary>读取全部主钱包条目（含是否保存私钥），供代付确认窗选择出账钱包。</summary>
    public Task<IReadOnlyList<MainWalletEntry>> ReadEntriesAsync(CancellationToken token = default) =>
        _store == null
            ? Task.FromResult<IReadOnlyList<MainWalletEntry>>([])
            : _store.ReadAllEntriesAsync(token);

#endif
    public void CancelBalanceQuery() => _balanceQuery?.Cancel();

    public async Task RefreshAsync()
    {
        await RunAsync(async context =>
        {
            context.TryReport(0, "正在读取主钱包…");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            await ReadPageAsync(reset: true, deadline.Token);
            context.TryReport(0, _initialized ? "主钱包已读取；这些地址不进入生成地址目录" : "尚未导入主钱包；首次导入时自动创建独立 MySQL 库");
        });
        await RefreshOutgoingPreferenceAsync();
    }

    public Task LoadMoreAsync() => MovePageAsync(false);
    private async Task MovePageAsync(bool previous)
    {
        if (previous ? !CanPrevious : !CanNext) return;
        await RunAsync(async context =>
        {
            context.TryReport(0, "正在读取更多主钱包…");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            await ReadPageAsync(reset: false, deadline.Token, previous);
            context.TryReport(0, "主钱包已读取；这些地址不进入生成地址目录");
        });
    }

    public async Task<bool> ImportPrivateKeyAsync(string label, byte[] privateKey)
    {
        var saved = false;
        await RunAsync(async context =>
        {
            context.TryReport(0, "正在校验并保存主钱包…");
            var entry = await _store!.ImportPrivateKeyAsync(label, privateKey, context.CancellationToken);
            saved = true;
            await _dispatcher.InvokeAsync(() => LastImportedAddress = entry.Address);
            try { await ReadPageAsync(reset: true, context.CancellationToken); }
            catch (Exception)
            {
                // The import already committed. A list refresh must not turn it into an apparent failed import.
                context.TryReport(1, "主钱包已保存；列表暂未刷新，请稍后点击刷新");
                return;
            }
            await _dispatcher.InvokeAsync(() =>
            {
                var imported = Rows.FirstOrDefault(row => row.Id == entry.Id);
                if (imported != null) Selected = imported;
                WalletImported?.Invoke();
            });
            context.TryReport(1, "主钱包已保存到独立 MySQL 库，不进入生成地址目录");
        });
        if (saved) await RefreshOutgoingPreferenceAsync();
        return saved;
    }

    public async Task BackupToAsync(string path)
    {
        if (!CanBackup) return;
        await RunAsync(async context =>
        {
            context.TryReport(0, "正在备份主钱包…");
            await _store!.BackupAsync(path, context.CancellationToken);
            context.TryReport(1, "主钱包备份已完成；备份包含明文私钥，请妥善保存");
        });
    }

    private async Task ConfirmDeleteAsync()
    {
        if (!CanDelete || Selected is not { } row) return;
        var text = $"{row.Label}\n{row.Address}\n\n将从当前 MySQL 主钱包库删除此地址的导入记录" +
            (row.Entry.HasPrivateKey ? "和私钥。如果这是唯一的私钥副本，请先备份。" : "。") +
            "\n链上资产和历史转账记录会保留。";
        if (row.IsDefaultOutgoing) text += "\n删除默认钱包后，只剩一个可转出钱包时自动选用它，剩余多个时需重新指定。";
        if (MessageBox.Show(Application.Current.MainWindow, text, "删除选中的主钱包？",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await DeleteWalletAsync(row.Entry);
    }

    internal Task DeleteWalletAsync(MainWalletEntry entry) => RunAsync(async context =>
    {
        var token = context.CancellationToken;
        context.TryReport(0, "正在删除选中的主钱包…");
        var alreadyRemoved = false;
        await _preferenceLock.WaitAsync(token);
        try
        {
            OutgoingWalletPreference preference;
            try { preference = await _store!.DeleteAsync(entry, token); }
            catch (MainWalletException e) when (e.Code == "WalletNotFound")
            {
                alreadyRemoved = true;
                preference = await _store!.OutgoingPreferenceAsync(token);
            }
            await _dispatcher.InvokeAsync(() =>
            {
                if (_shutdownRequested) return;
                if (_reading.Any(r => r.Entry == entry)) _ = UiCancellation.Signal(_balanceQuery);
                var removed = Rows.FirstOrDefault(r => r.Entry == entry);
                if (removed != null) Rows.Remove(removed);
                if (Selected?.Entry == entry) Selected = null;
                if (LastImportedAddress == entry.Address) LastImportedAddress = "";
                ApplyOutgoingPreference(preference);
                NotifyPreference();
                Summary = $"本页显示 {Rows.Count:N0} 个主钱包";
            });
        }
        finally { _preferenceLock.Release(); }
        if (_shutdownRequested) return;
        try { await ReadPageAsync(reset: true, token); }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            context.TryReport(1, "主钱包已删除，列表暂未刷新。"); return;
        }
        context.TryReport(1, alreadyRemoved ? "原导入记录已移除，主钱包列表已刷新。" : "已删除选中的主钱包。");
    });

    private async Task ReadPageAsync(bool reset, CancellationToken token, bool previous = false)
    {
        var start = reset ? null : previous ? _pageStarts[^2] : _nextCursor;
        var page = await _store!.ReadPageAsync(start, 50, token);
        token.ThrowIfCancellationRequested();
        await _dispatcher.InvokeAsync(() =>
        {
            if (_shutdownRequested || token.IsCancellationRequested) return;
            if (reset) { _pageStarts.Clear(); _pageStarts.Add(null); }
            else if (previous) _pageStarts.RemoveAt(_pageStarts.Count - 1);
            else _pageStarts.Add(start);
            var selectedId = Selected?.Id;
            var previousRows = Rows.ToDictionary(row => row.Entry);
            if (_trackedWallet != null) previousRows[_trackedWallet.Entry] = _trackedWallet;
            Rows.Clear(); Selected = null;
            foreach (var entry in page.Rows)
            {
                var row = previousRows.TryGetValue(entry, out var existing) ? existing : new MainWalletRow(entry);
                row.IsDefaultOutgoing = entry.Address == _outgoing.Wallet?.Address; Rows.Add(row);
            }
            _initialized = page.IsInitialized; _nextCursor = page.NextCursor;
            Selected = Rows.FirstOrDefault(r => r.Id == selectedId) ?? Rows.FirstOrDefault(r => r.IsDefaultOutgoing) ?? Rows.FirstOrDefault();
            if (reset && Rows.Count == 0 && !_preferenceLoaded) TrackWallet(null);
            Summary = $"本页显示 {Rows.Count:N0} 个主钱包";
            UpdateAvailability();
        });
    }

    private async Task RunAsync(Func<BackgroundOperationContext, Task> work)
    {
        if (!CanImport) return;
        try
        {
            await _operation.StartAsync(async context =>
            {
                try { await work(context); }
                catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    // Never forward database exception text or inner exceptions: they may contain secret values.
                    throw new InvalidOperationException(DescribeFailure(exception));
                }
            });
            UpdateState();
            await _operation.Completion;
            UpdateState();
        }
        catch (ObjectDisposedException) when (_shutdownRequested) { }
    }

    private void OpenImportWindow()
    {
        if (!CanImport) return;
        var dialog = new MainWalletImportWindow(this) { Owner = Application.Current.MainWindow };
        dialog.ShowDialog();
    }

    private void CopyAddress()
    {
        if (!CanCopy || Selected == null) return;
        try { Clipboard.SetText(Selected.Address); Status = "已复制主钱包公开地址"; }
        catch (Exception) { Status = "暂时无法写入剪贴板，请稍后重试"; }
    }

    private async Task ChooseBackupAsync()
    {
        if (!CanBackup) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        { Filter = "主钱包备份|*.db", FileName = $"main-wallets-{DateTime.Now:yyyyMMdd-HHmmss}.db" };
        if (dialog.ShowDialog() == true) await BackupToAsync(dialog.FileName);
    }

    public Task StopAsync() => _operation.StopAsync();
    public void RequestShutdown()
    {
        if (_shutdownRequested) return;
        _shutdownRequested = true;
        _ = UiCancellation.Signal(_preferenceStop);
        _ = UiCancellation.Signal(_platformStop);
        _balanceTimer.Stop();
        _balanceTimer.Tick -= BalanceTick;
        _ = UiCancellation.Signal(_balanceQuery);
        _ = _operation.ShutdownAsync();
        UpdateAvailability();
    }
    public async Task ShutdownAsync()
    {
        RequestShutdown();
        await _operation.ShutdownAsync();
        await Task.WhenAll(_balanceWork, _preferenceRead, _preferenceWrite, _platformWork);
        _operation.Changed -= OperationChanged;
        _balanceHttp?.Dispose();
    }

    /// <summary>
    /// 查询当前已加载主钱包的链上余额（USDT 与 TRX）。只读、逐个查询、失败逐行提示，
    /// 与主钱包库的读写操作互不阻塞。
    /// </summary>
    private Task QueryBalancesAsync() => CanQueryBalance ? BeginRead(Rows.ToArray()) : Task.CompletedTask;

    private async Task ReadBalancesAsync(IReadOnlyList<MainWalletRow> rows)
    {
        IsBalanceBusy = true;
        _reading = rows;
        NotifyHeader();
        using var query = new CancellationTokenSource();
        _balanceQuery = query;
        try
        {
            var node = await Task.Run(() => _chainStore!.Connection(Chain.Tron), query.Token);
            if (query.IsCancellationRequested) return;
            if (node == null)
            {
                foreach (var row in rows) row.MarkBalanceUnverified("未配置节点");
                Status = "请在节点设置中配置 TRON 主网";
                return;
            }
            _balanceClient ??= new ReadOnlyWalletBalances(new ReadOnlyRequestDispatcher(_balanceHttp ??= new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(20),
                MaxResponseContentBufferSize = 32 * 1024 * 1024
            }));
            Status = $"正在查询 {rows.Count} 个主钱包的余额…";
            var completed = 0; var partial = 0; var failed = 0;
            string? firstIssue = null;
            foreach (var row in rows)
            {
                if (_shutdownRequested) return;
                try
                {
                    var read = await _balanceClient.ReadForDisplayAsync(node, MainWalletAsset.TronUsdt, row.Address, query.Token);
                    if (query.IsCancellationRequested) return;
                    row.ApplyReading(read);
                    if (read.Partial) partial++;
                    else if (!read.Complete) failed++;
                    if (!read.Complete) firstIssue ??= read.Issue;
                    if (read.Cooldown is { } pause)
                    {
                        var reason = read.CooldownReason;
                        foreach (var pending in rows.Skip(completed + 1)) pending.MarkBalanceUnverified(reason);
                        _resumeAfter = DateTimeOffset.UtcNow + (pause.RetryAfter ?? TimeSpan.FromMinutes(5));
                        Status = $"{reason}。本页查询暂停至 {_resumeAfter.LocalDateTime:MM-dd HH:mm:ss}。";
                        return;
                    }
                }
                catch (OperationCanceledException) when (query.IsCancellationRequested) { return; }
                catch (FormatException)
                {
                    failed++;
                    firstIssue ??= "钱包地址或节点地址格式无效";
                    row.MarkBalanceUnverified("钱包地址或节点地址格式无效");
                }
                completed++;
                Status = $"余额查询中 · {completed}/{rows.Count}";
            }
            Status = rows.Count == 1 ? rows[0].BalanceDetail :
                $"余额已核实 {completed - failed - partial} 个，部分核实 {partial} 个，未核实 {failed} 个" +
                (firstIssue == null ? "" : $"。{firstIssue}");
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested) { }
        catch (Exception)
        {
            foreach (var row in rows) row.MarkBalanceUnverified("核实失败");
            Status = "主钱包核实未完成，请检查数据库与节点连接";
        }
        finally
        {
            _balanceQuery = null; IsBalanceBusy = false; _reading = [];
            NotifyHeader();
            if (_autoVerify && !_shutdownRequested) _ = _dispatcher.BeginInvoke(new Action(CheckWhenDue));
        }
    }

    private void OperationChanged()
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        if (_dispatcher.CheckAccess()) UpdateState();
        else _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(UpdateState));
    }

    private void UpdateState()
    {
        var snapshot = _operation.Snapshot;
        Status = snapshot.State switch
        {
            BackgroundOperationState.Running => snapshot.Message.Length > 0 ? snapshot.Message : "正在准备主钱包操作…",
            BackgroundOperationState.Stopping => "正在停止主钱包操作…",
            BackgroundOperationState.Stopped => "主钱包操作已停止；可刷新列表确认已保存内容",
            BackgroundOperationState.Completed => snapshot.Message,
            BackgroundOperationState.Faulted => snapshot.Error.Replace("InvalidOperationException: ", "", StringComparison.Ordinal),
            _ => _status
        };
        UpdateAvailability();
    }

    private void UpdateAvailability()
    {
        Notify(nameof(CanSetOutgoing)); Notify(nameof(CanVerifySelected));
        Notify(nameof(IsBusy)); Notify(nameof(CanImport)); Notify(nameof(CanRefresh)); Notify(nameof(CanDelete));
        Notify(nameof(CanLoadMore)); Notify(nameof(CanBackup)); Notify(nameof(CanCopy));
        Notify(nameof(CanNext)); Notify(nameof(CanPrevious)); Notify(nameof(PageSummary));
        Notify(nameof(CanQueryBalance)); Notify(nameof(IsBalanceBusy));
        NotifyHeader();
    }

    private void ReportCommandError(Exception exception)
    {
        Status = DescribeFailure(exception);
        UpdateAvailability();
    }

    public static string DescribeFailure(Exception exception) => exception switch
    {
        OperationCanceledException => "主钱包操作超时，请检查数据库连接后重试；原监控继续运行",
        MainWalletException error => error.Code switch
        {
            "InvalidPrivateKey" => "私钥无效，请填写 64 位十六进制 TRON 私钥",
            "InvalidLabel" => "备注不能超过 128 个字符",
            "AlreadyImported" => "该主钱包已经导入，无需重复保存",
            "WalletNotFound" => "原导入记录已变化，请刷新主钱包列表后重新选择。",
            "GeneratedWalletConflict" => "该地址已经属于软件生成的钱包，不能同时导入为主钱包",
            "GenerationBusy" => "请先停止钱包生成，再导入主钱包；无需停止监控",
            "PlaintextRequired" => "当前配置不支持主钱包私钥导入，请使用 MySQL 明文钱包配置",
            "DatabaseNameConflict" => "主钱包库名与现有数据库冲突，请检查数据库配置",
            "PermissionDenied" => "主钱包数据库权限不足，请检查 MySQL 账号对该库的读写或创建权限；原监控继续运行",
            "SchemaRejected" => "主钱包库结构不兼容，已停止操作；原监控继续运行",
            "NotInitialized" => "尚未导入主钱包，暂时没有可备份的数据",
            "BackupFailed" => "主钱包备份未完成，请检查保存位置和数据库连接",
            _ => "主钱包数据库暂不可用，请检查连接和权限；原监控继续运行"
        },
        _ => "主钱包操作未完成，请检查数据库连接或输入后重试；原监控继续运行"
    };
}

public sealed class MainWalletRow(MainWalletEntry entry) : System.ComponentModel.INotifyPropertyChanged
{
    private bool _isDefaultOutgoing;
    public bool IsDefaultOutgoing
    {
        get => _isDefaultOutgoing;
        internal set { if (_isDefaultOutgoing == value) return; _isDefaultOutgoing = value; Changed(nameof(IsDefaultOutgoing)); Changed(nameof(OutgoingRole)); }
    }
    public string OutgoingRole => IsDefaultOutgoing ? "默认转出" : entry.HasPrivateKey ? "—" : "仅查看";
    internal MainWalletEntry Entry => entry;
    private string _usdtBalance = "—";
    private string _trxBalance = "—";
    private DateTimeOffset? _usdtAt, _trxAt;
    private bool _usdtStale, _trxStale;
    private string _balanceStatus = "未查询";
    public long Id => entry.Id;
    public string Label => entry.Label.Length == 0 ? "未填写备注" : entry.Label;
    public string Address => entry.Address;
    public string KeyStatus => entry.HasPrivateKey ? "私钥已保存" : "仅公开地址";
    public string ImportedTime => DateTimeOffset.FromUnixTimeMilliseconds(entry.ImportedUtc).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    public string UsdtBalance => _usdtBalance + (_usdtStale && _usdtAt.HasValue ? "（上次）" : "");
    public string TrxBalance => _trxBalance + (_trxStale && _trxAt.HasValue ? "（上次）" : "");
    public string BalanceTime => VerifiedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
    internal DateTimeOffset? VerifiedAt { get; private set; }
    public string BalanceStatus => _balanceStatus;
    public string BalanceDetail => _balanceStatus + (_usdtAt.HasValue || _trxAt.HasValue ?
        $"　最近读到 USDT：{_usdtAt?.ToString("MM-dd HH:mm:ss") ?? "—"}　TRX：{_trxAt?.ToString("MM-dd HH:mm:ss") ?? "—"}" : "");
    public string BalanceDisplay => BalanceStatus == "已取得余额" && VerifiedAt is { } time
        ? $"{UsdtBalance} USDT · {TrxBalance} TRX · {time:yyyy-MM-dd HH:mm:ss}"
        : (_usdtAt.HasValue || _trxAt.HasValue ? $"{UsdtBalance} USDT · {TrxBalance} TRX\n" : "") + BalanceDetail;
    public void ApplyBalance(string usdt, string trx)
    {
        _usdtBalance = usdt; _trxBalance = trx;
        _usdtAt = _trxAt = VerifiedAt = DateTimeOffset.Now;
        _usdtStale = _trxStale = false;
        _balanceStatus = "已取得余额";
        NotifyBalance();
    }
    public void ApplyReading(WalletBalanceReading read)
    {
        if (read.Usdt is { } usdt && read.Trx is { } trx)
        {
            ApplyBalance(UsdtAmount.SunText(usdt), UsdtAmount.SunText(trx));
            return;
        }
        _usdtStale = !read.Usdt.HasValue; _trxStale = !read.Trx.HasValue;
        if (read.Usdt is { } token) { _usdtBalance = UsdtAmount.SunText(token); _usdtAt = DateTimeOffset.Now; }
        if (read.Trx is { } native) { _trxBalance = UsdtAmount.SunText(native); _trxAt = DateTimeOffset.Now; }
        _balanceStatus = (read.Partial ? "部分核实 · " : "未核实 · ") + read.Issue;
        NotifyBalance();
    }
    public void MarkBalanceUnverified(string reason)
    {
        _usdtStale = _trxStale = true;
        _balanceStatus = "未核实 · " + reason;
        NotifyBalance();
    }
    private void NotifyBalance()
    {
        Changed(nameof(UsdtBalance)); Changed(nameof(TrxBalance)); Changed(nameof(BalanceTime));
        Changed(nameof(BalanceStatus)); Changed(nameof(BalanceDetail)); Changed(nameof(BalanceDisplay));
    }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private void Changed(string name) => PropertyChanged?.Invoke(this, new(name));
}
