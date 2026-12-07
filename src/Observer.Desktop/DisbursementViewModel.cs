using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

/// <summary>代付追溯页视图模型。观察登记由后台循环推进；「确认执行」调用两跳转账服务连贯完成。</summary>
public sealed class DisbursementViewModel : BindableModel
{
    private readonly DisbursementStore _ledger;
    private readonly DisbursementObservationLog _engine;
    private readonly ShellViewModel _shell;
    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;
    private readonly CancellationTokenSource _lifetime = new();
    private Task _stopCallbacks = Task.CompletedTask, _clearWork = Task.CompletedTask, _refreshWork = Task.CompletedTask, _settingsWork = Task.CompletedTask;
    // 并行执行：按任务编号登记正在跑的记录，同一任务不重复提交，不同任务互不阻塞。
    private readonly HashSet<long> _running = [];
    private readonly object _runningLock = new();
    private bool _shutdownRequested, _initialized, _executing, _loaded, _readFailed;
    private long _queueAfterId = long.MaxValue;
    private DisbursementRow? _selected;
    private static readonly ChoiceLabel[] QueueStates =
        [new("待确认", DisbursementState.AwaitingConfirmation), new("匹配失败", DisbursementState.Unmatched)];
    private ChoiceLabel _filter = QueueStates[0];
    private string _status = "";

