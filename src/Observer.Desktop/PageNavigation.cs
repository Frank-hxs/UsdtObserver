using System.Windows.Input;

namespace Observer.Desktop;

/// <summary>Cursor navigation for detail grids whose selection and refresh are managed together.</summary>
public sealed class PageNavigation<TKey> : BindableModel where TKey : notnull
{
    private readonly List<TKey> _starts;
    private TKey _next;
    private bool _more, _moving;
    private int _count;
    public TKey Current => _starts[^1];
    public int Number => _starts.Count;
    public bool CanPrevious => !_moving && Number > 1;
    public bool CanNext => !_moving && _more;
    public string PageSummary => $"第 {Number} 页 · 本页 {_count} 条";
    public ICommand NextCommand { get; }
    public ICommand PreviousCommand { get; }

    public PageNavigation(TKey first, Func<TKey, int, Task> load, Action<Exception> error)
    {
        _starts = [first]; _next = first;
        NextCommand = new AsyncCommand(() => Move(true), error);
        PreviousCommand = new AsyncCommand(() => Move(false), error);
        async Task Move(bool forward)
        {
            if (forward ? !CanNext : !CanPrevious) return;
            _moving = true; NotifyAll();
            try { await load(forward ? _next : _starts[^2], Number + (forward ? 1 : -1)); }
            finally { _moving = false; NotifyAll(); }
        }
    }

    public void Apply(TKey key, int number, TKey next, bool more, int count)
    {
        if (number == Number + 1) _starts.Add(key);
        else if (number < Number) _starts.RemoveRange(number, Number - number);
        _next = next; _more = more; _count = count;
        NotifyAll();
    }
    public void Reset() => Apply(_starts[0], 1, _starts[0], false, 0);
    private void NotifyAll() { Notify(nameof(CanPrevious)); Notify(nameof(CanNext)); Notify(nameof(PageSummary)); }
}
