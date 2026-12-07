using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed class WalletGenerationViewModel : BindableModel
{
    private readonly WalletVaultStore _vault;
    private readonly MySqlPlainWalletStore? _plain;
    private readonly MySqlWalletShardSet? _shards;
    private readonly WalletGenerationProcess _process;
    private readonly Dispatcher _dispatcher;
    private readonly Action _catalogChanged;
    private CancellationTokenSource? _backupCancellation;
    private CancellationTokenSource? _initializationCancellation;
    private Task? _backupTask;
    private int _refreshQueued;
    private bool _closing, _loaded, _backingUp, _hasVault, _storageReady;
    private string _status;
    private bool _hasStoredSummary;
    private long _initialSavedTotal;
    private string _initialLastAddress = "";

    public WalletGenerationViewModel(WalletVaultStore vault, WalletGenerationProcess process, Action catalogChanged)
    {
        _vault = vault; _process = process; _catalogChanged = catalogChanged;
        if (StorageRegistry.TryGet(vault.DatabasePath, out var target) && target.Role == RelationalStoreRole.PlainVault)
        {
            _plain = new MySqlPlainWalletStore(vault.DatabasePath);
            if (WalletShardRegistry.TryGetByVault(vault.DatabasePath, out _)) _shards = new MySqlWalletShardSet(vault.DatabasePath);
        }
        _dispatcher = Application.Current.Dispatcher;
        _status = HasMySqlStorage ? "正在检查 MySQL 钱包库…" : "请在「设置与维护 → 数据库连接」配置 MySQL 钱包库。";
        StartCommand = new AsyncCommand(StartFromDialogAsync, Report);
        StopCommand = new AsyncCommand(StopAsync, Report);
        BackupCommand = new AsyncCommand(BackupFromDialogAsync, Report);
        CopyAddressCommand = new UiCommand(_ =>
        {
            if (!HasAddress) return;
            try { Clipboard.SetText(LastAddress); Status = "已复制公开地址"; }
            catch (System.Runtime.InteropServices.COMException) { Status = "剪贴板暂时忙，请稍后重试"; }
        });
        _process.Changed += ProcessChanged;
    }

    public string DatabasePath => _vault.DatabasePath;
    private bool HasMySqlStorage => StorageRegistry.IsMySql(DatabasePath);
    public string DatabaseLocation
    {
        get
        {
            if (!HasMySqlStorage) return "MySQL 钱包库未配置";
            return _shards is { Shards.Count: > 1 }
                ? string.Join('\n', _shards.Shards.Select(shard => $"{shard.Index:00} · {StorageBackend.Location(shard.Wallet.DatabasePath)}"))
                : StorageBackend.Location(DatabasePath);
        }
    }
    public bool PrivateKeysPlaintext => _plain != null;
    public int ShardCount => _shards?.Registration.Options.WalletShardCount ?? 1;
    public string StorageTitle => PrivateKeysPlaintext ? $"MySQL 钱包库 · {ShardCount} 个分片 · 私钥明文" : "加密钱包库";
    public string GenerationSettings => _shards == null ? "后台任务使用独立进程，与监控分别启停。"
        : $"每批 {_shards.Registration.Options.WalletGenerationBatchSize} 个 · 同时写入最多 {Math.Min(ShardCount, _shards.Registration.Options.WalletWriteConcurrency)} 个分片 · 批次间隔 {_shards.Registration.Options.WalletBatchDelayMilliseconds} 毫秒";
    public string GenerationDescription => PrivateKeysPlaintext
        ? "后台低负载持续生成。地址和明文私钥提交到独立私钥表后才计入数量。"
        : "后台低负载持续生成，随时可停止。每个钱包的私钥加密保存后才计入数量。";
    public string BackupLabel => PrivateKeysPlaintext ? ShardCount > 1 ? "备份全部分片" : "备份钱包库" : "备份加密钱包库";
    public string StorageNotice => PrivateKeysPlaintext
        ? "私钥与备份均为明文。能够读取私钥表或备份的人可以使用对应钱包。"
        : "钱包库与监控数据库分别保存。停止生成后可备份；旧备份不包含之后新增的钱包。";
    public bool HasVault => _hasVault;
    public bool IsBusy => _backingUp || _process.Snapshot.State is WalletGenerationState.Starting or WalletGenerationState.Running or WalletGenerationState.Stopping;
    public bool CanStart => !_closing && _storageReady && !IsBusy;
    public bool CanStop => !_closing && _process.Snapshot.State is WalletGenerationState.Starting or WalletGenerationState.Running;
    public bool CanBackup => !_closing && _storageReady && !IsBusy && HasVault;
    public long SavedTotal => _hasStoredSummary && _process.Snapshot.OperationId == 0 ? _initialSavedTotal : _process.Snapshot.SavedTotal;
    public string LastAddress => _hasStoredSummary && _process.Snapshot.OperationId == 0 ? _initialLastAddress : _process.Snapshot.LastAddress;
    public bool HasAddress => LastAddress.Length > 0;
    public string Summary => _process.Snapshot.State == WalletGenerationState.Starting ? "正在核对已保存数量与目录同步进度…"
        : !_process.Snapshot.CountVerified ? $"上次确认 {SavedTotal:N0} 个钱包；当前总数待连接恢复后核对"
        : _loaded || _hasStoredSummary ? $"{SavedTotal:N0} 个钱包已{(PrivateKeysPlaintext ? "明文" : "加密")}保存" + (ShardCount > 1 ? $" · 汇总 {ShardCount} 个分片" : "")
        : HasVault ? PrivateKeysPlaintext ? "明文钱包库已连接，开始后显示数量" : "钱包库已存在，解锁后显示数量" : "尚未创建钱包库";
    public string Status { get => _status; private set => Set(ref _status, value); }
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand BackupCommand { get; }
    public ICommand CopyAddressCommand { get; }

    public async Task InitializeStorageAsync()
    {
        if (_storageReady || !HasMySqlStorage) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _initializationCancellation = deadline;
        try
        {
            _hasVault = _shards != null ? await _shards.HasDataAsync(deadline.Token) : await Task.Run(() => StorageBackend.HasData(DatabasePath), deadline.Token);
            if (_hasVault && _plain != null)
            {
                var overview = _shards != null ? await _shards.ReadOverviewAsync(deadline.Token)
                    : new WalletShardOverview(await _plain.SummaryAsync(deadline.Token), await _plain.LatestEntryAsync(deadline.Token));
                var summary = overview.Summary;
                var latest = overview.Latest;
                _initialSavedTotal = summary.Count; _initialLastAddress = latest?.Address ?? ""; _hasStoredSummary = true;
            }
            _storageReady = true;
            Status = PrivateKeysPlaintext ? $"{ShardCount} 个钱包分片已就绪，生成无需钱包密码"
                : _hasVault ? "MySQL 钱包库已存在，每次开始前需要解锁" : "首次开始时在 MySQL 创建加密钱包库";
        }
        catch (Exception exception) { Status = "钱包库或分库清单暂不可用，请检查连接设置；原监控继续运行"; App.Log(exception); }
        finally { _initializationCancellation = null; }
        NotifyState();
    }

    private async Task StartFromDialogAsync()
    {
        if (!CanStart) return;
        if (PrivateKeysPlaintext) { await StartWithoutPasswordAsync(); return; }
        using var dialog = new WalletPasswordWindow(!HasVault) { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true) return;
        var password = dialog.TakePassword();
        try
        {
            if (_closing) return;
            var starting = StartWithPasswordAsync(password);
            CryptographicOperations.ZeroMemory(password);
            await starting;
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    /// <summary>The process controller copies before yielding; the caller can clear its password immediately after invoking.</summary>
    public async Task StartWithPasswordAsync(ReadOnlyMemory<byte> passwordUtf8)
    {
        if (!CanStart) return;
        await _process.StartAsync(passwordUtf8);
        UpdateState();
    }

    public async Task StartWithoutPasswordAsync()
    {
        if (!CanStart || !PrivateKeysPlaintext) return;
        await _process.StartWithoutPasswordAsync(); UpdateState();
    }

    public async Task StopAsync()
    {
        await _process.StopAsync();
        UpdateState();
    }

    private async Task BackupFromDialogAsync()
    {
        if (!CanBackup) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = ShardCount > 1 ? "全部钱包分片备份|*.wallet.zip" : "钱包库备份|*.wallet.db",
            FileName = $"wallet-backup-{DateTime.Now:yyyyMMdd-HHmmssfff}" + (ShardCount > 1 ? ".wallet.zip" : ".wallet.db"),
            Title = ShardCount > 1 ? $"备份全部 {ShardCount} 个钱包分片（包含明文私钥）" : PrivateKeysPlaintext ? "备份钱包库（包含明文私钥）" : "备份加密钱包库（不包含密码）"
        };
        if (dialog.ShowDialog() == true) await BackupToAsync(dialog.FileName);
    }

    public Task BackupToAsync(string path)
    {
        if (!CanBackup) return Task.CompletedTask;
        _backupCancellation = new();
        _backupTask = BackupCoreAsync(path, _backupCancellation);
        return _backupTask;
    }

    private async Task BackupCoreAsync(string path, CancellationTokenSource cancellation)
    {
        _backingUp = true; Status = ShardCount > 1 ? $"正在备份全部 {ShardCount} 个钱包分片…" : PrivateKeysPlaintext ? "正在备份明文钱包库…" : "正在备份加密钱包库…"; NotifyState();
        try
        {
            if (_shards != null) await _shards.BackupAsync(path, cancellation.Token);
            else if (_plain != null) await _plain.BackupAsync(path, cancellation.Token);
            else await _vault.BackupAsync(path, cancellation.Token);
            Status = ShardCount > 1 ? $"全部 {ShardCount} 个钱包分片备份完成，ZIP 内含分片清单与明文私钥" : PrivateKeysPlaintext ? "明文钱包库备份完成，文件包含私钥" : "加密钱包库备份完成；请分开保管备份和密码";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { Status = "备份已取消，未发布不完整备份"; }
        finally
        {
            _backingUp = false; _backupCancellation = null; cancellation.Dispose(); NotifyState();
        }
    }

    public void RequestShutdown()
    {
        if (_closing) return;
        _closing = true; _ = UiCancellation.Signal(_backupCancellation);
        _ = UiCancellation.Signal(_initializationCancellation);
        // The process controller stops only its own worker; it does not share monitoring cancellation.
        _ = _process.ShutdownAsync();
        NotifyState();
    }

    public async Task ShutdownAsync()
    {
        RequestShutdown();
        await _process.ShutdownAsync();
        if (_backupTask != null)
        {
            try { await _backupTask; }
            catch (Exception ex) { App.Log(ex); }
        }
        _process.Changed -= ProcessChanged;
    }

    private void ProcessChanged()
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        if (_dispatcher.CheckAccess()) UpdateState();
        else if (Interlocked.Exchange(ref _refreshQueued, 1) == 0)
            _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                UpdateState();
            }));
    }

    private void UpdateState()
    {
        var snapshot = _process.Snapshot;
        if (snapshot.State == WalletGenerationState.Starting) _loaded = false;
        if (snapshot.State == WalletGenerationState.Running) { _loaded = true; _hasVault = true; }
        if (!_backingUp)
            Status = snapshot.State switch
            {
                WalletGenerationState.Starting => PrivateKeysPlaintext ? "正在准备 MySQL 明文钱包生成…" : "正在解锁并准备后台生成…",
                WalletGenerationState.Running => "正在低负载生成，已保存的钱包可在停止后备份",
                WalletGenerationState.Stopping => "正在停止生成，等待当前批次退出…",
                WalletGenerationState.Stopped => PrivateKeysPlaintext ? "生成已停止，已提交的钱包及明文私钥保留" : "生成已停止，已提交的钱包和加密私钥保留",
                WalletGenerationState.Completed => "生成任务已完成",
                WalletGenerationState.Faulted => PrivateKeysPlaintext && snapshot.Error == "VaultUnavailable"
                    ? "MySQL 明文钱包库暂不可用，请检查数据库连接与表结构" : ErrorText(snapshot.Error),
                _ => _status
            };
        NotifyState(); if (_loaded) _catalogChanged();
    }

    private void NotifyState()
    {
        Notify(nameof(IsBusy)); Notify(nameof(CanStart)); Notify(nameof(CanStop)); Notify(nameof(CanBackup));
        Notify(nameof(HasVault)); Notify(nameof(SavedTotal)); Notify(nameof(Summary)); Notify(nameof(LastAddress)); Notify(nameof(HasAddress));
    }

    private void Report(Exception exception)
    {
        Status = _process.Snapshot.Error.Length > 0 ? ErrorText(_process.Snapshot.Error)
            : PrivateKeysPlaintext ? "钱包操作未完成，请检查数据库连接、磁盘空间和钱包库状态" : "钱包操作未完成，请核对密码、磁盘空间或钱包库文件";
        // Diagnostics intentionally exclude exception messages that might contain caller input.
        App.Log(exception); NotifyState();
    }

    private string ErrorText(string code) => code switch
    {
        "WorkerUnavailable" => "缺少钱包生成组件，请使用完整发布包",
        "MySqlConfigurationUnavailable" => "无法读取 MySQL 配置，请在「设置与维护 → 数据库连接」检查设置。",
        "VaultUnavailable" => PrivateKeysPlaintext ? "MySQL 明文钱包库暂不可用，请检查数据库连接和表结构" : "无法解锁或保存钱包库，请核对密码、文件状态或是否被其他任务使用",
        "AlreadyRunning" => "该钱包目录已有生成任务，请先停止原任务",
        "CatalogUnavailable" => PrivateKeysPlaintext ? "公开地址目录暂不可用，已提交的明文钱包保留；修复目录后可重新开始" : "公开地址目录暂不可用，已提交的加密钱包保留；修复目录后可重新开始",
        "MainWalletPermissionDenied" => "无法读取主钱包库以排除主钱包地址，请检查该库的 MySQL 权限；监控继续运行",
        "MainWalletUnavailable" => "主钱包库暂不可用，无法核对地址归属，钱包生成已停止；监控继续运行",
        "MainWalletConflict" => "待保存地址已属于主钱包，已停止本次生成并保留此前已保存的钱包；监控继续运行",
        "DiskSpaceLow" => "磁盘可用空间不足 2 GiB，生成已停止；已保存的钱包保留",
        "NoWorkerStatus" => "钱包进程连续 60 秒没有回报状态，本次生成已结束",
        "WorkerDisconnected" => "与钱包进程的连接已断开，退出码已尝试写入诊断日志",
        "UnexpectedStop" => "钱包进程自行停止，桌面程序未发出停止请求，请查看诊断日志",
        "ProtocolError" => "钱包进程返回了无效状态，请查看诊断日志",
        "StopTimedOut" => PrivateKeysPlaintext ? "停止等待超时，后台进程已终止；重新开始后核对已保存数量" : "停止等待超时，后台进程已终止；重新解锁后核对已保存数量",
        "TerminationFailed" => "后台进程尚未成功退出，请检查进程状态",
        _ => "钱包后台任务未完成，请检查组件、磁盘空间和钱包库状态"
    };
}
