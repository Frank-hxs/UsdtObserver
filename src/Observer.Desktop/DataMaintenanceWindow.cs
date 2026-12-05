using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Observer.Core;

namespace Observer.Desktop;

public sealed class DataMaintenanceWindow : Window
{
    public bool BackupFirst { get; private set; } = true;
    public static string ScopeLabel(DataClearScope scope) => scope switch
    {
        DataClearScope.Tracking => "全部跟踪数据", DataClearScope.Risks => "全部风险线索",
        DataClearScope.Notifications => "全部通知记录", DataClearScope.Observations => "全部观察记录", _ => "全部分析与提醒结果"
    };
    public DataMaintenanceWindow(CleanupPreview preview)
    {
        var label = ScopeLabel(preview.Scope);
        Title = "清空确认 · " + label; Width = 580; SizeToContent = SizeToContent.Height;
        MaxHeight = SystemParameters.WorkArea.Height - 40; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(12, 18, 32)); Foreground = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        var panel = new StackPanel { Margin = new Thickness(24) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(new TextBlock { Text = "清空" + label, FontSize = 24, Margin = new Thickness(0, 0, 0, 16) });
        panel.Children.Add(new TextBlock { Text = $"当前约 {preview.Total:N0} 条：跟踪线索 {preview.FollowLinks:N0} · C观察 {preview.CObservations:N0}\n风险线索 {preview.Risks:N0} · 通知 {preview.Alerts:N0} · 观察记录 {preview.Observations:N0}", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 0, 0, 14) });
        var details = "范围为所有任务、所有历史记录，不受当前搜索条件影响。监控地址、勾选、运行意图、API配置和交易账本保留。";
        if (preview.Scope.HasFlag(DataClearScope.Tracking)) details += "\n跟踪队列、C观察、对应提醒和未完成的自动查询一并清空；后续只自动发现清理点之后发生的新首跳。已有数据关联仍可从交易账本查询。";
        if (preview.Scope.HasFlag(DataClearScope.Notifications)) details += "\n旧通知删除并保留最小去重标记，重叠补查不会重复弹出；新的交易与规则结果继续提醒。";
        if (preview.Scope.HasFlag(DataClearScope.Risks)) details += "\n旧风险结果删除，后续新首跳可触发新分析。";
        if (preview.Scope.HasFlag(DataClearScope.Observations)) details += "\n旧静默观察删除，清理点之前的观察窗口不会重新生成。";
        panel.Children.Add(new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue });
        var backup = new CheckBox { Content = "清理前自动创建一致性备份（推荐）", IsChecked = true, Foreground = Foreground, Margin = new Thickness(0, 18, 0, 12) };
        panel.Children.Add(backup);
        panel.Children.Add(new TextBlock { Text = "确认后短暂停止采集，清理完成后恢复此前运行的任务。备份失败将停止清理；清理事务可取消，提交后需通过备份恢复。", Foreground = Brushes.Salmon, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 10, 0) });
        var confirm = new Button { Content = "确认清空", Background = new SolidColorBrush(Color.FromRgb(145, 61, 68)), Foreground = Brushes.White };
        confirm.Click += (_, _) => { BackupFirst = backup.IsChecked == true; DialogResult = true; };
        actions.Children.Add(confirm); panel.Children.Add(actions);
    }
}
