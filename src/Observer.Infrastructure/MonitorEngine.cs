using Observer.Core;

namespace Observer.Infrastructure;

public sealed class MonitorEngine
{
    private readonly BlockMonitorEngine _blocks;
    private readonly AddressMonitorEngine? _addresses;
    private readonly ReadOnlyRequestDispatcher? _requests;
    public event Action<MonitorSnapshot>? Changed;
    public MonitorEngine(ObserverStore store, IChainReader reader, IAddressHistoryReader? addresses = null, ReadOnlyRequestDispatcher? requests = null)
    {
        _requests = requests;
        _blocks = new(store, reader, addresses == null ? null : c => c.Chain != Chain.Tron);
        _blocks.Changed += s => Changed?.Invoke(s);
        if (addresses != null) { _addresses = new(store, reader, addresses, requests); _addresses.Changed += s => Changed?.Invoke(s); }
    }
    public IReadOnlyList<RequestQualityRow> RequestQuality() => _requests?.Snapshot() ?? [];
    public ReadOnlyRequestDispatcher? ReadOnlyRequests => _requests;
    public async Task RunAsync(CancellationToken token)
    {
        if (_addresses == null) { await _blocks.RunAsync(token); return; }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var blocks = _blocks.RunAsync(stop.Token); var addresses = _addresses.RunAsync(stop.Token);
        await Task.WhenAny(blocks, addresses); await stop.CancelAsync(); await Task.WhenAll(blocks, addresses);
    }
}
