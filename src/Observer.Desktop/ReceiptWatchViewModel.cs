using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

/// <summary>匹配地址收款观察：观察名单与收款明细永久保存在本地台账，可单独或全部删除。
/// 每个地址按观察时长（默认 24 小时）查询是否有 USDT 转入；到期后停止查询但记录保留。</summary>
public sealed class ReceiptWatchViewModel : BindableModel
{
    private readonly DisbursementStore _ledger;
    private readonly Func<NodeConnection?> _connection;
    private readonly IChainReader? _probe;
    private readonly IAddressHistoryReader? _history;
    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(60) };
    private string _newAddress = "", _newLabel = "", _newHours = "24";
    private string _status = "观察名单保存在本地台账，永久保留，可单独或全部删除。";
    private ReceiptWatchRow? _selected;
    private Task _work = Task.CompletedTask;
    private bool _shutdownRequested;

    public ReceiptWatchViewModel(DisbursementStore ledger, Func<NodeConnection?> connection,
        IChainReader? probe, IAddressHistoryReader? history)
    {
        _ledger = ledger;
        _connection = connection;
        _probe = probe;
        _history = history;
        AddCommand = new AsyncCommand(AddAsync, Report);
        DeleteCommand = new AsyncCommand(DeleteSelectedAsync, Report);
        DeleteAllCommand = new AsyncCommand(DeleteAllAsync, Report);
        RefreshCommand = new AsyncCommand(() => _work = RefreshAsync(), Report);
        _timer.Tick += (_, _) => { if (!_shutdownRequested) _ = PollAsync(); };
        _timer.Start();
        _ = RefreshAsync();
    }

    public ObservableCollection<ReceiptWatchRow> Watches { get; } = [];
    public ObservableCollection<ReceiptPaymentRow> Payments { get; } = [];
    public string NewAddress { get => _newAddress; set => Set(ref _newAddress, value); }
    public string NewLabel { get => _newLabel; set => Set(ref _newLabel, value); }
    public string NewHours { get => _newHours; set => Set(ref _newHours, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public ICommand AddCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand DeleteAllCommand { get; }
    public ICommand RefreshCommand { get; }
    public ReceiptWatchRow? Selected
    {
        get => _selected;
        set { Set(ref _selected, value); Notify(nameof(HasSelection)); _ = LoadPaymentsAsync(); }
    }
    public bool HasSelection => _selected != null;

    public void RequestShutdown() => _shutdownRequested = true;

    /// <summary>转账成功后自动加入观察并立即刷新列表；返回是否新增。</summary>
    public async Task<bool> AddFromTaskAsync(string address, string label)
    {
        try
        {
            var added = await _ledger.EnsureReceiptWatchAsync(address, label, 24).ConfigureAwait(false);
            await RefreshAsync().ConfigureAwait(false);
            return added;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Status = "自动加入收款观察失败：" + ex.GetType().Name;
            return false;
        }
    }

    private void Report(Exception exception)
    {
        Status = "收款观察操作未完成（" + exception.GetType().Name + "）";
        App.Log(exception);
    }

    private async Task RefreshAsync()
    {
        IReadOnlyList<ReceiptWatchRow> rows = [];
        try { rows = await Task.Run(() => _ledger.ReadReceiptWatchesAsync()).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Report(ex); return; }
        await _dispatcher.InvokeAsync(() =>
        {
            var keep = _selected?.Id;
            Watches.Clear();
            foreach (var row in rows) Watches.Add(row);
            _selected = Watches.FirstOrDefault(r => r.Id == keep);
            Notify(nameof(Selected));
            Notify(nameof(HasSelection));
        });
        await LoadPaymentsAsync().ConfigureAwait(false);
    }

    private async Task LoadPaymentsAsync()
    {
        var watch = _selected;
        IReadOnlyList<ReceiptPaymentRow> payments = [];
        if (watch != null)
        {
            try { payments = await Task.Run(() => _ledger.ReadReceiptPaymentsAsync(watch.Id)).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Report(ex); return; }
        }
        if (_selected != watch) return;
        await _dispatcher.InvokeAsync(() =>
        {
            Payments.Clear();
            foreach (var payment in payments) Payments.Add(payment);
        });
    }

    private async Task AddAsync()
    {
        string address;
        try { address = OwnAddressLookup.Normalize(_newAddress); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidDataException)
        {
            Status = "地址格式或校验码无效，请填写完整 TRON 地址。";
            return;
        }
        var hours = int.TryParse(_newHours, out var parsed) ? Math.Clamp(parsed, 1, 24 * 365) : 24;
        try
        {
            await _ledger.AddReceiptWatchAsync(address, _newLabel.Trim(), hours);
            Status = $"已加入观察：{address}，观察 {hours} 小时。";
            NewAddress = ""; NewLabel = "";
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Report(ex); }
    }

    private async Task DeleteSelectedAsync()
    {
        if (_selected is not { } watch) { Status = "请先选中一条观察记录。"; return; }
        try
        {
            await _ledger.DeleteReceiptWatchAsync(watch.Id);
            _selected = null;
            Status = "已删除该观察记录及其收款明细。";
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Report(ex); }
    }

    private async Task DeleteAllAsync()
    {
        try
        {
            await _ledger.DeleteAllReceiptWatchesAsync();
            _selected = null;
            Status = "已删除全部观察记录与收款明细。";
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Report(ex); }
    }

    /// <summary>轮询当前有效的观察：读取地址历史转账，记下转入该地址的 USDT 付款；到期观察自动停止查询。</summary>
    /// <summary>把最近成功完成任务的匹配地址补进观察名单；返回新增数量。失败只记日志，不影响轮询。</summary>
    private async Task<int> SelfHealAsync(CancellationToken token)
    {
        try
        {
            var existing = await Task.Run(() => _ledger.ReadReceiptWatchesAsync(), token).ConfigureAwait(false);
            var known = existing.Select(row => row.Address).ToHashSet(StringComparer.Ordinal);
            var added = 0;
            foreach (var (address, taskId) in await Task.Run(() => _ledger.RecentCompletedMatchesAsync(TimeSpan.FromHours(72)), token).ConfigureAwait(false))
            {
                if (known.Contains(address)) continue;
                await _ledger.EnsureReceiptWatchAsync(address, $"任务 #{taskId}", 24, token).ConfigureAwait(false);
                known.Add(address);
                added++;
                App.LogActivity($"收款观察 · 已完成任务 #{taskId} 的匹配地址已自动加入：{address}");
            }
            return added;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Report(ex); return 0; }
    }

    private async Task PollAsync()
    {
        var node = _connection();
        if (node == null || _probe == null || _history == null)
        {
            Status = "节点或地址查询不可用，收款观察暂不查询。";
            return;
        }
        var token = CancellationToken.None;
        IReadOnlyList<ReceiptWatchRow> rows;
        try { rows = await Task.Run(() => _ledger.ReadReceiptWatchesAsync(), token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Report(ex); return; }
        // 自愈：最近 72 小时成功完成的任务，其匹配地址若还没加入观察就补上（不依赖执行进程是否触发）。
        // 补录后必须重新读一次名单，否则本轮 active 用的是旧列表，刚加入的地址要等下一轮才处理。
        var healed = await SelfHealAsync(token).ConfigureAwait(false);
        if (healed > 0)
        {
            try { rows = await Task.Run(() => _ledger.ReadReceiptWatchesAsync(), token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Report(ex); }
        }
        var now = DateTimeOffset.UtcNow;
        var active = rows.Where(row => row.ObserveUntil > now).ToArray();
        if (active.Length == 0)
        {
            if (healed > 0) await RefreshAsync().ConfigureAwait(false);
            return;
        }
        var lag = Math.Max(0, node.IndexLagSeconds) * 1000L;
        BlockHeader? boundary = null;
        var found = 0;
        foreach (var watch in active)
        {
            if (_shutdownRequested) return;
            try
            {
                var config = new MonitorConfig("receipt-watch", "", Chain.Tron, node.Endpoint, MainWalletAsset.TronUsdt,
                    watch.Address, 6, 0, ApiKey: node.ApiKey);
                boundary ??= await _probe.ReadHeaderAsync(config, await _probe.GetHeadAsync(config, token).ConfigureAwait(false), token).ConfigureAwait(false);
                var until = boundary.TimeUtc - lag;
                // 首次检查回溯 24 小时：把加入观察前刚发生的收款（例如本任务转给匹配地址的那笔）也补进明细。
                var from = watch.LastCheckedUtc > 0 ? watch.LastCheckedUtc : watch.CreatedUtc - 24L * 3600 * 1000;
                if (until <= from) continue;
                var window = new AddressWindow(watch.Address, config, from, until, boundary.Height, boundary.Hash, null, NewestFirst: true);
                var page = await _history.ReadPageAsync(window, token).ConfigureAwait(false);
                var payments = page.Events
                    .Where(e => e.To == watch.Address && e.Height > 0 && e.TxHash.Length > 0)
                    .Select(e => (TxHash: e.TxHash, Sender: e.From,
                        AmountSun: long.TryParse(e.RawAmount, out var raw) ? raw : 0L, BlockTimeUtc: e.TimeUtc))
                    .ToArray();
                if (payments.Length > 0)
                {
                    var added = await _ledger.AddReceiptPaymentsAsync(watch.Id, payments, token).ConfigureAwait(false);
                    found += added;
                }
                await _ledger.TouchReceiptWatchAsync(watch.Id, until, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException) { }
        }
        if (found > 0) Status = $"观察到 {found} 笔新的收款，已记入明细。";
        await RefreshAsync().ConfigureAwait(false);
    }
}
