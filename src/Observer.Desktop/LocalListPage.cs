using System.Windows.Input;

namespace Observer.Desktop;

/// <summary>Pages a small resident collection such as configured tasks or per-node counters.</summary>
public sealed class LocalListPage<T> : BindableModel
{
    private readonly IList<T> _source;
    private readonly int _size;
    private int _page;
    public IReadOnlyList<T> Rows { get; private set; } = [];
    public bool CanPrevious => _page > 0;
    public bool CanNext => (_page + 1L) * _size < _source.Count;
    public string PageSummary => $"第 {_page + 1} 页 · 本页 {Rows.Count} 条";
    public ICommand PreviousCommand { get; }
    public ICommand NextCommand { get; }
    public LocalListPage(IList<T> source, int size)
    {
        _source = source; _size = size;
        PreviousCommand = new UiCommand(_ => { if (CanPrevious) { _page--; Refresh(); } });
        NextCommand = new UiCommand(_ => { if (CanNext) { _page++; Refresh(); } });
    }
    public void First() { _page = 0; Refresh(); }
    public void Refresh()
    {
        _page = Math.Min(_page, Math.Max(0, (_source.Count - 1) / _size));
        int start = _page * _size, length = Math.Min(_size, _source.Count - start);
        var rows = new T[length];
        for (int i = 0; i < length; i++) rows[i] = _source[start + i];
        if (!Rows.SequenceEqual(rows)) { Rows = rows; Notify(nameof(Rows)); }
        Notify(nameof(CanPrevious)); Notify(nameof(CanNext)); Notify(nameof(PageSummary));
    }
}