    public DisbursementViewModel(ObserverStore observations, DisbursementStore ledger, ShellViewModel shell,
        Func<string, CancellationToken, Task<DisbursementCandidate?>> match, ReceiptWatchViewModel? watch = null)
    {
        _ledger = ledger;
        _shell = shell;
        ReceiptWatches = watch;
        _shell.MainWallets.PropertyChanged += ReviewWalletChanged;
        _engine = new DisbursementObservationLog(observations, ledger, match);
        Pages = new(long.MaxValue, ReadQueuePageAsync, row => Math.Abs(row.Id), e =>
        {
            _readFailed = true;
            App.Log(e);
            Status = "读取任务失败，请刷新重试。";
            Notify(nameof(ShowEmpty));
        }, 25);
        long? selectedId = null;
        Pages.Applying += () => selectedId = Selected?.Id;
        Pages.Applied += () => Selected = Pages.Rows.FirstOrDefault(row => row.Id == selectedId);
        Pages.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Pages.IsLoading) or nameof(Pages.Rows)) Notify(nameof(ShowEmpty));
        };
        _engine.Changed += () => _dispatcher.BeginInvoke(() =>
        {
            if (_shutdownRequested) return;
            if (_shell.SelectedTab == ShellTabs.Disbursement) _ = Pages.RefreshFirstIfIdleAsync();
            else _ = _shell.WalletTransfers.RefreshTaskHistoryIfVisibleAsync();
        });
        RefreshCommand = new AsyncCommand(RefreshAsync, Report);
        Payments = shell.WalletTransfers;
        Payments.ReadPaymentLimits = token => Task.Run(async () =>
        {
            var options = ledger.Settings();
            var day = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var spent = await ledger.DailyCompletedSunAsync(token);
            return new DirectPaymentLimits(options.SingleLimit, options.DailyLimit, options.FeeLimitSun, day, spent);
        }, token);
        ConfirmCommand = new AsyncParameterCommand(parameter => LaunchConfirmAsync(parameter as DisbursementRow ?? Selected), Report);
        CancelCommand = new AsyncParameterCommand(parameter => CancelAsync(parameter as DisbursementRow ?? Selected), Report);
        SettingsCommand = new AsyncCommand(() => _settingsWork = OpenSettingsAsync(), Report);
        ClearObservationsCommand = new AsyncCommand(() => _clearWork = ClearObservationsAsync(), Report);
        OpenLogsCommand = new UiCommand(_ =>
        {
            var folder = new ApplicationPaths(AppContext.BaseDirectory).LogsDirectory;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            { Status = $"日志目录：{folder}"; }
        });
    }

    public CursorList<DisbursementRow,long> Pages { get; }
    /// <summary>匹配地址收款观察（随静默代付页一起展示）。</summary>
    public ReceiptWatchViewModel? ReceiptWatches { get; }
    public string TabTitle => "⇄    静默代付";
    public IReadOnlyList<ChoiceLabel> Filters => QueueStates;
    public ChoiceLabel Filter
    {
        get => _filter;
        set
        {
            if (_filter == value || !QueueStates.Contains(value) || _shutdownRequested) return;
            Selected = null;
            _loaded = false;
            _readFailed = false;
            Pages.Clear();
            Status = "";
            Set(ref _filter, value);
            Notify(nameof(EmptyText));
            _ = RefreshAsync();
        }
    }
    public bool ShowEmpty => _loaded && !_readFailed && !Pages.IsLoading && Pages.Rows.Count == 0;
    public string EmptyText => Filter.Value == DisbursementState.Unmatched ? "本次启动后暂无匹配失败记录" : "本次启动后暂无待确认任务";
    public DisbursementRow? Selected
    {
        get => _selected;
        set { Set(ref _selected, value); Notify(nameof(HasSelection)); Notify(nameof(Details)); Notify(nameof(CanConfirm)); }
    }
    public bool HasSelection => Selected != null;
    public bool IsExecuting
    {
        get => _executing;
        private set { Set(ref _executing, value); Notify(nameof(CanConfirm)); }
    }
    /// <summary>两跳执行入口：待确认/余额不足/费用不足/失败可执行；第一笔待确认可恢复核对。
    /// 允许多笔并行执行：每笔的状态机与台账各自独立，租赁台账按地址加锁，互不影响。</summary>
    public bool CanConfirm => Selected is { State: DisbursementState.AwaitingConfirmation or DisbursementState.InsufficientFunds
        or DisbursementState.FeeShortage or DisbursementState.Failed or DisbursementState.FirstPending };
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Details => Selected is not { } row
        ? "选择一条记录查看完整触发与执行详情。"
        : $"状态：{row.StateText}" + (row.RecordNote.Length > 0 ? $" · {row.RecordNote}" : "") + "\n" +
          $"观察 #{row.ObservationId}" + (row.Id > 0 ? $"　任务 #{row.Id}" : "") + $"　记录更新时间：{row.UpdatedTime}\n" +
          (row.RecordNote != row.Error ? $"原始记录：{row.Error}\n" : "") +
          $"当前对账主钱包　{_shell.MainWallets.TaskReviewWalletText}\n" +
          $"任务核验主钱包　{row.LastWalletCheck?.Description ?? "当时未记录"}\n" +
          $"触发时间：{row.CreatedTime}\nC  {row.CAddress}\nB  {row.BAddress}\n" +
          $"C 收到：{row.ObservedAmountText} USDT\n计划代付：{row.AmountText} USDT（" +
          (row.AmountMode == DisbursementAmountMode.FollowC ? "跟随 C 金额" : "自定义") + "）\n" +
          $"匹配地址：{row.MatchResultText}" +
          (row.MatchedSuffix > 0 ? $" · 后 {row.MatchedSuffix} 位一致" : "") + "\n" +
          (row.FeeHash.Length > 0 ? $"费用补充（主钱包→匹配地址 TRX）：{row.FeeHash}\n" : "") +
          (row.FirstHash.Length > 0 ? $"第一笔（主钱包→匹配地址）：{row.FirstHash}\n" : "") +
          (row.SecondHash.Length > 0 ? $"第二笔（匹配地址→C）：{row.SecondHash}\n" : "") +
          (row.CompletedUtc > 0 ? $"完成时间：{row.CompletedTime}" : "");

    public ICommand RefreshCommand { get; }
    public WalletTransferHistoryViewModel Payments { get; }
    public ICommand ConfirmCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand SettingsCommand { get; }
    public ICommand ClearObservationsCommand { get; }
    public ICommand OpenLogsCommand { get; }

    public async Task InitializeAsync()
    {
        if (_initialized || _shutdownRequested) return;
        _queueAfterId = await _ledger.LatestTaskIdAsync(_lifetime.Token);
        if (_shutdownRequested) return;
        _initialized = true;
        _engine.Start();
        if (_shell.SelectedTab == ShellTabs.Disbursement) await RefreshAsync();
    }

    private void ReviewWalletChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWalletViewModel.TaskReviewWalletText)) Notify(nameof(Details));
    }
    public void RequestShutdown()
    {
        if (_shutdownRequested) return;
        _shutdownRequested = true;
        Pages.Cancel();
        _stopCallbacks = UiCancellation.Signal(_lifetime);
        _shell.MainWallets.PropertyChanged -= ReviewWalletChanged;
    }

    public async Task ShutdownAsync()
    {
        RequestShutdown();
        try { await Task.WhenAll(_engine.StopAsync(), _stopCallbacks, _clearWork, _refreshWork, _settingsWork); }
        catch (Exception ex) { App.Log(ex); }
        while (RunningCount > 0) await Task.Delay(100);

        _engine.Dispose();
    }

    public Task RefreshAsync() => _shutdownRequested ? Task.CompletedTask : _refreshWork = Pages.RefreshAsync();

    private int RunningCount { get { lock (_runningLock) return _running.Count; } }

    /// <summary>登记一笔正在执行的任务；同一任务重复点击直接拒绝，不同任务可以并行。</summary>
    private bool TryBeginExecution(long taskId)
    {
        lock (_runningLock)
        {
            if (!_running.Add(taskId)) return false;
            if (_running.Count > 0) IsExecuting = true;
        }
        return true;
    }

    private void EndExecution(long taskId)
    {
        lock (_runningLock)
        {
            _running.Remove(taskId);
            if (_running.Count == 0) IsExecuting = false;
        }
    }

    private async Task<IReadOnlyList<DisbursementRow>> ReadQueuePageAsync(long before, int take, CancellationToken token)
    {
        var filter = Filter.Value;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        var rows = filter == DisbursementState.Unmatched ? _engine.History.FailedPage(before, take)
            : (await Task.Run(() => _ledger.ReadHistoryPageAsync(filter, before, stop.Token, _queueAfterId), stop.Token)).Rows;
        stop.Token.ThrowIfCancellationRequested();
        if (_readFailed)
        {
            _readFailed = false;
            Status = "";
        }
        _loaded = true;
        return rows.Take(take).ToArray();
    }

    private async Task CancelAsync(DisbursementRow? row)
    {
        if (row == null) return;
        if (row.Id < 0)
        {
            _engine.History.Dismiss(row);
            await RefreshAsync();
            Status = "已移除本条观察。";
            return;
        }
        if (row.Id <= _queueAfterId) return;
        if (row.State is not (DisbursementState.AwaitingConfirmation or DisbursementState.Unmatched or DisbursementState.Observed
            or DisbursementState.InsufficientFunds or DisbursementState.FeeShortage or DisbursementState.Failed))
        { Status = "已进入执行或广播的记录不能取消：" + row.StateText; return; }
        var removed = await _ledger.CancelUntouchedQueueAsync(row.Id - 1, row.Id, _lifetime.Token);
        await RefreshAsync();
        Status = removed == 1 ? "已取消并移除选中的待办。" : "任务状态已变化，可在转账记录核对。";
    }

    /// <summary>「确认执行」：预检 → 确认窗 → 默认主钱包 → 匹配地址 → C，两跳连贯执行并全程落台账；已广播的第一笔会核对回执后继续。</summary>
    private async Task ConfirmExecuteAsync(DisbursementRow? row)
    {
        if (row == null || row.Id <= _queueAfterId) return;
        if (_shutdownRequested || !CanConfirm) { Status = "当前记录状态不能执行：" + row.StateText; return; }
        if (!TryBeginExecution(row.Id)) { Status = $"任务 #{row.Id} 正在执行，无需重复提交"; return; }
        try
        {
            var payment = _shell.CreateDisbursementPayment(row);
            if (payment == null) { Status = "两跳转账需要 MySQL 主钱包与直付配置，暂不可用"; return; }
            var options = _ledger.Settings();
            var preference = await payment.Direct.CurrentWalletAsync(CancellationToken.None);
            if (preference.Wallet == null)
            { Status = "请先在「主钱包」页指定默认转出主钱包"; return; }

            DisbursementPreflight? preflight = null;
            try
            {
                preflight = await payment.Service.PreflightAsync(row, row.Amount, options.FeeLimitSun, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                App.LogActivity($"代付任务 #{row.Id} · 预览读取失败 · {OperationDiagnostics.DatabaseFailure(ex)}");
            }
            if (preflight is { BalanceReadIssues.Count: > 0 })
                App.LogActivity($"代付任务 #{row.Id} · 预检余额查询 · {string.Join(" / ", preflight.BalanceReadIssues)}");
            if (preflight != null && preflight.ActivitySummary is { Length: > 0 } detail)
                App.LogActivity($"代付任务 #{row.Id} · {(preflight.HasError ? "预检未通过" : "预检费用查询")} · {detail}");

            var displayWallet = preflight?.MainUsdt == null || preflight.MainTrx == null
                ? _shell.MainWallets.ObserveBalanceForDisplay(preference.Wallet.Address) : null;
            var dialog = new DisbursementExecuteWindow(row, preference.Wallet.Address, preference, options, preflight, displayWallet)
            { Owner = Application.Current.MainWindow };
            if (dialog.ShowDialog() != true || dialog.Plan is not { } plan) return;

            Status = "正在执行两跳转账……";
            DisbursementPaymentOutcome outcome;
            try
            {
                outcome = await Task.Run(() => payment.Service.ExecuteAsync(row, plan.Amount, plan.FeeLimitSun, CancellationToken.None, plan.ReviewedFees));
            }
            catch (RentalBillingHoldException ex)
            {
                App.LogActivity($"代付任务 #{row.Id} · 暂停支出 · {ex.Message}");
                Status = ex.Message;
                return;
            }
            catch (TimeoutException ex)
            {
                App.LogActivity($"代付任务 #{row.Id} · 超时，广播结果待核实");
                await MarkByProgressAsync(row.Id, ex.Message);
                Status = "回执超时，可在「转账记录 → 代付记录」查看交易哈希。";
                return;
            }
            catch (IOException ex)
            {
                await MarkByProgressAsync(row.Id, "广播结果未知：" + ex.Message);
                Status = "广播结果待核实，可在「转账记录 → 代付记录」查看详情。";
                return;
            }
            catch (Exception ex) when (ex is FormatException or InvalidDataException or InvalidOperationException or MainWalletException)
            {
                var message = ex is MainWalletException error ? DirectPaymentWindow.ErrorText(error) : ex.Message;
                App.LogActivity($"代付任务 #{row.Id} · 执行未完成 · {message}（{ex.GetType().Name}）");
                try { await _ledger.FailAsync(row.Id, message); }
                catch (Exception inner) when (inner is InvalidOperationException or IOException) { }
                Status = "执行未完成：" + message + "。可在「转账记录 → 代付记录」核对进度。";
                return;
            }
            catch (Exception ex)
            {
                await MarkByProgressAsync(row.Id, "执行中断：" + ex.GetType().Name + "；已广播的交易请按哈希核实");
                App.LogActivity($"代付任务 #{row.Id} · 执行中断 · {OperationDiagnostics.DatabaseFailure(ex)}");
                Status = "执行中断，可在「转账记录 → 代付记录」核对最新进度。";
                return;
            }
            // 两笔都成功后自动把匹配地址加入「收款观察」，并立即刷新该栏目（不依赖后台轮询）。
            if (outcome.State == DisbursementState.Completed && ReceiptWatches != null)
            {
                var added = await ReceiptWatches.AddFromTaskAsync(row.MatchedAddress, $"任务 #{row.Id}");
                App.LogActivity($"代付任务 #{row.Id} · 收款观察 · " + (added ? $"已加入匹配地址 {row.MatchedAddress}（24 小时）" : "该地址已在观察名单中"));
            }
            App.LogActivity($"代付任务 #{row.Id} · {(row with { State = outcome.State }).StateText} · {outcome.Message}");
            Status = outcome.State switch
            {
                DisbursementState.ManualReview or DisbursementState.AwaitingConfirmation => outcome.Message,
                DisbursementState.Completed => $"任务 #{row.Id} 已完成，交易哈希见「转账记录 → 代付记录」。",
                _ => $"任务 #{row.Id} 的最新进度见「转账记录 → 代付记录」。"
            };
        }
        finally
        {
            EndExecution(row.Id);
            if (_shell.SelectedTab == ShellTabs.Disbursement) await RefreshAsync();
            else await Payments.RefreshTaskHistoryIfVisibleAsync();
        }
    }

    /// <summary>按台账当前进度落盘失败：已广播的行转人工核实（附哈希），未广播的行转失败可重新确认。</summary>
    private async Task MarkByProgressAsync(long taskId, string message)
    {
        try
        {
            var current = await Task.Run(() => _ledger.Find(taskId));
            var hashes = current is { } r
                ? (r.FeeHash.Length > 0 ? "；费用补充哈希 " + r.FeeHash : "")
                  + (r.FirstHash.Length > 0 ? "；第一笔哈希 " + r.FirstHash : "")
                  + (r.SecondHash.Length > 0 ? "；第二笔哈希 " + r.SecondHash : "")
                : "";
            if (current is { State: DisbursementState.FirstPending or DisbursementState.SecondPending })
                await Task.Run(() => _ledger.MarkManualReviewAsync(taskId, message + hashes));
            else
                await Task.Run(() => _ledger.FailAsync(taskId, message));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { /* 状态已变化，刷新后按当前状态展示 */ }
    }

    private async Task ClearObservationsAsync()
    {
        if (_shutdownRequested || !_initialized) return;
        var token = _lifetime.Token;
        var snapshot = _engine.History.Snapshot();
        var through = await _ledger.LatestTaskIdAsync(token);
        if (token.IsCancellationRequested) return;
        const string message = "清空本次运行两个筛选项下的全部待办？尚未执行的任务将记为已取消。资金操作和转账回执仍可在「转账记录」查看。";
        if (MessageBox.Show(Application.Current.MainWindow, message, "清空本次待办", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var count = await _ledger.CancelUntouchedQueueAsync(_queueAfterId, through, token);
        _engine.History.Clear(snapshot);
        _queueAfterId = Math.Max(_queueAfterId, through);
        if (_shutdownRequested) return;
        Pages.Clear();
        await RefreshAsync();
        Status = $"本次待办已清空，{count:N0} 条未执行任务已取消。";
        App.LogActivity($"清空本次待办 · 已取消 {count:N0} 条未执行任务");
    }

    private async Task OpenSettingsAsync()
    {
        var options = await Task.Run(_ledger.Settings, _lifetime.Token);
        if (_shutdownRequested) return;
        var dialog = new DisbursementSettingsWindow(options) { Owner = Application.Current.MainWindow };
        if (dialog.ShowDialog() != true || dialog.Options is not { } updated) return;
        try
        {
            await Task.Run(() => _ledger.SaveSettingsAsync(updated));
            Status = updated.Enabled ? "观察设置已保存" : "观察登记已停用";
        }
        catch (FormatException ex) { Status = ex.Message; }
    }

    private void Report(Exception ex) { App.Log(ex); Status = "当前操作未完成：" + ex.GetType().Name; }

    /// <summary>确认执行不等整个两跳跑完：立刻返回，让用户可以继续选择其他任务并行执行。</summary>
    private Task LaunchConfirmAsync(DisbursementRow? row)
    {
        _ = RunConfirmAsync(row);
        return Task.CompletedTask;
    }

    private async Task RunConfirmAsync(DisbursementRow? row)
    {
        try { await ConfirmExecuteAsync(row); }
        catch (Exception ex) { Report(ex); }
    }

    internal void OnTabActivated() => _ = RefreshAsync();
}
