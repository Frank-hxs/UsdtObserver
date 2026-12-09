using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using Observer.Core;
using Observer.Infrastructure;
namespace Observer.Desktop;

public sealed record ReceiptObservationRow(ReceiptWatchRow? Watch, DirectPaymentRecord? Payment, ReceiptPaymentRow? Receipt = null)
{
    public long Id => Watch?.Id ?? Payment!.Id;
    public string Recipient => Watch?.Address ?? Payment!.Recipient;
    public string Label => Watch?.Label ?? "";
    public string Added => Watch?.CreatedText ?? "—";
    public string Remaining => Watch?.RemainingText ?? "—";
    public string ReceiptStatusText => Payment?.ReceiptStatusText ?? (Receipt != null ? "已收到" : "未发现转账");
    public DirectPaymentState? State => Payment?.State;
    public bool Received => Payment?.State == DirectPaymentState.Confirmed || Receipt != null;
    public string TimeText => Payment?.TimeText ?? (Receipt != null
        ? DateTimeOffset.FromUnixTimeMilliseconds(Receipt.BlockTimeUtc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "—");
    public string AmountText => Payment?.AmountText ?? Receipt?.AmountText ?? "—";
    public string Owner => Payment?.Owner ?? Receipt?.Sender ?? "";
    public string Hash => Payment?.Hash ?? Receipt?.TxHash ?? "";
    public string Detail => Payment?.Detail ?? (Receipt != null ? "链上收款 " + Receipt.TxHash : "");
}

public sealed class DirectReceiptObservationViewModel : BindableModel
{
    private readonly WalletHistoryStore? _ledger;
    private readonly DirectPaymentService? _payments;
    private readonly DisbursementStore _watches;
    private readonly Func<NodeConnection?>? _connection;
    private readonly CancellationTokenSource _stop = new();
    private Task? _poll;
    private Task _manual = Task.CompletedTask;
    private Task _edit = Task.CompletedTask;
    private bool _visible, _checking, _editing;
    private long _beforePending = long.MaxValue;
    private long _beforeWatch = long.MaxValue;
    private DateTimeOffset _pollAfter;
    private int _filterIndex, _listIndex;
    private ReceiptObservationRow? _selected;
    private string _newAddress = "", _newLabel = "", _newHours = "24";
    private string _feedback = "";

    internal DirectReceiptObservationViewModel(WalletHistoryStore? ledger, DirectPaymentService? payments, string watchLedgerPath,
        Func<NodeConnection?>? connection = null)
    {
        _ledger = ledger;
        _payments = payments;
        _connection = connection;
        _watches = new(watchLedgerPath);
        Pages = new(long.MaxValue, ReadPageAsync, row => row.Id,
            _ => Feedback = "读取收款观察失败，请检查台账和 MySQL 连接。", 25);
        RefreshCommand = new AsyncCommand(Pages.RefreshAsync, Report);
        CheckCommand = new AsyncCommand(() => _manual = CheckAsync(), Report);
        AddCommand = new AsyncCommand(() => EditAsync(AddAsync), Report);
        DeleteCommand = new AsyncCommand(() => EditAsync(() => DeleteAsync(false)), Report);
        DeleteAllCommand = new AsyncCommand(() => EditAsync(() => DeleteAsync(true)), Report);
        if (ledger == null) Feedback = "请先在设置与维护中配置 MySQL。";
    }

