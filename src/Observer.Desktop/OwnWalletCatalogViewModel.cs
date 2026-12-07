using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

/// <summary>On-demand public-catalog maintenance with a lifecycle independent of monitoring.</summary>
public sealed class OwnWalletCatalogViewModel : BindableModel
{
    private readonly OwnWalletCatalogStore _store;
    private readonly MySqlWalletShardSet? _shards;
    private readonly OwnAddressLookup _lookup;
    private readonly Func<string, CancellationToken, Task<byte[]?>>? _keyLookup;
#if !MONITORING_EDITION
    private OwnWalletSuffixMatcher? _matcher;
#endif
    private string _searchAddress = "", _searchResult = "", _searchPrivateKey = "";
    private CancellationTokenSource? _search;
    private Task _searchTask = Task.CompletedTask;
    private readonly BackgroundOperation _operation = new();
    private readonly Dispatcher _dispatcher;
    private bool _shutdownRequested, _hasDirectory, _storageReady;
    private string _summary = "尚未读取公开地址目录";
    private string _status;
    private CancellationTokenSource? _initializationCancellation;
    private Task _connectionCheck = Task.CompletedTask;

    public OwnWalletCatalogViewModel(OwnWalletCatalogStore store, Func<string, CancellationToken, Task<byte[]?>>? keyLookup = null)
    {
        _store = store;
        _keyLookup = keyLookup;
        if (WalletShardRegistry.TryGetByCatalog(store.DatabasePath, out var registration) && registration.Options.WalletPrivateKeysPlaintext)
            _shards = new MySqlWalletShardSet(registration.VaultPath);
        _lookup = new(store, registration);
        SearchCommand = new AsyncCommand(() => _searchTask = SearchAsync(), ReportCommandError);
        _dispatcher = Application.Current.Dispatcher;
        _storageReady = !StorageRegistry.IsMySql(store.DatabasePath);
        _hasDirectory = _storageReady && File.Exists(store.DatabasePath);
        _status = !_storageReady ? "等待连接 MySQL 公开地址目录" : _hasDirectory ? "发现目录文件，尚未检查" : "尚未初始化";
        RetryConnectionCommand = new AsyncCommand(InitializeStorageAsync, ReportCommandError);
        InitializeCommand = new AsyncCommand(InitializeAsync, ReportCommandError);
        CheckCommand = new AsyncCommand(CheckAsync, ReportCommandError);
        StopCommand = new AsyncCommand(StopAsync, ReportCommandError);
        RebuildSuffixIndexCommand = new AsyncCommand(RebuildSuffixIndexAsync, ReportCommandError);
        _operation.Changed += OperationChanged;
    }

