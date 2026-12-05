using System.Text.Json;

namespace Observer.Infrastructure;

internal sealed class DailyRequestMeter
{
    private sealed record Saved(DateOnly Day, Dictionary<string, Dictionary<string,long>> Nodes);
    private readonly object _gate = new(), _fileGate = new();
    private readonly string? _path;
    private readonly TimeProvider _clock;
    private Saved _usage;
    private DateTimeOffset _nextSave;
    private bool _queued;

    public DailyRequestMeter(string? path, TimeProvider clock)
    {
        _path = path; _clock = clock; _usage = new(Today(), new());
        if (path == null) return;
        try
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length is > 0 and < 1048576
                && JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(path)) is { Nodes: not null } saved && saved.Day == Today())
                foreach (var (node, counts) in saved.Nodes)
                    if (counts != null && Uri.TryCreate(node, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0
                        && node == uri.GetLeftPart(UriPartial.Authority) && uri.Scheme is "https" or "http")
                        _usage.Nodes[node] = counts.Where(p => ProviderUsage.Categories.Contains(p.Key) && p.Value is >= 0 and <= int.MaxValue)
                            .ToDictionary(p => p.Key, p => p.Value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }
    private DateOnly Today() => DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
    private void CheckDay()
    {
        var day = Today();
        if (_usage.Day != day) _usage = new(day, new());
    }
    public void Record(string node, string category)
    {
        lock (_gate)
        {
            CheckDay();
            if (!_usage.Nodes.TryGetValue(node, out var counts)) _usage.Nodes[node] = counts = new();
            counts[category] = counts.GetValueOrDefault(category) + 1;
            if (_path == null || _queued || _clock.GetUtcNow() < _nextSave) return;
            _queued = true; _nextSave = _clock.GetUtcNow().AddMinutes(1);
        }
        _ = Task.Run(() => { try { Save(); } finally { lock (_gate) _queued = false; } });
    }
    public (long Total, string Breakdown) Get(string node)
    {
        lock (_gate)
        {
            CheckDay();
            if (!_usage.Nodes.TryGetValue(node, out var counts)) return (0, "");
            return (counts.Values.Sum(), string.Join(" · ", counts.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value:N0}")));
        }
    }
    public string[] SavedNodes()
    {
        lock (_gate) { CheckDay(); return _usage.Nodes.Keys.ToArray(); }
    }
    public void Save()
    {
        if (_path == null) return;
        lock (_fileGate)
        {
            try
            {
                byte[] json;
                lock (_gate) { CheckDay(); json = JsonSerializer.SerializeToUtf8Bytes(_usage); }
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllBytes(_path + ".tmp", json);
                File.Move(_path + ".tmp", _path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
