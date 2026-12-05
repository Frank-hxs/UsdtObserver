using System.Windows;
using System.Windows.Input;

namespace Observer.Desktop;

public sealed partial class ShellViewModel
{
    public ICommand FollowSettingsCommand { get; private set; } = null!;
    public ICommand ViewAlertFollowCommand { get; private set; } = null!;
    public ICommand CachedPathsCommand { get; private set; } = null!;
    public ICommand PrioritizeFollowCommand { get; private set; } = null!;
    private void InitializeFollowCommands()
    {
        PrioritizeFollowCommand = new AsyncCommand(async () =>
        {
            var address = Follow.Address.Trim(); var watch = Follow.Watch;
            try
            {
                await Task.Run(() => _store.EnsureFollowForAddressAsync(watch, address));
                await Follow.RefreshLiveAsync(); Status = "已优先安排该 B 的首跳线索；父任务正在运行时会自动补查，不会启动已暂停的父任务";
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException) { Status = ex.Message; }
        }, Report);
        CachedPathsCommand = new AsyncCommand(async () =>
        {
            var rows = await Task.Run(_store.Paths);
            new CachedPathsWindow(rows) { Owner = Application.Current.MainWindow }.ShowDialog();
        }, Report);
        FollowSettingsCommand = new AsyncCommand(async () =>
        {
            if (TaskBusy) return;
            var current = await Task.Run(_store.FollowSettings);
            var dialog = new FollowSettingsWindow(current) { Owner = Application.Current.MainWindow };
            if (dialog.ShowDialog() != true || dialog.Options is not { } options) return;
            await ChangeTasksAsync(() => _store.SaveFollowSettingsAsync(options), suspend: true);
            await Follow.RefreshLiveAsync(); Status = $"跟踪设置已保存；新C观察时长 {options.CObservationMinutes} 分钟，已有观察保留截止时间；B窗口内分流则本次A→B整链放弃，新A→B可重新建立观察";
        }, Report);
        ViewAlertFollowCommand = new AsyncCommand(async () =>
        {
            if (Notifications.Selected is not { } alert || !Notifications.CanViewFollow) return;
            if (alert.FirstHash.Length == 0) await Task.Run(() => _store.EnsureFollowForTransferAsync(alert.WatchId, alert.Hash, recipient: alert.To));
            await Follow.ReloadTasksAsync(); await Follow.ShowAsync(alert.WatchId, alert.FirstHash.Length > 0 ? alert.From : alert.To,
                firstHash: alert.FirstHash.Length > 0 ? alert.FirstHash : alert.Hash, secondHash: alert.FirstHash.Length > 0 ? alert.Hash : "", c: alert.FirstHash.Length > 0 ? alert.To : ""); SelectedTab = 2;
        }, Report);
    }
    private async Task RefreshFollowPanelAsync()
    {
        try { await Follow.ReloadTasksAsync(); await Follow.RefreshLiveAsync(); }
        catch (Exception ex) { Report(ex); }
    }
    private async Task ShowPriorityPathAsync(Observer.Core.StrictQuietRow row)
    {
        await Follow.ReloadTasksAsync();
        await Follow.ShowAsync(row.WatchId, row.B, row.FirstHash, row.SecondHash, row.C,
            linkId: row.LinkId, observationId: row.ObservationId);
        if (SelectedTab == ShellTabs.Priority && PriorityObservations.Selected?.ObservationId == row.ObservationId)
            SelectedTab = ShellTabs.Follow;
    }
}
