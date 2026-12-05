using System.Windows.Input;

namespace Observer.Desktop;

/// <summary>Database pages keep only their starting keys and the rows currently displayed.</summary>
public sealed class CursorList<TRow, TKey> : BindableModel where TKey : notnull
{
    private readonly TKey _first;
    private readonly List<TKey> _starts;
    private readonly int _size;
    private readonly Func<TKey, int, CancellationToken, Task<IReadOnlyList<TRow>>> _read;
    private readonly Func<TRow, TKey> _key;
    private readonly Action<Exception> _error;
    private CancellationTokenSource? _loading;
    private bool _more;
    public IReadOnlyList<TRow> Rows { get; private set; } = [];
    public bool IsLoading => _loading != null;
    public bool CanPrevious => _loading == null && _starts.Count > 1;
    public bool CanNext => _loading == null && _more;
    public string PageSummary => $"第 {_starts.Count} 页 · 本页 {Rows.Count} 条";
    public ICommand PreviousCommand { get; }
    public ICommand NextCommand { get; }
    public event Action? Applying;
    public event Action? Applied;

    public CursorList(TKey first, Func<TKey, int, CancellationToken, Task<IReadOnlyList<TRow>>> read,
        Func<TRow, TKey> key, Action<Exception> error, int pageSize = 50)
    {
        _first = first; _starts = [first]; _read = read; _key = key; _error = error; _size = pageSize;
        NextCommand = new AsyncCommand(NextAsync, error);
        PreviousCommand = new AsyncCommand(PreviousAsync, error);
    }

    public Task NextAsync() => CanNext ? LoadAsync(_key(Rows[^1]), _starts.Count + 1) : Task.CompletedTask;
    public Task PreviousAsync() => CanPrevious ? LoadAsync(_starts[^2], _starts.Count - 1) : Task.CompletedTask;
    public Task RefreshAsync() => LoadAsync(_starts[^1], _starts.Count);
    public Task RefreshFirstIfIdleAsync() => _starts.Count == 1 && _loading == null ? RefreshAsync() : Task.CompletedTask;
    public Task FirstAsync() => LoadAsync(_first, 1);

    public void Cancel()
    {
        _ = UiCancellation.Signal(_loading);
        _loading = null;
        NotifyControls();
    }

    public void Clear()
    {
        Cancel(); _starts.Clear(); _starts.Add(_first); _more = false;
        Applying?.Invoke(); Rows = []; Notify(nameof(Rows)); Applied?.Invoke(); NotifyControls();
    }

    private async Task LoadAsync(TKey start, int number)
    {
        _ = UiCancellation.Signal(_loading);
        using var load = new CancellationTokenSource();
        _loading = load; NotifyControls();
        try
        {
            var result = await _read(start, _size + 1, load.Token);
            if (load.IsCancellationRequested || !ReferenceEquals(load, _loading)) return;
            if (number > _starts.Count) _starts.Add(start);
            else if (number < _starts.Count) _starts.RemoveRange(number, _starts.Count - number);
            _more = result.Count > _size;
            var rows = _more ? result.Take(_size).ToArray() : result;
            if (!Rows.SequenceEqual(rows))
            {
                Applying?.Invoke();
                Rows = rows; Notify(nameof(Rows));
                Applied?.Invoke();
            }
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception ex) { if (!load.IsCancellationRequested) _error(ex); }
        finally { if (ReferenceEquals(load, _loading)) { _loading = null; NotifyControls(); } }
    }

    private void NotifyControls()
    {
        Notify(nameof(CanPrevious)); Notify(nameof(CanNext)); Notify(nameof(IsLoading)); Notify(nameof(PageSummary));
    }
}
