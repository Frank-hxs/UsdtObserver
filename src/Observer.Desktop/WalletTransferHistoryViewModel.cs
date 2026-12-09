using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed class WalletTransferHistoryViewModel : BindableModel
{
    private const int TaskSection = 0;
    private const int ChainSection = 1;
    private const int DirectSection = 2;
    private readonly WalletHistoryStore? _ledger;
    private readonly WalletTransferSync? _sync;
    private readonly DirectPaymentService? _direct;
    private Task _receiptWork = Task.CompletedTask;
    private int _historySection;
    private bool _windowOpen, _checkingReceipt;
    private string _directError = "", _receiptMessage = "";
    private DirectPaymentRecord? _selectedDirect;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private Task? _worker;
    private bool _visible, _force, _running;
    private string _status = "等待首次同步";
    private string _readError = "";
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string ReadError { get => _readError; private set => Set(ref _readError, value); }
    public bool IsEmpty => Pages.Rows.Count == 0 && ReadError.Length == 0;
    public string DatabaseLocation => HistorySection == TaskSection ? "任务台账 / " + TaskHistory.DatabasePath
        : _ledger == null ? "尚未配置 MySQL" : "MySQL / " + (HistorySection == ChainSection ? _ledger.DatabaseName : _ledger.DirectDatabaseName);
    public bool CanSync => _sync != null && !_running && !_stop.IsCancellationRequested;
    public CursorList<WalletTransferEntry, WalletTransferKey> Pages { get; }
    public ICommand SyncCommand { get; }
    public ICommand OpenPaymentCommand { get; }
    internal Func<CancellationToken, Task<DirectPaymentLimits>>? ReadPaymentLimits { get; set; }
    internal ApplicationPaths RentalPaths { get; init; } = new(AppContext.BaseDirectory);
    public ICommand CheckReceiptCommand { get; }
    public CursorList<DirectPaymentRecord,long> DirectPages { get; }
    public DirectReceiptObservationViewModel ReceiptObservation { get; }
    public TaskTransferHistoryViewModel TaskHistory { get; }
    public ICommand OpenTaskHistoryCommand { get; }
    public bool CanOpenPayment => _direct != null && !_windowOpen && !_stop.IsCancellationRequested;
    public string PaymentHint => _direct == null ? "请在数据库设置中连接 MySQL，然后重新打开主程序。" : "查看付款钱包并填写收款地址、金额。";
    public bool CanCheckReceipt => _direct != null && SelectedDirect?.CanReadReceipt == true && !_checkingReceipt && !_stop.IsCancellationRequested;
    public bool NoDirectRows => DirectPages.Rows.Count == 0 && DirectError.Length == 0;
    public string DirectError { get => _directError; private set { Set(ref _directError, value); Notify(nameof(NoDirectRows)); } }
    public string ReceiptMessage { get => _receiptMessage; private set => Set(ref _receiptMessage, value); }
    public DirectPaymentRecord? SelectedDirect
    {
        get => _selectedDirect;
        set { if (_selectedDirect == value) return; Set(ref _selectedDirect, value); ReceiptMessage = ""; Notify(nameof(CanCheckReceipt)); }
    }
    public int HistorySection
    {
        get => _historySection;
        set { if (value is < TaskSection or > DirectSection || value == _historySection) return; Set(ref _historySection, value); Notify(nameof(DatabaseLocation)); if (_visible) SetVisible(true); }
    }
    public event Action? OpenHistory;

    public WalletTransferHistoryViewModel(WalletHistoryStore? ledger, WalletTransferSync? sync, DirectPaymentService? direct = null)
        : this(ledger, sync, direct, Path.Combine(AppContext.BaseDirectory, "data", "disbursements.db")) { }

    public WalletTransferHistoryViewModel(WalletHistoryStore? ledger, WalletTransferSync? sync, DirectPaymentService? direct,
        string taskLedgerPath, Func<NodeConnection?>? connection = null)
    {
        _ledger = ledger; _sync = sync; _direct = direct;
        ReceiptObservation = new(ledger, direct, taskLedgerPath, connection);
        TaskHistory = new(taskLedgerPath);
        OpenTaskHistoryCommand = new UiCommand(parameter =>
        {
            if (_visible && HistorySection == TaskSection) { _ = TaskHistory.Pages.FirstAsync(); return; }
            TaskHistory.Pages.Clear();
            HistorySection = TaskSection;
            OpenHistory?.Invoke();
        });
        DirectPages = new(long.MaxValue, ReadDirectAsync, row => row.Id, _ => DirectError = "读取普通转账记录失败，请检查 MySQL 连接。", 25);
        DirectPages.Applied += () => Notify(nameof(NoDirectRows));
        OpenPaymentCommand = new AsyncCommand(OpenPaymentAsync, e => ReceiptMessage = DirectPaymentWindow.ErrorText(e));
        CheckReceiptCommand = new AsyncCommand(() => _receiptWork = CheckSelectedReceiptAsync(), e => ReceiptMessage = DirectPaymentWindow.ErrorText(e));
        Pages = new(WalletTransferKey.First, ReadPageAsync, r => r.PageKey, _ =>
        {
            ReadError = "读取转账记录失败，请检查 MySQL 连接"; Notify(nameof(IsEmpty));
        }, 25);
        Pages.Applied += () => Notify(nameof(IsEmpty));
        SyncCommand = new UiCommand(_ => RequestSync());
        if (ledger == null) Status = "请在设置中连接 MySQL 并导入主钱包";
        else if (sync == null) Status = "显示主程序已同步的链上转出记录";
    }

    private async Task<IReadOnlyList<DirectPaymentRecord>> ReadDirectAsync(long before, int take, CancellationToken token)
    {
        if (_ledger == null) return [];
        var rows = await Task.Run(() => _ledger.DirectPageAsync(before, take, token), token);
        if (!token.IsCancellationRequested) DirectError = "";
        return rows;
    }

    private async Task OpenPaymentAsync()
    {
        if (!CanOpenPayment) return;
        _windowOpen = true; Notify(nameof(CanOpenPayment));
        try
        {
            var dialog = new DirectPaymentWindow(_direct!, _stop.Token, ReadPaymentLimits, RentalPaths) { Owner = Application.Current.MainWindow };
            dialog.ShowDialog();
            if (!dialog.HasRecord || _stop.IsCancellationRequested) return;
            HistorySection = DirectSection;
            if (dialog.ShowHistory) OpenHistory?.Invoke();
            await DirectPages.FirstAsync();
        }
        finally { _windowOpen = false; Notify(nameof(CanOpenPayment)); }
    }

    private async Task CheckSelectedReceiptAsync()
    {
        if (!CanCheckReceipt || SelectedDirect is not { } row) return;
        _checkingReceipt = true; Notify(nameof(CanCheckReceipt));
        try
        {
            var message = await _direct!.CheckReceiptAsync(row, _stop.Token);
            if (_visible && HistorySection == DirectSection)
            {
                await DirectPages.RefreshAsync();
                if (SelectedDirect == null || SelectedDirect.Id == row.Id)
                {
                    SelectedDirect = DirectPages.Rows.FirstOrDefault(r => r.Id == row.Id);
                    ReceiptMessage = message;
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { if (SelectedDirect?.Id == row.Id) ReceiptMessage = DirectPaymentWindow.ErrorText(e); }
        finally { _checkingReceipt = false; Notify(nameof(CanCheckReceipt)); }
    }

    private async Task<IReadOnlyList<WalletTransferEntry>> ReadPageAsync(WalletTransferKey cursor, int take, CancellationToken token)
    {
        if (_ledger == null) return [];
        var rows = await Task.Run(() => _ledger.ReadPageAsync(cursor, take, token), token);
        if (!token.IsCancellationRequested) { ReadError = ""; Notify(nameof(IsEmpty)); }
        return rows;
    }
    public void Start()
    {
        ReceiptObservation.Start();
        if (_sync != null && _worker == null && !_stop.IsCancellationRequested) _worker = RunAsync(_stop.Token);
    }
    public void SetVisible(bool visible)
    {
        visible = visible && !_stop.IsCancellationRequested;
        _visible = visible;
        if (visible && HistorySection == ChainSection) _ = Pages.RefreshAsync(); else Pages.Cancel();
        if (visible && HistorySection == DirectSection) _ = DirectPages.RefreshAsync(); else DirectPages.Cancel();
        if (visible && HistorySection == TaskSection) _ = TaskHistory.Pages.RefreshAsync(); else TaskHistory.Pages.Cancel();
    }
    internal Task RefreshTaskHistoryIfVisibleAsync() => _visible && HistorySection == TaskSection && !_stop.IsCancellationRequested
        ? TaskHistory.Pages.RefreshFirstIfIdleAsync() : Task.CompletedTask;
    public void RequestSync()
    {
        if (_sync == null || _stop.IsCancellationRequested) return;
        _force = true;
        if (_wake.CurrentCount == 0) _wake.Release();
    }
    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                _running = true; Notify(nameof(CanSync));
                Status = "正在核对主钱包链上转出…";
                var wait = TimeSpan.FromMinutes(2);
                bool force = _force; _force = false;
                try
                {
                    var result = await Task.Run(() => _sync!.ReadRoundAsync(token, force), token);
                    Status = result.Wallets == 0 ? "尚未导入主钱包" : result.Incomplete > 0 ? $"有 {result.Incomplete} 个钱包的回执尚未核实，稍后继续" :
                        result.More ? "正在补齐历史记录，已确认的转出可立即查看" : $"已检查 {result.Wallets} 个主钱包 · {DateTime.Now:HH:mm:ss}";
                    if (result.More) wait = TimeSpan.FromSeconds(5);
                    if (_visible)
                    {
                        if (HistorySection == ChainSection) await Pages.RefreshFirstIfIdleAsync();
                        else if (HistorySection == DirectSection) await DirectPages.RefreshFirstIfIdleAsync();
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (SourceRequestException e) when (e.QuotaExhausted || e.RetryAfter.HasValue)
                {
                    Status = e.QuotaExhausted ? "节点额度耗尽，转账记录同步已暂停" : "节点限流，等待恢复";
                    wait = e.RetryAfter ?? (e.QuotaExhausted ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(5));
                }
                catch (InvalidOperationException) { Status = "请检查 TRON 主网节点与转账记录库的配置"; }
                catch (Exception e)
                {
                    Status = e is HttpRequestException or InvalidDataException ? "节点资料未核实，保留同步进度" : "同步暂未完成，请检查数据库与节点连接";
                }
                finally { _running = false; Notify(nameof(CanSync)); }
                await _wake.WaitAsync(TimeSpan.FromSeconds(Math.Clamp(wait.TotalSeconds, 5, 86400)), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    public void RequestShutdown() { _ = UiCancellation.Signal(_stop); SetVisible(false); ReceiptObservation.RequestShutdown(); }
    public async Task ShutdownAsync()
    {
        RequestShutdown();
        if (_worker != null) await _worker;
        await _receiptWork;
        await ReceiptObservation.ShutdownAsync();
        _direct?.Dispose();
    }
}
