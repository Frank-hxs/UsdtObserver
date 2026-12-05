using System.Windows;
using System.Windows.Input;

namespace Observer.Desktop;

public sealed partial class ShellViewModel
{
    private bool _taskBusy;
    public bool TaskBusy { get => _taskBusy; private set { _taskBusy = value; Changed(); Changed(nameof(TaskControlsEnabled)); } }
    public bool TaskControlsEnabled => !TaskBusy && !CleanupRunning && !_shutdownRequested;
    public int CheckedCount => Monitors.Count(row => row.IsChecked);
    public bool? AllChecked => Monitors.Count == 0 || CheckedCount == 0 ? false : CheckedCount == Monitors.Count ? true : null;
    public string SelectionSummary => $"已勾选 {CheckedCount} / {MonitorCount} · 正在运行 {(_running ? Monitors.Count(row => row.Enabled) : 0)}";
    public ICommand ToggleTaskCheckCommand { get; private set; } = null!;
    public ICommand ToggleAllChecksCommand { get; private set; } = null!;
    public ICommand CheckAllCommand { get; private set; } = null!;
    public ICommand ClearChecksCommand { get; private set; } = null!;
    public ICommand StartTaskCommand { get; private set; } = null!;
    public ICommand PauseTaskCommand { get; private set; } = null!;
    public ICommand OnlyCheckTaskCommand { get; private set; } = null!;
    public ICommand CopyTaskAddressCommand { get; private set; } = null!;
    public ICommand ViewTaskTransactionsCommand { get; private set; } = null!;