    public CursorList<ReceiptObservationRow, long> Pages { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CheckCommand { get; }
    public ICommand AddCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand DeleteAllCommand { get; }
    public bool CanCheck => !_checking && _payments != null && !_stop.IsCancellationRequested && Selected?.Payment?.CanReadReceipt == true;
    public bool CanEdit => !_editing && !_stop.IsCancellationRequested;
    public bool CanDelete => CanEdit && ShowingWatches && Selected?.Watch != null;
    public bool CanClear => CanEdit && ShowingWatches;
    public bool ShowingWatches => ListIndex == 0;
    public string Feedback { get => _feedback; private set => Set(ref _feedback, value); }
    public string NewAddress { get => _newAddress; set => Set(ref _newAddress, value); }
    public string NewLabel { get => _newLabel; set => Set(ref _newLabel, value); }
    public string NewHours { get => _newHours; set => Set(ref _newHours, value); }

    public ReceiptObservationRow? Selected
    {
        get => _selected;
        set
        {
            if (_selected == value) return;
            Set(ref _selected, value);
            Notify(nameof(CanCheck));
            Notify(nameof(CanDelete));
        }
    }

    public int ListIndex
    {
        get => _listIndex;
        set
        {
            if (value is < 0 or > 1 || value == _listIndex) return;
            Set(ref _listIndex, value);
            Notify(nameof(ShowingWatches));
            Notify(nameof(CanDelete));
            Notify(nameof(CanClear));
            ReloadFirst();
        }
    }

    public int FilterIndex
    {
        get => _filterIndex;
        set
        {
            if (value is < 0 or > 2 || value == _filterIndex) return;
            Set(ref _filterIndex, value);
            ReloadFirst();
        }
    }

    private void ReloadFirst()
    {
        Selected = null;
        Pages.Clear();
        if (_visible) _ = Pages.FirstAsync();
    }

    internal void Start()
    {
        if (_ledger != null && _payments != null && !_stop.IsCancellationRequested)
            _poll ??= PollAsync(_stop.Token);
    }

    internal void SetVisible(bool visible)
    {
        _visible = visible && !_stop.IsCancellationRequested;
        if (!_visible) { Pages.Cancel(); return; }
        _ = Pages.RefreshAsync();
        Start();
    }

    internal void RequestShutdown()
    {
        _ = UiCancellation.Signal(_stop);
        SetVisible(false);
    }

    internal async Task ShutdownAsync()
    {
        RequestShutdown();
        if (_poll != null) await _poll;
        await _manual;
        await _edit;
    }

    private async Task<IReadOnlyList<ReceiptObservationRow>> ReadPageAsync(long before, int take, CancellationToken token)
    {
        var filter = (DirectReceiptFilter)FilterIndex;
        if (!ShowingWatches)
        {
            if (_ledger == null) return [];
            var transfers = await _ledger.DirectPageAsync(before, take, token, filter);
            return transfers.Select(row => new ReceiptObservationRow(null, row)).ToArray();
        }

        var rows = new List<ReceiptObservationRow>(take);
        while (rows.Count < take)
        {
            var addresses = await _watches.ReadManualReceiptWatchesPageAsync(before, take, token);
            if (addresses.Count == 0) break;
            var matched = _ledger == null ? new Dictionary<long, DirectPaymentRecord>()
                : await _ledger.ReadObservedDirectPaymentsAsync(addresses, token);
            var receipts = await _watches.ReadLatestReceiptPaymentsAsync(addresses.Select(a => a.Id).ToArray(), token);
            foreach (var address in addresses)
            {
                matched.TryGetValue(address.Id, out var payment);
                receipts.TryGetValue(address.Id, out var receipt);
                var received = payment?.State == DirectPaymentState.Confirmed || receipt != null;
                if ((filter == DirectReceiptFilter.Received && !received) || (filter == DirectReceiptFilter.NotReceived && received)) continue;
                rows.Add(new(address, payment, receipt));
                if (rows.Count == take) return rows;
            }
            if (addresses.Count < take) break;
            before = addresses[^1].Id;
        }
        return rows;
    }

    private Task EditAsync(Func<Task> action)
    {
        return CanEdit ? _edit = RunEditAsync(action) : Task.CompletedTask;
    }

    private async Task RunEditAsync(Func<Task> action)
    {
        _editing = true;
        Notify(nameof(CanEdit)); Notify(nameof(CanDelete)); Notify(nameof(CanClear));
        try { await action(); }
        finally
        {
            _editing = false;
            Notify(nameof(CanEdit)); Notify(nameof(CanDelete)); Notify(nameof(CanClear));
        }
    }

    private async Task AddAsync()
    {
        var address = OwnAddressLookup.Normalize(NewAddress);
        if (!int.TryParse(NewHours.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var hours) || hours is < 1 or > 8760)
            throw new FormatException("观察时长请输入 1 至 8760 小时。");
        try
        {
            var id = await _watches.AddReceiptWatchAsync(address, NewLabel.Trim(), hours, _stop.Token);
            NewAddress = NewLabel = "";
            Set(ref _listIndex, 0, nameof(ListIndex));
            Set(ref _filterIndex, 0, nameof(FilterIndex));
            Notify(nameof(ShowingWatches));
            Selected = null;
            Pages.Clear();
            if (_visible)
            {
                await Pages.FirstAsync();
                Selected = Pages.Rows.FirstOrDefault(row => row.Id == id);
            }
            Feedback = _ledger == null ? "已加入观察。配置 MySQL 后可以核对转账回执。" : "已加入观察。";
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        _beforeWatch = long.MaxValue;
    }

    private async Task DeleteAsync(bool all)
    {
        var watch = Selected?.Watch;
        if (!ShowingWatches || !all && watch == null) return;
        var prompt = all ? "清空手动加入的观察地址？" : $"删除该观察地址？\n{watch!.Address}";
        if (MessageBox.Show(prompt, "收款观察", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try
        {
            await _watches.DeleteManualReceiptWatchesAsync(all ? null : watch!.Id, _stop.Token);
            if (_visible) await Pages.FirstAsync();
            Feedback = all ? "观察名单已清空。" : "已删除该观察地址。";
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task CheckAsync()
    {
        if (!CanCheck || Selected?.Payment is not { } row) return;
        _checking = true;
        Notify(nameof(CanCheck));
        try
        {
            Feedback = "正在按交易哈希核对链上回执…";
            var result = await _payments!.CheckReceiptAsync(row, _stop.Token);
            if (!_visible || _stop.IsCancellationRequested) return;
            await RefreshPreservingSelectionAsync();
            Feedback = result;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { if (_visible) Report(ex); }
        finally { _checking = false; Notify(nameof(CanCheck)); }
    }

    /// <summary>逐条查询观察地址在链上收到的 USDT 转账（TronGrid v1 TRC20 明细，only_to）。失败只吞掉，不影响列表。</summary>
    private async Task FetchChainReceiptsAsync(IReadOnlyList<ReceiptWatchRow> watches, CancellationToken token)
    {
        if (_connection?.Invoke() is not { } node || watches.Count == 0) return;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        foreach (var watch in watches)
        {
            if (token.IsCancellationRequested || _stop.IsCancellationRequested) return;
            var batch = new List<(string TxHash, string Sender, long AmountSun, long BlockTimeUtc)>();
            try
            {
                var since = watch.LastCheckedUtc > 0 ? watch.LastCheckedUtc : watch.CreatedUtc - 24L * 3600 * 1000;
                var url = node.Endpoint.TrimEnd('/') + "/v1/accounts/" + watch.Address +
                    "/transactions/trc20?only_to=true&limit=20&contract_address=" + UsdtContract +
                    "&min_timestamp=" + since.ToString(CultureInfo.InvariantCulture);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrEmpty(node.ApiKey)) request.Headers.Add("TRON-PRO-API-KEY", node.ApiKey);
                using var response = await http.SendAsync(request, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in data.EnumerateArray())
                {
                    if (!item.TryGetProperty("transaction_id", out var hashElement) || hashElement.ValueKind != JsonValueKind.String ||
                        !item.TryGetProperty("value", out var valueElement) || valueElement.ValueKind != JsonValueKind.String ||
                        !item.TryGetProperty("block_timestamp", out var timeElement) || !timeElement.TryGetInt64(out var stamp)) continue;
                    if (!long.TryParse(valueElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) continue;
                    var sender = item.TryGetProperty("from", out var fromElement) && fromElement.ValueKind == JsonValueKind.String
                        ? fromElement.GetString() ?? "" : "";
                    batch.Add((hashElement.GetString()!, sender, value, stamp));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            if (batch.Count > 0) await _watches.AddReceiptPaymentsAsync(watch.Id, batch, token).ConfigureAwait(false);
            // 记录本轮检查时间：重启后从上次检查点继续，不重复扫历史。
            await _watches.TouchReceiptWatchAsync(watch.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), token).ConfigureAwait(false);
        }
    }

    private const string UsdtContract = "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t";

    private async Task PollAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(45));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (_checking || _editing || DateTimeOffset.UtcNow < _pollAfter) continue;
                try
                {
                    const int perRound = 4;
                    var since = DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeMilliseconds();
                    IReadOnlyList<DirectPaymentRecord> pending;
                    if (_visible && !ShowingWatches)
                    {
                        pending = await _ledger!.DirectPageAsync(_beforePending, perRound, token, DirectReceiptFilter.AwaitingConfirmation, since);
                        _beforePending = pending.Count < perRound ? long.MaxValue : pending[^1].Id;
                    }
                    else
                    {
                        var watches = await _watches.ReadManualReceiptWatchesPageAsync(_beforeWatch, perRound, token,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        _beforeWatch = watches.Count < perRound ? long.MaxValue : watches[^1].Id;
                        // 收款观察的核心：直接查链上有没有从外部转入的 USDT（不依赖直付台账）。
                        await FetchChainReceiptsAsync(watches, token);
                        var latest = await _ledger!.ReadObservedDirectPaymentsAsync(watches, token);
                        pending = latest.Values.Where(row => row.CanCheckReceipt).DistinctBy(row => row.Hash).ToArray();
                    }
                    foreach (var row in pending)
                    {
                        if (_checking || _editing) break;
                        await _payments!.CheckReceiptAsync(row, token);
                    }
                    if (_visible && !_checking && !_editing && !Pages.IsLoading) await RefreshPreservingSelectionAsync();
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (SourceRequestException ex) when (ex.QuotaExhausted || ex.RetryAfter.HasValue)
                {
                    _pollAfter = DateTimeOffset.UtcNow + (ex.RetryAfter ?? TimeSpan.FromHours(1));
                    Report(ex);
                }
                catch (Exception ex) { if (_visible) Report(ex); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task RefreshPreservingSelectionAsync()
    {
        var id = Selected?.Id;
        var list = ListIndex;
        var filter = FilterIndex;
        await Pages.RefreshAsync();
        if (_visible && id.HasValue && Selected == null && list == ListIndex && filter == FilterIndex)
            Selected = Pages.Rows.FirstOrDefault(row => row.Id == id);
    }

    private void Report(Exception error) => Feedback = DirectPaymentWindow.ErrorText(error);
}
