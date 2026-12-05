using System.Collections.ObjectModel;
using System.Data.Common;
using System.Windows;
using System.Windows.Input;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed class FollowTrackingViewModel(ObserverStore store) : BindableModel
{
    private string _watch = "", _address = "", _message = "确认 A→B 后自动跟踪 B→C；初次会回溯设置窗口内的本地首跳记录。", _summary = "等待读取";
    private string _focusFirstHash = "", _focusSecondHash = "", _focusC = "";
    private bool _busy, _outgoingOnly;
    private bool _synchronizingRows, _synchronizingPaths, _selectionUnavailable, _pathSelectionUnavailable, _isPinnedSelection;
    private int _request, _pathRequest;
    private long? _pathsParentId, _pinnedId;
    private FollowFilter _applied = new("", "", false, "");
    private CancellationTokenSource? _query, _pathQuery;
    private FollowTargetRow? _selected;
    private FollowPathRow? _selectedPath;
    private PageNavigation<long>? _targetsPage;
    private PageNavigation<TransactionCursor>? _pathsPage;
    private static readonly TransactionCursor FirstPath = new(-1, 0);
    public PageNavigation<long> TargetPages => _targetsPage ??= new(long.MaxValue,
        (key, page) => RefreshAppliedAsync(false, before: key, number: page), Report);
    public PageNavigation<TransactionCursor> PathPages => _pathsPage ??= new(FirstPath,
        (key, page) => LoadPathsAsync(Selected, after: key, number: page), Report);
    public ObservableCollection<FollowTargetRow> Rows { get; } = [];
    public ObservableCollection<FollowPathRow> Paths { get; } = [];
    public ObservableCollection<Choice<string>> Tasks { get; } = [];
    public string Watch { get => _watch; set { Set(ref _watch, value); Notify(nameof(HasPendingFilters)); } }
    public string Address { get => _address; set { Set(ref _address, value); Notify(nameof(HasPendingFilters)); } }
    public bool OutgoingOnly { get => _outgoingOnly; set { Set(ref _outgoingOnly, value); Notify(nameof(HasPendingFilters)); } }
    public bool HasPendingFilters => Watch != _applied.Watch || Address.Trim() != _applied.Address || OutgoingOnly != _applied.Outgoing;
    public bool IsPinnedSelection { get => _isPinnedSelection; private set { Set(ref _isPinnedSelection, value); NotifySelectionNotice(); } }
    public bool HasSelectionNotice => _selectionUnavailable || IsPinnedSelection || _focusFirstHash.Length > 0;
    public string SelectionStatus => _selectionUnavailable ? "正在查看的首跳已删除或不在本地结果中；点击「回到最新」查看其他线索。"
        : IsPinnedSelection ? "已固定当前首跳：它已移出最新100条，仍继续刷新该链及所选C；点击「回到最新」解除固定。"
        : _applied.ObservationId.HasValue ? "已定位所选重点观察的首跳和 B→C 交易，点击「回到最新」解除定位。"
        : _focusFirstHash.Length > 0 ? "已定位通知关联首跳，仅显示该链；点击「回到最新」解除定位并查看当前筛选范围。"
        : "列表自动刷新；已选首跳和C保持不变，筛选条件点击搜索后应用。";
    public bool Busy { get => _busy; private set { Set(ref _busy, value); Notify(nameof(Empty)); } }
    public bool Empty => !Busy && Rows.Count == 0;
    public string Message { get => _message; private set => Set(ref _message, value); }
    public string Summary { get => _summary; private set => Set(ref _summary, value); }
    public FollowTargetRow? Selected
    {
        get => _selected;
        set
        {
            if (_synchronizingRows || ReferenceEquals(_selected, value)) return;
            _selectionUnavailable = false; NotifySelectionNotice();
            IsPinnedSelection = value != null && value.Id == _pinnedId;
            SetSelected(value); _ = LoadPathsAsync(value);
        }
    }
    public FollowPathRow? SelectedPath
    {
        get => _selectedPath;
        set { if (!_synchronizingPaths) { _pathSelectionUnavailable = false; SetSelectedPath(value); } }
    }
    public bool HasSelectedPath => SelectedPath != null;
    public string Details => Selected is not { } row ? "选择首跳线索，查看完整 A、B 地址、覆盖范围及下方 B→C 记录。"
        : $"{row.Label} · {row.State} · 已查询至 {row.Coverage}\nA：{row.A}\nB：{row.B}\nA→B：{row.FirstAmount} USDT · {row.FirstTime} · 哈希 {row.FirstHash}\n跟踪截止：{row.Until}\n采集/终止说明：{row.Error}"
          + (SelectedPath is { } path ? $"\nC：{path.C}\nB→C：{path.SecondAmount} USDT · {path.SecondTime} · 哈希 {path.SecondHash}\nB→C 区块：{path.SecondHeight}\nC观察：{path.Observation} · 固定截止 {path.Deadline}\n核验进度：{path.Progress}\nB已核验至：{CoverageDetail(path.BCoverage, path.BError)}\nC已核验至：{CoverageDetail(path.CCoverage, path.CError)}\n终止/不确定证据：{path.ReasonHash} · 地址 {path.ReasonAddress}" : "\n下方显示该首跳之后的已确认正额转出；补查或排队中不能据此断言 B 没有转账。");
    private static string CoverageDetail(string coverage, string error) =>
        (coverage.Length > 0 ? coverage : "等待完整覆盖") + (error.Length > 0 ? " · " + error : "");
    public ICommand RefreshCommand => _refresh ??= new AsyncCommand(RefreshAsync, Report);
    public ICommand ResetCommand => _reset ??= new AsyncCommand(async () => { Watch = Address = ""; OutgoingOnly = false; TargetPages.Reset(); PathPages.Reset(); ClearFocus(); await RefreshAsync(); }, Report);
    public ICommand TotalsCommand => _totals ??= new AsyncCommand(async () =>
    {
        using var request = new CancellationTokenSource();
        _totalQuery = request;
        try
        {
            var counts = await Task.Run(() => store.FollowSummary(request.Token), request.Token);
            if (!request.IsCancellationRequested)
                Totals = $"{DateTime.Now:HH:mm} 汇总 · 首跳 {counts.Targets:N0} · 排队 {counts.Pending:N0} · 受限任务 {counts.DiscoveryLimited:N0} · 后续观察待处理 {counts.CPending:N0}" + (counts.CAtCapacity ? "（已达容量上限）" : "");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (ReferenceEquals(_totalQuery, request)) _totalQuery = null; }
    }, Report);
    private ICommand? _totals;
    private CancellationTokenSource? _totalQuery;
    private string _totalsText = "";
    public string Totals { get => _totalsText; private set => Set(ref _totalsText, value); }
    public ICommand LatestCommand => _latest ??= new AsyncCommand(async () =>
    {
        TargetPages.Reset(); PathPages.Reset(); ClearFocus(); _applied = _applied with { FirstHash = "" }; _selectionUnavailable = false;
        NotifySelectionNotice();
        await RefreshAppliedAsync(false);
    }, Report);
    public ICommand CopyCommand => _copy ??= new UiCommand(p =>
    {
        var value = p?.ToString() switch { "first" => Selected?.FirstHash, "second" => SelectedPath?.SecondHash, "c" => SelectedPath?.C, _ => Selected?.B };
        if (value == null) { Message = "请先选择对应线索或后续转出"; return; }
        try { Clipboard.SetText(value); Message = "已复制完整内容"; }
        catch (System.Runtime.InteropServices.COMException) { Message = "剪贴板暂时忙，请稍后重试"; }
    });
    private ICommand? _refresh, _reset, _copy, _latest;
    public async Task ReloadTasksAsync()
    {
        var configs = await Task.Run(store.Configs); Tasks.Clear(); Tasks.Add(new("全部父任务", ""));
        foreach (var c in configs.Where(c => c.Chain == Chain.Tron)) Tasks.Add(new(c.Label, c.Id));
        if (!Tasks.Any(t => t.Value == Watch)) Watch = "";
    }
    private void ClearFocus()
    {
        _focusFirstHash = _focusSecondHash = _focusC = "";
        _applied = _applied with { LinkId = null, ObservationId = null };
        NotifySelectionNotice();
    }
    private void NotifySelectionNotice() { Notify(nameof(SelectionStatus)); Notify(nameof(HasSelectionNotice)); }
    public async Task ShowAsync(string watch, string address, string firstHash = "", string secondHash = "", string c = "", long? linkId = null, long? observationId = null)
    {
        TargetPages.Reset(); PathPages.Reset(); Watch = watch; Address = address; _focusFirstHash = firstHash; _focusSecondHash = secondHash; _focusC = c; OutgoingOnly = false;
        _applied = new(Watch, Address.Trim(), false, firstHash, linkId, observationId); Notify(nameof(HasPendingFilters)); _selectionUnavailable = false;
        NotifySelectionNotice();
        await RefreshAppliedAsync(false, true);
    }
    public async Task RefreshAsync()
    {
        var changed = HasPendingFilters;
        var filter = new FollowFilter(Watch, Address.Trim(), OutgoingOnly, changed ? "" : _focusFirstHash,
            changed ? null : _applied.LinkId, changed ? null : _applied.ObservationId);
        // Validate the draft before replacing the committed query. Invalid input cannot affect live refreshes.
        if (filter.Address.Length > 128 || filter.Watch.Length > 128 || filter.Address.Length is > 0 and < 4)
            throw new FormatException("请输入至少 4 位的接收地址开头，或粘贴完整 B 地址；当前列表仍按上次搜索刷新");
        if (changed) { ClearFocus(); TargetPages.Reset(); PathPages.Reset(); }
        _applied = filter; Notify(nameof(HasPendingFilters)); _selectionUnavailable = false;
        NotifySelectionNotice();
        await RefreshAppliedAsync(!changed);
    }
    private async Task RefreshAppliedAsync(bool preserveSelection, bool preferFocusedPath = false, long? before = null, int? number = null)
    {
        _query?.Cancel(); var query = new CancellationTokenSource(); _query = query; var request = ++_request;
        var filter = _applied; var selected = Selected; Busy = true;
        var start = before ?? TargetPages.Current; int page = number ?? TargetPages.Number;
        try
        {
            var result = await Task.Run(() =>
            {
                var rows = store.FollowTargets(filter.Watch, filter.Address, filter.Outgoing, query.Token, filter.FirstHash, filter.LinkId, start, 101);
                var pinned = preserveSelection && selected != null && rows.Take(100).All(r => r.Id != selected.Id)
                    ? store.FollowTargets(selected.WatchId, selected.B, false, query.Token, selected.FirstHash, selected.Id).FirstOrDefault(r => r.Id == selected.Id) : null;
                return (Rows: rows, Pinned: pinned, Options: store.FollowSettings());
            }, query.Token);
            if (request != _request || query.IsCancellationRequested) return;
            // A click while the query is running wins. A later refresh can update that newly selected chain.
            if (preserveSelection && Selected?.Id != selected?.Id) return;
            var desired = result.Rows.Take(100).ToList();
            _pinnedId = result.Pinned?.Id; IsPinnedSelection = result.Pinned != null;
            if (result.Pinned is { } pinned) { desired.Insert(0, pinned); if (desired.Count > 100) desired.RemoveAt(desired.Count - 1); }
            var nextKey = desired.Count == 0 ? start : desired[^1].Id;
            TargetPages.Apply(start, page, nextKey, result.Rows.Count > (result.Pinned == null ? 100 : 99), desired.Count);
            _synchronizingRows = true;
            try { Synchronize(Rows, desired, r => r.Id); }
            finally { _synchronizingRows = false; }
            var next = preserveSelection && selected != null ? Rows.FirstOrDefault(r => r.Id == selected.Id)
                : preserveSelection && _selectionUnavailable ? null : Rows.FirstOrDefault();
            _selectionUnavailable = preserveSelection && selected != null && next == null || preserveSelection && _selectionUnavailable;
            SetSelected(next); NotifySelectionNotice();
            var options = result.Options;
            Summary = TargetPages.PageSummary;
            Message = (options.Enabled ? $"自动跟踪启用 · 首跳 {options.WindowMinutes} 分钟 · C观察 {options.CObservationMinutes} 分钟 · B分流整链停止。" : "二层跟踪已关闭，C观察同步暂停。")
                + store.FollowRuntimeError + (_focusFirstHash.Length > 0 ? " 已定位关联首跳；回到最新可解除定位。" : "");
            await LoadPathsAsync(next, preferFocusedPath);
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested) { }
        catch (Exception ex) when (ex is DbException or System.IO.IOException or FormatException or TimeoutException) { if (request == _request) Report(ex); }
        finally { if (request == _request) Busy = false; query.Dispose(); if (ReferenceEquals(_query, query)) _query = null; }
    }
    public Task RefreshLiveAsync() => Busy || _pathQuery != null || TargetPages.Number > 1 || PathPages.Number > 1 ? Task.CompletedTask : RefreshAppliedAsync(true);
    private async Task LoadPathsAsync(FollowTargetRow? row, bool preferFocusedPath = false, TransactionCursor? after = null, int? number = null)
    {
        _pathQuery?.Cancel(); var query = new CancellationTokenSource(); _pathQuery = query; var request = ++_pathRequest;
        var sameParent = _pathsParentId == row?.Id;
        _pathsParentId = row?.Id;
        if (!sameParent) { PathPages.Reset(); _pathSelectionUnavailable = false; SynchronizePaths([]); SetSelectedPath(null); }
        try
        {
            if (row == null) return;
            var observationId = _applied.ObservationId;
            var start = after ?? PathPages.Current; int page = number ?? PathPages.Number;
            var result = await Task.Run(() => store.FollowPaths(row.Id, query.Token, observationId, start == FirstPath ? null : start, 101), query.Token);
            if (query.IsCancellationRequested || request != _pathRequest || Selected?.Id != row.Id) return;
            var rows = result.Take(100).ToArray();
            PathPages.Apply(start, page, rows.Length == 0 ? start : new(rows[^1].SecondUtc, rows[^1].EventId), result.Count > 100, rows.Length);
            var selected = after == null ? SelectedPath : null;
            if (after != null) _pathSelectionUnavailable = false;
            SynchronizePaths(rows);
            var focused = Paths.FirstOrDefault(p => p.SecondHash == _focusSecondHash && (_focusC.Length == 0 || p.C == _focusC));
            SetSelectedPath(preferFocusedPath ? focused ?? Paths.FirstOrDefault()
                : selected != null ? Paths.FirstOrDefault(p => PathKey(p) == PathKey(selected))
                : _pathSelectionUnavailable ? null : focused ?? Paths.FirstOrDefault());
            if (selected != null && SelectedPath == null) _pathSelectionUnavailable = true;
            if (_pathSelectionUnavailable) Message = "正在查看的C已不在本次本地结果中，已保留首跳选择；请选择下方后续转出核对。";
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested) { }
        catch (Exception ex) when (ex is DbException or System.IO.IOException or FormatException or TimeoutException) { if (request == _pathRequest) Report(ex); }
        finally { query.Dispose(); if (ReferenceEquals(_pathQuery, query)) _pathQuery = null; }
    }
    private void SetSelected(FollowTargetRow? row)
    {
        Set(ref _selected, row, nameof(Selected)); Notify(nameof(Selected)); Notify(nameof(Details));
    }
    private void SetSelectedPath(FollowPathRow? row)
    {
        Set(ref _selectedPath, row, nameof(SelectedPath)); Notify(nameof(SelectedPath)); Notify(nameof(Details)); Notify(nameof(HasSelectedPath));
    }
    private static long PathKey(FollowPathRow row) => row.EventId;
    private void SynchronizePaths(IReadOnlyList<FollowPathRow> desired)
    {
        _synchronizingPaths = true;
        try { Synchronize(Paths, desired, PathKey); }
        finally { _synchronizingPaths = false; }
    }
    // Keep collection identity and unchanged row instances so a timer refresh does not reset the grids.
    private static void Synchronize<TRow, TKey>(ObservableCollection<TRow> current, IReadOnlyList<TRow> desired, Func<TRow, TKey> key)
        where TKey : notnull
    {
        var desiredKeys = desired.Select(key).ToHashSet();
        for (var index = current.Count - 1; index >= 0; index--)
            if (!desiredKeys.Contains(key(current[index]))) current.RemoveAt(index);
        for (var index = 0; index < desired.Count; index++)
        {
            var found = index;
            while (found < current.Count && !EqualityComparer<TKey>.Default.Equals(key(current[found]), key(desired[index]))) found++;
            if (found == current.Count) current.Insert(index, desired[index]);
            else
            {
                if (found != index) current.Move(found, index);
                if (!EqualityComparer<TRow>.Default.Equals(current[index], desired[index])) current[index] = desired[index];
            }
        }
        while (current.Count > desired.Count) current.RemoveAt(current.Count - 1);
    }
    public void InvalidateAfterCleanup()
    {
        Cancel(); TargetPages.Reset(); PathPages.Reset(); Totals = ""; _synchronizingRows = true;
        try { Rows.Clear(); } finally { _synchronizingRows = false; }
        SynchronizePaths([]); SetSelected(null); SetSelectedPath(null); ClearFocus(); _pathsParentId = _pinnedId = null;
        _applied = _applied with { FirstHash = "" }; _selectionUnavailable = _pathSelectionUnavailable = false; IsPinnedSelection = false;
        Notify(nameof(HasPendingFilters)); NotifySelectionNotice();
    }
    public void Cancel() { ++_request; ++_pathRequest; _ = UiCancellation.Signal(_query); _ = UiCancellation.Signal(_pathQuery); _ = UiCancellation.Signal(_totalQuery); Busy = false; }
    private sealed record FollowFilter(string Watch, string Address, bool Outgoing, string FirstHash, long? LinkId = null, long? ObservationId = null);
    private void Report(Exception ex) { Message = ex is FormatException ? ex.Message : "二层记录读取未完成，请缩小地址范围后重试；查询超时不代表没有转出。"; App.Log(ex); }
}
