using System.Collections.ObjectModel;
using System.Windows.Input;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed class PriorityObservationViewModel : BindableModel
{
    private readonly ObserverStore _store;
    private readonly List<StrictQuietCursor?> _pages = [null];
    private StrictQuietCursor? _next;
    private CancellationTokenSource? _query;
    private bool _active, _updatingTasks, _updatingRows, _needTasks = true, _autoSelect = true;
    private bool _isLoading, _loaded;
    private string _watch = "", _status = "";
    private int? _windowMinutes = 5;
    private StrictQuietRow? _selected;

    public PriorityObservationViewModel(ObserverStore store, Func<StrictQuietRow, Task> openPath)
    {
        _store = store;
        RefreshCommand = new AsyncCommand(RefreshAsync, Report);
        NextCommand = new AsyncCommand(NextAsync, Report);
        PreviousCommand = new AsyncCommand(PreviousAsync, Report);
        LatestCommand = new AsyncCommand(ResetPageAsync, Report);
        ShowPathCommand = new AsyncCommand(async () =>
        {
            if (Selected is { } row) await openPath(row);
        }, Report);
    }

    public ObservableCollection<StrictQuietRow> Rows { get; } = [];
    public IReadOnlyList<Choice<string>> Tasks { get; private set; } = [new("全部任务", "")];
    public IReadOnlyList<Choice<int>> WindowChoices { get; } = [new("5 分钟", 5), new("全部时长", 0)];
    public string Watch
    {
        get => _watch;
        set
        {
            if (_updatingTasks || value == null || _watch == value) return;
            Set(ref _watch, value);
            _ = ResetPageAsync();
        }
    }
    public int? WindowMinutes
    {
        get => _windowMinutes;
        set
        {
            if (_windowMinutes == value) return;
            Set(ref _windowMinutes, value);
            Notify(nameof(WindowFilter));
            _ = ResetPageAsync();
        }
    }
    public int WindowFilter { get => WindowMinutes ?? 0; set => WindowMinutes = value == 0 ? null : value; }
    public int PageNumber => _pages.Count;
    public bool HasNewer => !IsLoading && PageNumber > 1;
    public bool HasOlder => !IsLoading && _next != null;
    public bool IsLoading
    {
        get => _isLoading;
        private set { Set(ref _isLoading, value); NotifyPage(); }
    }
    public bool Empty => _loaded && !IsLoading && Rows.Count == 0;
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string PageSummary => $"第 {PageNumber} 页 · 本页 {Rows.Count} 条";
    public StrictQuietRow? Selected
    {
        get => _selected;
        set
        {
            if (_updatingRows) return;
            Set(ref _selected, value); Notify(nameof(HasSelection)); Notify(nameof(Details));
        }
    }
    public bool HasSelection => Selected != null;
    public string Details => Selected is not { } row ? "选择一条结果，查看完整地址和两笔交易哈希。"
        : $"B、C 在 {row.WindowMinutes} 分钟内均未再转出 · {Time(row.StartedUtc)} 至 {Time(row.DeadlineUtc)}\n" +
          $"A  {row.A}\nB  {row.B}\nC  {row.C}\nA→B  {row.FirstAmount} USDT · {row.FirstHash}\nB→C  {row.Amount} USDT · {row.SecondHash}";
    public ICommand RefreshCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand PreviousCommand { get; }
    public ICommand LatestCommand { get; }
    public ICommand ShowPathCommand { get; }

    public Task ActivateAsync()
    {
        _active = true;
        _needTasks = true;
        return ReadPageAsync();
    }

    public Task RefreshAsync()
    {
        _needTasks = true;
        return ReadPageAsync();
    }

    public Task RefreshLiveAsync() => IsLoading ? Task.CompletedTask : ReadPageAsync();

    public void Deactivate()
    {
        _active = false;
        _ = UiCancellation.Signal(_query);
        IsLoading = false;
    }

    public void Invalidate()
    {
        Deactivate();
        ResetPages();
        _loaded = false;
        ClearRows();
        Status = "";
    }

    private void ResetPages()
    {
        _pages.Clear();
        _pages.Add(null);
        _next = null;
        _autoSelect = true;
    }

    private async Task ResetPageAsync()
    {
        ResetPages();
        await SwitchPageAsync();
    }

    private async Task NextAsync()
    {
        if (!HasOlder || _next is not { } cursor) return;
        _pages.Add(cursor);
        await SwitchPageAsync();
    }

    private async Task PreviousAsync()
    {
        if (!HasNewer) return;
        _pages.RemoveAt(_pages.Count - 1);
        await SwitchPageAsync();
    }

    private Task SwitchPageAsync()
    {
        _next = null;
        _loaded = false;
        _autoSelect = true;
        ClearRows();
        return ReadPageAsync();
    }

    private async Task ReadPageAsync()
    {
        if (!_active) return;
        _query?.Cancel();
        using var query = new CancellationTokenSource();
        _query = query;
        IsLoading = true;
        var watch = Watch;
        var minutes = WindowMinutes;
        var before = _pages[^1];
        var refreshTasks = _needTasks;
        try
        {
            var result = await Task.Run(() =>
            {
                var page = _store.StrictQuietPage(watch, minutes, before, query.Token);
                var tasks = refreshTasks ? _store.Configs().Where(c => c.Chain == Chain.Tron)
                    .Select(c => new Choice<string>(c.Label, c.Id)).ToArray() : null;
                return (page, tasks);
            }, query.Token);
            if (query.IsCancellationRequested || _query != query || !_active) return;
            if (result.tasks != null) SetTasks(result.tasks);
            ApplyRows(result.page.Rows);
            _next = result.page.NextCursor;
            _loaded = true;
            Status = $"更新于 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception) when (query.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_query == query)
            {
                _loaded = false;
                _next = null;
                ClearRows();
                Report(ex);
            }
        }
        finally
        {
            if (_query == query)
            {
                _query = null;
                IsLoading = false;
            }
        }
    }

    private void SetTasks(IReadOnlyList<Choice<string>> tasks)
    {
        List<Choice<string>> choices = [new("全部任务", ""), .. tasks];
        if (Watch.Length > 0 && choices.All(t => t.Value != Watch))
            choices.Add(new("已移除任务", Watch));
        _needTasks = false;
        if (Tasks.SequenceEqual(choices)) return;
        _updatingTasks = true;
        try
        {
            Tasks = choices;
            Notify(nameof(Tasks));
            Notify(nameof(Watch));
        }
        finally { _updatingTasks = false; }
    }

    private void ApplyRows(IReadOnlyList<StrictQuietRow> result)
    {
        var selectedId = Selected?.ObservationId;
        var ids = result.Select(r => r.ObservationId).ToHashSet();
        _updatingRows = true;
        try
        {
            for (var i = Rows.Count - 1; i >= 0; i--)
                if (!ids.Contains(Rows[i].ObservationId)) Rows.RemoveAt(i);
            for (var index = 0; index < result.Count; index++)
            {
                var row = result[index];
                var old = index;
                while (old < Rows.Count && Rows[old].ObservationId != row.ObservationId) old++;
                if (old == Rows.Count) Rows.Insert(index, row);
                else
                {
                    if (old != index) Rows.Move(old, index);
                    if (Rows[index] != row) Rows[index] = row;
                }
            }
        }
        finally { _updatingRows = false; }
        Selected = selectedId.HasValue ? Rows.FirstOrDefault(r => r.ObservationId == selectedId)
            : _autoSelect ? Rows.FirstOrDefault() : null;
        if (Rows.Count > 0) _autoSelect = false;
    }

    private void ClearRows()
    {
        Rows.Clear(); Selected = null; NotifyPage();
    }

    private void NotifyPage()
    {
        Notify(nameof(PageNumber)); Notify(nameof(PageSummary)); Notify(nameof(HasOlder)); Notify(nameof(HasNewer)); Notify(nameof(Empty));
    }

    private static string Time(long utc) =>
        DateTimeOffset.FromUnixTimeMilliseconds(utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    private void Report(Exception ex)
    {
        App.Log(ex);
        Status = "当前结果读取未完成，点击刷新重试。";
    }
}
