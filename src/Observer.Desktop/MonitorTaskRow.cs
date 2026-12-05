using Observer.Core;

namespace Observer.Desktop;

/// <summary>A stable row keeps participation separate from the current highlighted row and engine snapshots.</summary>
public sealed class MonitorTaskRow(MonitorSnapshot snapshot, bool enabled) : BindableModel
{
    private MonitorSnapshot _snapshot = snapshot;
    public string Id => _snapshot.Id;
    public string Label => _snapshot.Label;
    public string Network => _snapshot.Network;
    public string Address => _snapshot.Address;
    public string State => _snapshot.State;
    public long Cursor => _snapshot.Cursor;
    public long Head => _snapshot.Head;
    public string Detail => _snapshot.Detail;
    public string Silence => _snapshot.Silence;
    public string Coverage => _snapshot.Coverage;
    public string RecentCoverage => _snapshot.RecentCoverage;
    public bool IsChecked { get; private set; } = enabled;
    public bool Enabled { get; private set; } = enabled;
    public void ApplySnapshot(MonitorSnapshot value)
    {
        if (value.Id != Id) throw new ArgumentException("Cannot change row identity", nameof(value));
        _snapshot = value; Notify(string.Empty);
    }
    public void SetParticipation(bool isChecked, bool isEnabled)
    {
        IsChecked = isChecked; Enabled = isEnabled;
        Notify(nameof(IsChecked)); Notify(nameof(Enabled));
    }
    public void SetIdleState(bool running)
    {
        if (running && Enabled)
        {
            ApplySnapshot(_snapshot with { State = "准备采集", Detail = "等待自动调度，继续已保存进度", Silence = "等待完整覆盖" });
            return;
        }
        ApplySnapshot(_snapshot with
        {
            State = !IsChecked ? "未勾选" : Enabled ? "已暂停" : "待启动",
            Detail = !IsChecked ? "不参与采集；历史交易和断点保留" : "已勾选；点击开始后参与采集，历史交易和断点保留",
            Silence = "未运行时不判断静默"
        });
    }
    public void UpdateConfig(MonitorConfig config) => ApplySnapshot(_snapshot with { Label = config.Label, Address = config.Address, Network = config.Chain.ToString() });
}
