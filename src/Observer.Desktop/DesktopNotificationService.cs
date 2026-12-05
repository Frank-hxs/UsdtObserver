using System.Windows.Threading;
using Observer.Core;
using Forms = System.Windows.Forms;

namespace Observer.Desktop;

public sealed class DesktopNotificationService : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly DispatcherTimer _timer;
    private readonly NotificationCenterViewModel _center;
    private readonly Action _open;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<long, TransferAlert> _pending = [];
    private DateTimeOffset _lastShown = DateTimeOffset.MinValue;
    private bool _disposed, _flushing, _ticking;
    private int _generation;
    public DesktopNotificationService(NotificationCenterViewModel center, Action open)
    {
        _center = center; _open = open;
        _icon = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Information, Text = "澄镜 · 公开交易观察", Visible = true };
        _icon.DoubleClick += (_, _) => _open(); _icon.BalloonTipClicked += (_, _) => _open();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += OnTick;
        center.Cleared += ResetPending; center.Arrived += OnArrived; center.TestRequested += Test; _timer.Start();
    }
    private async void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || _ticking) return;
        _ticking = true;
        try { await _center.PollAsync(); await FlushAsync(); }
        catch (Exception ex) { App.Log(ex); }
        finally { _ticking = false; }
    }
    private void OnArrived(IReadOnlyList<TransferAlert> batch)
    {
        if (_disposed) return;
        foreach (var row in batch)
        {
            _pending[row.Id] = row;
            if (_pending.Count <= 200) continue;
            // A normal two-second poll queues at most 160 rows per grouping window.
            // Bound unusual bursts while retaining priority observations and the newest rows.
            var oldest = _pending.Values.Where(a => !a.IsPriorityObservation).MinBy(a => a.Id) ?? _pending.Values.MinBy(a => a.Id)!;
            _pending.Remove(oldest.Id);
        }
        _ = FlushAsync();
    }
    private async Task FlushAsync()
    {
        if (_disposed || _flushing || _center.MaintenanceSuspended || _pending.Count == 0 || DateTimeOffset.UtcNow - _lastShown < TimeSpan.FromSeconds(15)) return;
        _flushing = true;
        var ids = _pending.Keys.ToArray(); var generation = _generation;
        try
        {
            // Delivery markers were written when polled. Recheck current evidence/read/watch
            // state immediately before presentation; do not write those markers again.
            var batch = await _center.GetDeliverableAlertsAsync(ids, _shutdown.Token);
            if (_disposed || generation != _generation || _center.MaintenanceSuspended || batch == null) return;
            foreach (var id in ids) _pending.Remove(id);
            if (batch.Count == 0) return;
            var last = batch.FirstOrDefault(a => a.IsPriorityObservation) ?? batch.MaxBy(a => a.Id)!;
            _lastShown = DateTimeOffset.UtcNow;
            Present(last.Kind == "CObservation" ? last.Direction : batch.Count == 1 ? $"已确认{last.Direction} · {last.Amount} USDT" : $"发现 {batch.Count} 条交易或观察提醒",
                $"任务：{last.Label}\n{last.Direction} · {last.Time}\n点击查看通知中心；观察结果不代表交易链安全。");
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception ex) { App.Log(ex); }
        finally { _flushing = false; }
    }
    private void Present(string title, string body)
    {
        if (_disposed || _center.MaintenanceSuspended) return;
        try
        {
            if (_center.Desktop) _icon.ShowBalloonTip(8000, title.Length > 63 ? title[..63] : title, body.Length > 240 ? body[..240] : body, Forms.ToolTipIcon.Info);
            if (_center.Sound) System.Media.SystemSounds.Asterisk.Play();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or System.Runtime.InteropServices.ExternalException) { App.Log(ex); }
    }
    private void ResetPending() { ++_generation; _pending.Clear(); }
    private void Test() => Present("澄镜 · 测试提醒", "这是一条本机测试提醒，不是链上交易。未发送任何交易或外部消息。");
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; ResetPending(); _shutdown.Cancel(); _timer.Stop(); _timer.Tick -= OnTick;
        _center.Cleared -= ResetPending; _center.Arrived -= OnArrived; _center.TestRequested -= Test;
        _icon.Visible = false; _icon.Dispose();
        _shutdown.Dispose();
    }
}
