using System.IO;
using System.Windows;
using System.Windows.Input;
using Observer.Core;

namespace Observer.Desktop;

public sealed partial class ShellViewModel
{
    private CancellationTokenSource? _cleanupCancellation;
    private int _viewGeneration;
    private bool _cleanupDialogOpen;
    private string _cleanupMessage = "";
    public string CleanupMessage { get => _cleanupMessage; private set { _cleanupMessage = value; Changed(); } }
    private string _lastCleanupMessage = "尚无清理记录", _lastCleanupBackupPath = "";
    public string LastCleanupMessage { get => _lastCleanupMessage; private set { _lastCleanupMessage = value; Changed(); } }
    public string LastCleanupBackupPath { get => _lastCleanupBackupPath; private set { _lastCleanupBackupPath = value; Changed(); Changed(nameof(HasCleanupBackup)); } }
    public bool HasCleanupBackup => LastCleanupBackupPath.Length > 0;
    public bool CleanupRunning => _cleanupCancellation != null;
    public ICommand ClearTrackingCommand { get; private set; } = null!;
    public ICommand ClearRisksCommand { get; private set; } = null!;
    public ICommand ClearNotificationsCommand { get; private set; } = null!;
    public ICommand ClearObservationsCommand { get; private set; } = null!;
    public ICommand ClearAllResultsCommand { get; private set; } = null!;
    public ICommand CancelCleanupCommand { get; private set; } = null!;
    public ICommand CopyCleanupBackupCommand { get; private set; } = null!;
    public ICommand OpenCleanupBackupCommand { get; private set; } = null!;
    private void InitializeMaintenanceCommands()
    {
        ClearTrackingCommand = new AsyncCommand(() => ConfirmCleanupAsync(DataClearScope.Tracking), Report);
        ClearRisksCommand = new AsyncCommand(() => ConfirmCleanupAsync(DataClearScope.Risks), Report);
        ClearNotificationsCommand = new AsyncCommand(() => ConfirmCleanupAsync(DataClearScope.Notifications), Report);
        ClearObservationsCommand = new AsyncCommand(() => ConfirmCleanupAsync(DataClearScope.Observations), Report);
        ClearAllResultsCommand = new AsyncCommand(() => ConfirmCleanupAsync(DataClearScope.AllResults), Report);
        CancelCleanupCommand = new UiCommand(_ => { _cleanupCancellation?.Cancel(); Status = "正在取消清理；已提交的清理不会撤销"; });
        CopyCleanupBackupCommand = new UiCommand(_ =>
        {
            if (!HasCleanupBackup) return;
            try { Clipboard.SetText(LastCleanupBackupPath); Status = "已复制备份完整路径"; }
            catch (System.Runtime.InteropServices.COMException) { Status = "剪贴板暂时忙，请稍后重试"; }
        });
        OpenCleanupBackupCommand = new UiCommand(_ =>
        {
            var directory = Path.GetDirectoryName(LastCleanupBackupPath);
            if (directory == null || !Directory.Exists(directory)) { Status = "备份目录不存在，请核对备份路径"; return; }
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(directory) { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { Report(ex); }
        });
    }
    private void ShowCleanupReceipt(CleanupReceipt? receipt)
    {
        if (receipt == null) return;
        LastCleanupBackupPath = receipt.BackupPath;
        LastCleanupMessage = $"{DateTimeOffset.FromUnixTimeMilliseconds(receipt.CompletedUtc).ToLocalTime():yyyy-MM-dd HH:mm:ss} · 已清空{DataMaintenanceWindow.ScopeLabel(receipt.Scope)} · {receipt.Deleted:N0} 条" + (HasCleanupBackup ? " · 已备份" : " · 未选择备份");
    }
    private async Task ConfirmCleanupAsync(DataClearScope scope)
    {
        if (TaskBusy || _shutdownRequested || CleanupRunning || _cleanupDialogOpen) return;
        _cleanupDialogOpen = true;
        bool backupFirst;
        try
        {
            var preview = await Task.Run(() => _store.PreviewCleanup(scope));
            if (TaskBusy || _shutdownRequested) return;
            var dialog = new DataMaintenanceWindow(preview) { Owner = Application.Current.MainWindow };
            if (dialog.ShowDialog() != true || TaskBusy || _shutdownRequested) return;
            backupFirst = dialog.BackupFirst;
        }
        finally { _cleanupDialogOpen = false; }
        using var cancellation = new CancellationTokenSource(); _cleanupCancellation = cancellation;
        Changed(nameof(CleanupRunning)); Changed(nameof(TaskControlsEnabled));
        string? backup = null; CleanupPreview? result = null; CleanupMessage = "正在准备清理…";
        await Notifications.SuspendForMaintenanceAsync(); ++_viewGeneration; Follow.InvalidateAfterCleanup();
        RiskPages.Clear(); NoticePages.Clear(); HealthPages.Clear(); SelectedRisk = null;
        PriorityObservations.Invalidate();
        try
        {
            Status = backupFirst ? "正在创建清理前备份，采集即将暂停…" : "正在暂停采集并清理所选数据…";
            await ChangeTasksAsync(async () =>
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if (backupFirst)
                {
                    var directory = Path.Combine(Path.GetDirectoryName(_store.DatabasePath)!, "backups"); Directory.CreateDirectory(directory);
                    var completed = Path.Combine(directory, $"before-cleanup-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.db");
                    await _store.BackupAsync(completed + ".pending"); File.Move(completed + ".pending", completed); backup = completed;
                }
                cancellation.Token.ThrowIfCancellationRequested(); result = await _store.ClearResultsAsync(scope, cancellation.Token, backup ?? "");
            }, suspend: true);
            ShowCleanupReceipt(await Task.Run(_store.LastCleanup));
            if (scope.HasFlag(DataClearScope.Notifications) || scope.HasFlag(DataClearScope.Tracking)) Notifications.ResetAfterCleanup();
            CleanupMessage = Status = $"已清空{DataMaintenanceWindow.ScopeLabel(scope)} · 实际 {result?.Total ?? 0:N0} 条；原运行状态已恢复" + (backup == null ? "" : $" · 备份：{backup}");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { CleanupMessage = Status = "清理已取消，未提交的数据删除已回滚" + (backup == null ? "" : $" · 已生成备份：{backup}"); }
        catch (Exception ex) { CleanupMessage = $"清理未完整完成（{ex.GetType().Name}）；未提交事务已回滚。请核对最近一次清理记录和备份。"; throw; }
        finally
        {
            _cleanupCancellation = null; Changed(nameof(CleanupRunning)); Changed(nameof(TaskControlsEnabled)); Notifications.ResumeAfterMaintenance();
            if (SelectedTab == ShellTabs.Priority && !_shutdownRequested) await PriorityObservations.ActivateAsync();
            await Follow.RefreshLiveAsync(); await Notifications.RefreshAsync(); await RefreshAsync();
        }
    }
}