    private void InitializeTaskCommands()
    {
        ToggleTaskCheckCommand = new AsyncParameterCommand(async p =>
        {
            if (p is MonitorTaskRow row && Monitors.Contains(row)) await ChangeChecksAsync([row.Id], !row.IsChecked);
        }, Report);
        ToggleAllChecksCommand = new AsyncCommand(() => ChangeChecksAsync(Monitors.Select(r => r.Id).ToArray(), AllChecked != true), Report);
        CheckAllCommand = new AsyncCommand(() => ChangeChecksAsync(Monitors.Select(r => r.Id).ToArray(), true), Report);
        ClearChecksCommand = new AsyncCommand(() => ChangeChecksAsync(Monitors.Select(r => r.Id).ToArray(), false), Report);
        StartTaskCommand = new AsyncParameterCommand(p => SetTaskRunningAsync(p as MonitorTaskRow, true), Report);
        PauseTaskCommand = new AsyncParameterCommand(p => SetTaskRunningAsync(p as MonitorTaskRow, false), Report);
        OnlyCheckTaskCommand = new AsyncParameterCommand(async p =>
        {
            if (p is not MonitorTaskRow row || !Monitors.Contains(row)) return;
            await ChangeTasksAsync(() => _store.SetOnlyTaskCheckedAsync(row.Id), true);
            Status = $"仅勾选「{row.Label}」；点击开始后采集";
        }, Report);
        CopyTaskAddressCommand = new UiCommand(p =>
        {
            if (p is not MonitorTaskRow row) return;
            try { Clipboard.SetText(row.Address); Status = "已复制完整钱包地址"; }
            catch (System.Runtime.InteropServices.COMException) { Status = "剪贴板暂时忙，请稍后重试"; }
        });
        ViewTaskTransactionsCommand = new AsyncParameterCommand(async p =>
        {
            if (p is not MonitorTaskRow row || !Monitors.Contains(row)) return;
            await Transactions.ShowTaskAsync(row.Id); SelectedTab = 1;
        }, Report);
    }
    private void NotifyTaskCounts()
    {
        Changed(nameof(MonitorCount)); Changed(nameof(CheckedCount)); Changed(nameof(AllChecked)); Changed(nameof(SelectionSummary)); Changed(nameof(MonitorDetails));
    }
    private async Task ReloadParticipationAsync()
    {
        var participation = await Task.Run(_store.TaskParticipation);
        foreach (var item in participation)
            Monitors.FirstOrDefault(row => row.Id == item.Id)?.SetParticipation(item.Checked, item.Enabled);
        NotifyTaskCounts();
    }
    private void RenderTaskStates()
    {
        var running = _worker is { IsCompleted: false };
        foreach (var row in Monitors) row.SetIdleState(running);
        NotifyTaskCounts(); Changed(nameof(RunState));
    }
    /// <summary>Selection persistence and engine handoff share one gate. Never leave an in-flight page writing after disabling a task.</summary>
    private async Task ChangeTasksAsync(Func<Task> change, bool suspend, bool startAfter = false)
    {
        if (TaskBusy || _shutdownRequested) return;
        TaskBusy = true;
        await _lifecycle.WaitAsync();
        var wasRunning = _worker is { IsCompleted: false };
        var succeeded = false;
        try
        {
            if (suspend) await HaltWorkerAsync();
            await Task.Run(change);
            succeeded = true;
        }
        finally
        {
            try
            {
                await ReloadParticipationAsync();
                if (suspend && (wasRunning || (succeeded && startAfter)) && !_shutdownRequested) await StartCoreAsync();
                // Pure selection additions must not disturb live progress snapshots.
                if (suspend || !wasRunning) RenderTaskStates();
                else { foreach (var row in Monitors.Where(r => !r.Enabled)) row.SetIdleState(false); NotifyTaskCounts(); }
            }
            finally { _lifecycle.Release(); TaskBusy = false; }
        }
    }
    private async Task ChangeChecksAsync(string[] ids, bool isChecked)
    {
        if (TaskBusy) return;
        await ChangeTasksAsync(() => _store.SetTaskChecksAsync(ids, isChecked), suspend: !isChecked);
        Status = isChecked ? "勾选已保存；点击「开始所勾选任务」后采集新增勾选项" : "已取消勾选并停止对应任务；历史记录与断点保留";
    }
    private async Task StartAsync()
    {
        await ChangeTasksAsync(async () => { await _store.StartCheckedTasksAsync(); }, suspend: true, startAfter: true);
    }
    private async Task StopAsync()
    {
        if (TaskBusy || _shutdownRequested) return;
        TaskBusy = true; await _lifecycle.WaitAsync();
        try
        {
            await Task.Run(() => _store.SetAutoStartAsync(false)); await HaltWorkerAsync(); RenderTaskStates();
            Status = "已暂停全部任务；勾选名单和进度已保存，点击开始可继续";
        }
        finally { _lifecycle.Release(); TaskBusy = false; }
    }
    private async Task SetTaskRunningAsync(MonitorTaskRow? row, bool enabled)
    {
        if (row == null || !Monitors.Contains(row) || TaskBusy) return;
        var keepOtherRunning = _worker is { IsCompleted: false };
        await ChangeTasksAsync(() => _store.SetSingleTaskRunningAsync(row.Id, enabled, keepOtherRunning), true, enabled);
        Status = enabled ? $"已开始「{row.Label}」；其他待启动勾选项未启动" : $"已暂停「{row.Label}」；勾选与历史进度保留";
    }
    private async Task EditTaskAsync(MonitorTaskRow? row)
    {
        if (row == null || !Monitors.Contains(row) || TaskBusy) return;
        TaskBusy = true; await _lifecycle.WaitAsync();
        try
        {
            var config = (await Task.Run(_store.Configs)).First(c => c.Id == row.Id);
            var allowEdit = await Task.Run(() => _store.CanEditObservation(config.Id));
            var dialog = new AddMonitorWindow(_store, config, allowEdit, _probe) { Owner = Application.Current.MainWindow };
            if (dialog.ShowDialog() != true || dialog.Config is not { } edited) return;
            var resume = _worker is { IsCompleted: false };
            await HaltWorkerAsync();
            try { await Task.Run(() => _store.UpdateWatchAsync(edited)); row.UpdateConfig(edited); await Transactions.ReloadTasksAsync(); }
            finally { if (resume) await StartCoreAsync(); else RenderTaskStates(); }
            Status = "任务设置已更新；勾选和运行状态保留";
        }
        finally { _lifecycle.Release(); TaskBusy = false; }
    }
    private async Task DeleteTaskAsync(MonitorTaskRow? row)
    {
        if (row == null || !Monitors.Contains(row) || TaskBusy) return;
        TaskBusy = true; await _lifecycle.WaitAsync();
        try
        {
            if (MessageBox.Show(Application.Current.MainWindow,
                $"确定删除任务「{row.Label}」？\n钱包：{row.Address}\n\n将停止并移除该任务。历史交易、风险证据和共用节点设置保留。",
                "删除观察任务", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var resume = _worker is { IsCompleted: false }; await HaltWorkerAsync();
            try
            {
                await Task.Run(() => _store.RemoveWatchAsync(row.Id)); Monitors.Remove(row);
                if (SelectedMonitor == row) SelectedMonitor = null;
                await Transactions.ReloadTasksAsync(); await RefreshAsync();
            }
            finally { await ReloadParticipationAsync(); if (resume) await StartCoreAsync(); else RenderTaskStates(); }
            Status = $"已删除「{row.Label}」；历史记录已保留，其余任务保持原运行意图";
        }
        finally { _lifecycle.Release(); TaskBusy = false; }
    }
}
