using Observer.Core;

namespace Observer.Tests;

public sealed class MonitorSnapshotQueueTests
{
    [Fact]
    public void BlockedDisplayGetsLatestStatePerMonitorInArrivalOrder()
    {
        var callbacks = new Queue<Action>();
        var displayed = new List<MonitorSnapshot>();
        var queue = new MonitorSnapshotQueue(callbacks.Enqueue, displayed.Add);
        for (int i = 0; i < 10000; i++) queue.Publish(Snapshot("first", i));
        queue.Publish(Snapshot("second", 20));
        queue.Publish(Snapshot("first", 10000));
        Assert.Single(callbacks);
        callbacks.Dequeue()();
        Assert.Equal(new[] { ("second", 20L), ("first", 10000L) }, displayed.Select(s => (s.Id, s.Cursor)));
    }

    [Fact]
    public void UpdatesDuringRenderingScheduleOneMoreCallback()
    {
        var callbacks = new Queue<Action>();
        var displayed = new List<long>();
        MonitorSnapshotQueue queue = null!;
        queue = new(callbacks.Enqueue, s =>
        {
            displayed.Add(s.Cursor);
            if (s.Cursor != 1) return;
            queue.Publish(Snapshot("a", 2));
            queue.Publish(Snapshot("a", 3));
        });
        queue.Publish(Snapshot("a", 1));
        callbacks.Dequeue()();
        Assert.Single(callbacks);
        callbacks.Dequeue()();
        Assert.Empty(callbacks);
        Assert.Equal(new long[] { 1, 3 }, displayed);
    }

    private static MonitorSnapshot Snapshot(string id, long cursor) =>
        new(id, "", "", "", "", cursor, 0, "", "");
}