    public string DatabasePath => _store.DatabasePath;
    public string DatabaseLocation => _shards is { Shards.Count: > 1 }
        ? string.Join('\n', _shards.Shards.Select(shard => $"{shard.Index:00} · {StorageBackend.Location(shard.Catalog.DatabasePath)}"))
        : StorageBackend.Location(DatabasePath);
    public int ShardCount => _shards?.Shards.Count ?? 1;
    private IReadOnlyList<OwnWalletCatalogStore> Catalogs => _shards == null ? [_store] : _shards.Shards.Select(shard => shard.Catalog).ToArray();
    public string Summary { get => _summary; private set => Set(ref _summary, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool HasDirectory => StorageRegistry.IsMySql(DatabasePath) ? _hasDirectory : File.Exists(DatabasePath);
    public bool IsBusy => _initializationCancellation != null || _operation.Snapshot.State is BackgroundOperationState.Running or BackgroundOperationState.Stopping;
    public bool ShowConnectionRetry => !_shutdownRequested && !_storageReady;
    public bool CanRetryConnection => ShowConnectionRetry && _initializationCancellation == null;
    public bool CanStart => !_shutdownRequested && _storageReady && !IsBusy;
    public bool CanCheck => CanStart && HasDirectory;
    public bool CanStop => !_shutdownRequested && _operation.Snapshot.State == BackgroundOperationState.Running;
    public ICommand RetryConnectionCommand { get; }
    public ICommand InitializeCommand { get; }
    public ICommand CheckCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand RebuildSuffixIndexCommand { get; }
    public bool SupportsSuffixIndex => _shards != null;
    public bool CanRebuildSuffixIndex => CanStart && SupportsSuffixIndex;
    public ICommand SearchCommand { get; }
    public string SearchAddress
    {
        get => _searchAddress;
        set
        {
            if (_searchAddress == value) return;
            ClearSearchResult();
            Set(ref _searchAddress, value);
            Notify(nameof(CanSearch));
        }
    }
    public string SearchResult { get => _searchResult; private set => Set(ref _searchResult, value); }
    public string SearchPrivateKey
    {
        get => _searchPrivateKey;
        private set
        {
            if (_searchPrivateKey == value) return;
            Set(ref _searchPrivateKey, value);
            Notify(nameof(HasSearchPrivateKey));
        }
    }
    public bool HasSearchPrivateKey => SearchPrivateKey.Length != 0;
    public bool CanSearch => !_shutdownRequested && _search == null && !string.IsNullOrWhiteSpace(SearchAddress);

    internal void ClearSearchResult()
    {
        var previous = _search;
        _search = null;
        _ = UiCancellation.Signal(previous);
        SearchPrivateKey = "";
        SearchResult = "";
        if (previous != null) Notify(nameof(CanSearch));
    }

    private async Task SearchAsync()
    {
        if (!CanSearch) return;
        var input = SearchAddress;
        using var search = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _search = search;
        SearchPrivateKey = "";
        Notify(nameof(CanSearch));
        SearchResult = "正在查找完整地址…";
        string? found = null;
        byte[]? key = null;
        try
        {
            var address = OwnAddressLookup.Normalize(input);
            var (message, shard) = await _lookup.FindAsync(address, search.Token);
            search.Token.ThrowIfCancellationRequested();
            if (_search != search) return;
            SearchResult = message;
            // 任何命中的地址都读取并显示私钥：优先用注入的跨分片/基础钱包读取，其次用所在分片。
            if (!message.StartsWith("已找到", StringComparison.Ordinal)) return;
            found = message;
            key = _keyLookup != null
                ? await _keyLookup(address, search.Token)
                : shard is int index && _shards != null
                    ? await _shards.Shards[index].Wallet.ReadPrivateKeyByAddressAsync(address, search.Token)
                    : null;
            search.Token.ThrowIfCancellationRequested();
            if (_search != search) return;
            if (key == null) SearchResult = message + " · 钱包库未找到与此地址相符的私钥";
            else SearchPrivateKey = Convert.ToHexStringLower(key);
        }
        catch (Exception e)
        {
            if (_search != search) return;
            SearchResult = e switch
            {
                _ when search.IsCancellationRequested => found == null ? "地址查询超时，请重试。" : found + " · 私钥读取超时，请重试。",
                _ when found != null => found + " · 私钥读取失败，请检查钱包分库连接和读取权限。",
                FormatException => "地址格式或校验码无效，请粘贴完整 TRON 地址。",
                _ => "查询未完成，请检查目录和数据库连接后重试。"
            };
            if (e is not (FormatException or OperationCanceledException))
                App.LogActivity("自有钱包查询未完成 · " + e.GetType().Name);
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
            if (_search == search)
            {
                _search = null;
                Notify(nameof(CanSearch));
            }
        }
    }

    public void NotifyDirectoryChanged()
    {
        _hasDirectory = true;
        Notify(nameof(HasDirectory)); Notify(nameof(CanCheck));
    }

#if !MONITORING_EDITION
    /// <summary>
    /// 在全部目录分片中查找与参考地址「从末尾连续相同位数」最高的 TRON 自有地址。
    /// 门槛至少 4 位；同后缀长度取注册最早。MySQL 分片走后缀索引的二分查找（与行数无关），
    /// 索引不可用时回退为全量扫描（语义完全一致）。
    /// </summary>
    public async Task<DisbursementCandidate?> SearchBestMatchAsync(string referenceAddress, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(referenceAddress)) return null;
        if (_shards != null)
        {
            _matcher ??= new OwnWalletSuffixMatcher(_shards);
            try { return await _matcher.SearchBestMatchAsync(referenceAddress, token); }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or MySqlException or IOException)
            {
                App.LogActivity("地址目录读取出现异常 · " + OperationDiagnostics.DatabaseFailure(ex));
            }
        }
        DisbursementCandidate? best = null;
        foreach (var catalog in Catalogs)
        {
            long? after = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var page = await catalog.ReadPageAsync(after, 100, token);
                foreach (var entry in page.Rows)
                {
                    if (entry.Chain != Chain.Tron) continue;
                    var suffix = AddressRules.CommonSuffix(entry.Address, referenceAddress);
                    if (suffix < 4) continue;
                    if (best == null || suffix > best.Suffix
                        || (suffix == best.Suffix && entry.RegisteredUtc < best.RegisteredUtc))
                        best = new DisbursementCandidate(entry.Id, entry.Address, entry.KeyReference, suffix, entry.RegisteredUtc);
                }
                if (page.NextCursor == null) break;
                after = page.NextCursor;
            }
        }
        return best;
    }

