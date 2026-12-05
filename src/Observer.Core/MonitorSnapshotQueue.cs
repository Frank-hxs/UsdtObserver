namespace Observer.Core;

/// <summary>Keep the latest display state per monitor while its UI thread is busy.</summary>
public sealed class MonitorSnapshotQueue(Action<Action> post, Action<MonitorSnapshot> apply)
{
    private readonly object _gate = new();
    private Dictionary<string, (MonitorSnapshot Snapshot, long Order)> _pending = new();
    private long _order;

    public void Publish(MonitorSnapshot snapshot)
    {
        bool schedule;
        lock (_gate)
        {
            schedule = _pending.Count == 0;
            _pending[snapshot.Id] = (snapshot, ++_order);
        }
        if (schedule) post(Drain);
    }

    private void Drain()
    {
        Dictionary<string, (MonitorSnapshot Snapshot, long Order)> batch;
        lock (_gate)
        {
            batch = _pending;
            _pending = new();
            _order = 0;
        }
        foreach (var entry in batch.Values.OrderBy(entry => entry.Order)) apply(entry.Snapshot);
    }
}
