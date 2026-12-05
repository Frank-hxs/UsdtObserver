using System.Collections.ObjectModel;
using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed class TransactionBrowserViewModel : BindableModel
{
    private readonly ObserverStore _store;
    private readonly List<TransactionCursor?> _cursors = [null];
    private int _pageIndex;
    private long? _snapshot, _revision;
    private TransactionSearch _applied = new();
    private CancellationTokenSource? _query;
    private int _request;
    private bool _busy, _hasMore;
    public ObservableCollection<TransactionRow> Rows { get; } = [];
    public ObservableCollection<Choice<string>> Tasks { get; } = [];
    public IReadOnlyList<Choice<Chain?>> Networks { get; } = [new("全部网络", null), new("TRON", Chain.Tron), new("Ethereum", Chain.Ethereum), new("BSC", Chain.Bsc)];
    public IReadOnlyList<Choice<TransactionField>> Fields { get; } = [new("地址或哈希", TransactionField.Any), new("发送地址", TransactionField.Sender), new("接收地址", TransactionField.Recipient), new("交易哈希", TransactionField.Hash)];
    public IReadOnlyList<Choice<TextMatch>> Matches { get; } = [new("开头匹配", TextMatch.Prefix), new("完整匹配", TextMatch.Exact)];
    public IReadOnlyList<Choice<TransferDirection>> Directions { get; } = [new("全部方向", TransferDirection.All), new("转入（含自转）", TransferDirection.Incoming), new("转出（含自转）", TransferDirection.Outgoing)];
    private string _keyword = "", _watch = "@active", _minimum = "", _maximum = "", _message = "填写条件后点击搜索，或按 Enter；开头匹配至少 4 个字符。";
    public string Keyword { get => _keyword; set => Set(ref _keyword, value); }
    public string Watch { get => _watch; set => Set(ref _watch, value); }
    public string Minimum { get => _minimum; set => Set(ref _minimum, value); }
    public string Maximum { get => _maximum; set => Set(ref _maximum, value); }
    public string Message { get => _message; private set => Set(ref _message, value); }
    public Chain? Network { get; set; }
    public TransactionField Field { get; set; }
    public TextMatch Match { get; set; } = TextMatch.Prefix;
    public TransferDirection Direction { get; set; }
    private DateTime? _fromDate, _toDate;
    public DateTime? FromDate { get => _fromDate; set => Set(ref _fromDate, value); }
    public DateTime? ToDate { get => _toDate; set => Set(ref _toDate, value); }
    private bool _hasLoaded;
    private DateTimeOffset? _loadedAt;
    public bool HasLoaded { get => _hasLoaded; private set { Set(ref _hasLoaded, value); Notify(nameof(Empty)); Notify(nameof(PageSummary)); } }
    private TransactionRow? _selected;
    public TransactionRow? Selected { get => _selected; set { Set(ref _selected, value); Notify(nameof(HasSelection)); Notify(nameof(Details)); } }
    public bool HasSelection => Selected != null;
    public string Details => Selected is not { } row ? "选择交易，查看完整地址、哈希、合约与区块。" : $"{row.Chain} · {row.Time} · {row.Direction} · {row.Amount} USDT · 区块 {row.Height}\n发送：{row.From}\n接收：{row.To}\n哈希：{row.Hash}\n合约：{row.Contract}";
    public bool Busy { get => _busy; private set { Set(ref _busy, value); Notify(nameof(PageSummary)); } }
    public bool CanPrevious => _pageIndex > 0 && !Busy;
    public bool CanNext => _hasMore && !Busy;
    public bool Empty => HasLoaded && Rows.Count == 0 && !Busy;
    public string PageSummary => Busy ? "正在查询本地记录…" : !HasLoaded ? "尚未获取 · 点击手动获取 / 搜索" : $"第 {_pageIndex + 1} 页 · 本页 {Rows.Count} 条 · 手动查询 {_loadedAt:HH:mm:ss}";
    public ICommand SearchCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand ClearViewCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand PreviousCommand { get; }
    public ICommand LatestCommand { get; }
    public ICommand RangeCommand { get; }
    public ICommand CopyCommand { get; }
    public ICommand ExplorerCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand CancelCommand { get; }
    public TransactionBrowserViewModel(ObserverStore store)
    {
        _store = store;
        CancelCommand = new UiCommand(_ => { Cancel(); Message = "已取消本次查询；不会自动重新请求"; });
        SearchCommand = new AsyncCommand(ApplyAsync, Report);
        ClearViewCommand = new UiCommand(_ => { Cancel(); ++_request; Busy = false; ResetPaging(); Message = "当前列表已清空，交易账本与筛选条件保留；可手动重新获取"; });
        ResetCommand = new AsyncCommand(async () =>
        {
            Keyword = Minimum = Maximum = ""; Watch = "@active"; FromDate = ToDate = null;
            Network = null; Field = TransactionField.Any; Match = TextMatch.Prefix; Direction = TransferDirection.All;
            foreach (var name in new[] { nameof(Network), nameof(Field), nameof(Match), nameof(Direction) }) Notify(name);
            Cancel(); ++_request; Busy = false; ResetPaging();
            Message = "筛选已清空，点击手动获取 / 搜索后查询本地记录";
            await Task.CompletedTask;
        }, Report);
        LatestCommand = new AsyncCommand(ApplyAsync, Report);
        NextCommand = new AsyncCommand(NextPageAsync, Report);
        PreviousCommand = new AsyncCommand(PreviousPageAsync, Report);
        RangeCommand = new UiCommand(p => { var days = int.TryParse(p?.ToString(), out var d) ? d : 0; FromDate = days == 0 ? null : DateTime.Today.AddDays(1 - days); ToDate = days == 0 ? null : DateTime.Today; Message = "日期条件已更新；点击手动获取 / 搜索后应用"; });
        CopyCommand = new UiCommand(p =>
        {
            if (Selected == null) return;
            try { Clipboard.SetText(p?.ToString() switch { "from" => Selected.From, "to" => Selected.To, _ => Selected.Hash }); Message = "完整内容已复制"; }
            catch (System.Runtime.InteropServices.COMException) { Message = "剪贴板暂时忙，请稍后再试"; }
        });
        ExplorerCommand = new UiCommand(_ =>
        {
            if (Selected == null) return;
            try { Process.Start(new ProcessStartInfo(TransactionExport.Explorer(Selected.Chain, Selected.Hash).AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FormatException or InvalidOperationException) { Message = "无法打开浏览器，可复制哈希查询"; }
        });
        ExportCommand = new AsyncCommand(async () =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "CSV 交易记录|*.csv", FileName = $"transactions-page-{_pageIndex + 1}-{DateTime.Now:yyyyMMddHHmmss}.csv" };
            if (dialog.ShowDialog() != true) return;
            var rows = Rows.ToArray(); await System.IO.File.WriteAllTextAsync(dialog.FileName, TransactionExport.Csv(rows), new UTF8Encoding(true)); Message = $"已导出本页 {rows.Length} 条；包含完整公开地址及哈希";
        }, Report);
    }
    public async Task ReloadTasksAsync()
    {
        var configs = await Task.Run(_store.Configs); Tasks.Clear(); Tasks.Add(new("现有任务地址", "@active")); Tasks.Add(new("全部本地历史", ""));
        foreach (var c in configs) Tasks.Add(new($"{c.Label} · {c.Chain} · …{c.Address[^Math.Min(6, c.Address.Length)..]}", c.Id));
        if (!Tasks.Any(t => t.Value == Watch)) Watch = "@active";
        if (_applied.WatchId is not ("@active" or "") && !configs.Any(c => c.Id == _applied.WatchId)) { _applied = _applied with { WatchId = "@active" }; ResetPaging(); }
    }
    public async Task NextPageAsync()
    {
        if (!CanNext || Rows.Count == 0) return;
        var oldPage = _pageIndex; var request = _request + 1;
        var last = Rows[^1]; _cursors.RemoveRange(_pageIndex + 1, _cursors.Count - _pageIndex - 1); _cursors.Add(new(last.TimeUtc, last.Id)); _pageIndex++;
        if (!await LoadAsync() && _request == request) { _pageIndex = oldPage; Notify(nameof(PageSummary)); Notify(nameof(CanPrevious)); Notify(nameof(CanNext)); }
    }
    public async Task PreviousPageAsync()
    {
        if (!CanPrevious) return;
        var oldPage = _pageIndex; var request = _request + 1; _pageIndex--;
        if (!await LoadAsync() && _request == request) { _pageIndex = oldPage; Notify(nameof(PageSummary)); Notify(nameof(CanPrevious)); Notify(nameof(CanNext)); }
    }
    public async Task ApplyAsync()
    {
        long? Time(DateTime? date, bool end) => date == null ? null : new DateTimeOffset(end ? date.Value.Date.AddDays(1) : date.Value.Date).ToUnixTimeMilliseconds();
        _applied = new TransactionSearch(Keyword, Field, Match, Network, Watch, Direction, Time(FromDate, false), Time(ToDate, true), Minimum, Maximum).Validate();
        ResetPaging(); await LoadAsync();
    }
    private void ResetPaging() { _pageIndex = 0; _cursors.Clear(); _cursors.Add(null); _snapshot = null; _hasMore = false; Rows.Clear(); Selected = null; HasLoaded = false; Notify(nameof(CanNext)); Notify(nameof(CanPrevious)); }
    public async Task FindAsync(string hash)
    {
        Keyword = hash; Watch = ""; Minimum = Maximum = ""; FromDate = ToDate = null; Network = null;
        Field = TransactionField.Hash; Match = TextMatch.Exact; Direction = TransferDirection.All;
        foreach (var name in new[] { nameof(Network), nameof(Field), nameof(Match), nameof(Direction) }) Notify(name);
        await ApplyAsync();
    }
    public async Task ShowTaskAsync(string id)
    {
        Keyword = Minimum = Maximum = ""; Watch = id; FromDate = ToDate = null; Network = null;
        Field = TransactionField.Any; Match = TextMatch.Prefix; Direction = TransferDirection.All;
        foreach (var name in new[] { nameof(Network), nameof(Field), nameof(Match), nameof(Direction) }) Notify(name);
        await ApplyAsync();
    }
    private async Task<bool> LoadAsync()
    {
        _query?.Cancel(); var cancellation = new CancellationTokenSource(); _query = cancellation; var request = ++_request; Busy = true;
        Notify(nameof(CanNext)); Notify(nameof(CanPrevious)); Notify(nameof(Empty));
        try
        {
            var filter = _applied; var cursor = _cursors[_pageIndex]; var snapshot = _snapshot; var revision = _revision;
            var result = await Task.Run(() => _store.SearchTransactions(filter, cursor, snapshot, revision, cancellation.Token));
            if (request != _request || cancellation.IsCancellationRequested) return false;
            if (result.Reset) { ResetPaging(); Message = "确认数据已变化，分页已回到最新结果"; }
            else Message = $"查询本地已确认记录 · {(filter.WatchId == "" ? "全部历史，含旧采集记录" : "所选监控范围")} · 未查询到不代表链上没有交易";
            var selectedId = Selected?.Id; Rows.Clear(); foreach (var row in result.Rows) Rows.Add(row);
            Selected = Rows.FirstOrDefault(r => r.Id == selectedId); _snapshot = result.SnapshotId; _revision = result.Revision; _hasMore = result.HasMore;
            _loadedAt = DateTimeOffset.Now; HasLoaded = true;
            return true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is TimeoutException or FormatException or DbException or System.IO.IOException) { if (request == _request) Report(ex); }
        finally
        {
            cancellation.Dispose(); if (ReferenceEquals(_query, cancellation)) _query = null;
            if (request == _request) { Busy = false; Notify(nameof(CanNext)); Notify(nameof(CanPrevious)); Notify(nameof(Empty)); }
        }
        return false;
    }
    public void Cancel() => _ = UiCancellation.Signal(_query);
    private void Report(Exception ex) => Message = ex is FormatException or TimeoutException ? ex.Message : "本地查询未完成，请保留数据并检查诊断记录";
}