#endif
    public Task InitializeStorageAsync()
    {
        if (CanRetryConnection && _connectionCheck.IsCompleted)
            _connectionCheck = CheckConnectionAsync();
        return _connectionCheck;
    }

    private async Task CheckConnectionAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _initializationCancellation = deadline;
        // Publish the shared task before notifying UI listeners that may retry or close the window.
        await Task.Yield();
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            Status = "正在连接 MySQL 公开地址目录…";
            UpdateAvailability();
            if (_shards != null) await MySqlWalletTopology.VerifyRuntimeAsync(_shards.Registration.VaultPath, deadline.Token);
            var initialized = 0;
            await Parallel.ForEachAsync(Catalogs, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = deadline.Token },
                async (catalog, token) =>
                {
                    if (await StorageBackend.HasDataAsync(catalog.DatabasePath, token)) Interlocked.Increment(ref initialized);
                });
            deadline.Token.ThrowIfCancellationRequested();
            if (_shutdownRequested) return;
            _hasDirectory = initialized == ShardCount;
            _storageReady = true;
            Status = _hasDirectory ? $"{ShardCount} 个公开地址目录分片已连接，尚未检查" : "已连接，可点「初始化独立目录」准备尚未初始化的目录。";
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (!_shutdownRequested) Status = "连接地址目录超时。数据库恢复后可点「重试连接」。";
        }
        catch (Exception exception)
        {
            if (!_shutdownRequested)
            {
                Status = "公开地址目录连接或分库检查失败。请检查 MySQL 后点「重试连接」。";
                App.Log(exception);
            }
        }
        finally
        {
            _initializationCancellation = null;
            UpdateAvailability();
            Notify(nameof(HasDirectory));
        }
    }

    /// <summary>一次性补齐后缀匹配索引（历史目录行全部入索引），可随时停止；检查点保证续跑不重复。</summary>
    public Task RebuildSuffixIndexAsync() => RunAsync(async context =>
    {
        if (_shards == null) throw new InvalidOperationException("后缀索引仅适用于已配置的 MySQL 明文钱包分片");
        var matcher = new OwnWalletSuffixMatcher(_shards);
        long reviewed = 0;
        string counts;
        context.TryReport(0, "正在核对后缀索引…");
        while (true)
        {
            var round = await matcher.CatchUpAsync(50_000, context.CancellationToken);
            reviewed += round;
            var progress = await matcher.IndexProgressAsync(context.CancellationToken);
            counts = $"本次核对 {reviewed:N0} 条目录记录 · 索引共 {progress.Indexed:N0} 条 · 目录共 {progress.Registered:N0} 条";
            context.TryReport(Math.Min(_shards.Shards.Count, (int)Math.Min(int.MaxValue, round)), counts);
            if (round == 0 || progress.Indexed >= progress.Registered) break;
        }
        await ReadSummaryAsync(context);
        context.TryReport(_shards.Shards.Count, "核对结束 · " + counts);
    });

    public Task InitializeAsync() => RunAsync(async context =>
    {
        context.TryReport(0, "正在初始化独立地址目录…");
        if (_shards != null) await MySqlWalletTopology.VerifyRuntimeAsync(_shards.Registration.VaultPath, context.CancellationToken);
        var catalogs = Catalogs;
        for (var index = 0; index < catalogs.Count; index++)
        {
            await catalogs[index].InitializeAsync(context.CancellationToken);
            context.TryReport(index + 1, $"已初始化 {index + 1}/{catalogs.Count} 个目录分片");
        }
        await _dispatcher.InvokeAsync(() => _hasDirectory = true);
        await ReadSummaryAsync(context);
        context.TryReport(ShardCount, $"全部 {ShardCount} 个独立地址目录分片已就绪");
    });

    public Task CheckAsync() => RunAsync(async context =>
    {
        context.TryReport(0, "正在检查地址目录，可随时停止…");
        if (_shards != null) await MySqlWalletTopology.VerifyRuntimeAsync(_shards.Registration.VaultPath, context.CancellationToken);
        var catalogs = Catalogs;
        for (var index = 0; index < catalogs.Count; index++)
        {
            var health = await catalogs[index].CheckHealthAsync(context.CancellationToken);
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!health.IsHealthy) throw new InvalidDataException($"目录分片 {index:00} 检查未通过");
            context.TryReport(index + 1, $"已检查 {index + 1}/{catalogs.Count} 个目录分片");
        }
        await ReadSummaryAsync(context);
        context.TryReport(ShardCount, $"全部 {ShardCount} 个目录分片检查通过 · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} · 未验证密钥引用");
    });

    private async Task RunAsync(Func<BackgroundOperationContext, Task> work)
    {
        if (!CanStart) return;
        try
        {
            await _operation.StartAsync(work);
            UpdateState();
            await _operation.Completion;
            UpdateState();
        }
        catch (ObjectDisposedException) when (_shutdownRequested) { }
    }

    private async Task ReadSummaryAsync(BackgroundOperationContext context)
    {
        long count = 0;
        foreach (var catalog in Catalogs)
        {
            var summary = await catalog.SummaryAsync(context.CancellationToken);
            count = checked(count + summary.Count);
        }
        context.CancellationToken.ThrowIfCancellationRequested();
        await _dispatcher.InvokeAsync(() =>
        {
            if (_shutdownRequested || context.CancellationToken.IsCancellationRequested ||
                _operation.Snapshot.OperationId != context.OperationId) return;
            Summary = $"上次读取：已登记 {count:N0} 个公开地址 · 汇总 {ShardCount} 个目录分片";
            Notify(nameof(HasDirectory));
        });
    }

    public async Task StopAsync()
    {
        _operation.RequestStop();
        UpdateState();
        await _operation.StopAsync();
        UpdateState();
    }

    public void RequestShutdown()
    {
        if (_shutdownRequested) return;
        _shutdownRequested = true;
        ClearSearchResult();
        _ = UiCancellation.Signal(_initializationCancellation);
        // ShutdownAsync marks the controller closed synchronously before awaiting its current task.
        _ = _operation.ShutdownAsync();
        UpdateState();
    }

    public async Task ShutdownAsync()
    {
        RequestShutdown();
        await Task.WhenAll(_operation.ShutdownAsync(), _searchTask, _connectionCheck);
        _operation.Changed -= OperationChanged;
        UpdateState();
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
            BackgroundOperationState.Running => snapshot.Message.Length > 0 ? snapshot.Message : "正在准备目录操作…",
            BackgroundOperationState.Stopping => "正在停止，请等待当前操作退出…",
            BackgroundOperationState.Stopped => "操作已停止；已提交的目录内容保留，完整检查尚未完成",
            BackgroundOperationState.Completed => snapshot.Message.Length > 0 ? snapshot.Message : "目录操作已完成",
            BackgroundOperationState.Faulted => $"目录操作未完成（{snapshot.Error}）；监控启停状态不受此故障影响",
            _ => _status
        };
        UpdateAvailability();
        Notify(nameof(HasDirectory));
    }

    private void ReportCommandError(Exception exception)
    {
        Status = $"目录操作未完成（{exception.GetType().Name}），请检查目录路径或文件格式";
        App.Log(exception);
        UpdateAvailability();
    }

    private void UpdateAvailability()
    {
        Notify(nameof(ShowConnectionRetry));
        Notify(nameof(CanRetryConnection));
        Notify(nameof(IsBusy));
        Notify(nameof(CanStart));
        Notify(nameof(CanCheck));
        Notify(nameof(CanStop));
        Notify(nameof(CanRebuildSuffixIndex));
    }
}
