using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Observer.Core;

namespace Observer.Desktop;

public sealed class CachedPathsWindow : Window
{
    public CachedPathsWindow(IReadOnlyList<PathRow> rows)
    {
        Title = "全部网络 · 已采集的两层关联"; Width = 1080; Height = 600; MinWidth = 760; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(12, 18, 32)); Foreground = System.Windows.Media.Brushes.White;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
        var layout = new Grid { Margin = new Thickness(20) }; Content = layout;
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new()); layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.Children.Add(new TextBlock { Text = $"本地已有证据 · {rows.Count} 条（最多100条） · 各任务最近100条首跳内的24小时关联；未订阅的 EVM 地址不会自动补查。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });
        var pages = new LocalListPage<PathRow>(rows.ToArray(), 25);
        pages.Refresh();
        var table = new DataGrid { DataContext = pages, SelectionMode = DataGridSelectionMode.Single };
        table.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(pages.Rows)));
        Grid.SetRow(table, 1); layout.Children.Add(table);
        var buttons = new PageButtons { DataContext = pages }; Grid.SetRow(buttons, 2); layout.Children.Add(buttons);
        foreach (var (title, field) in new[] { ("A · 监控地址", "A"), ("B · 中间地址", "B"), ("C · 后续接收", "C") })
            table.Columns.Add(new DataGridTextColumn { Header = title, Binding = new Binding(field), Width = new DataGridLength(318) });
        var details = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 12, 0, 0), Text = "选择关联，核对完整地址与两笔交易哈希。" }; Grid.SetRow(details, 3); layout.Children.Add(details);
        pages.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(pages.Rows)) details.Text = "选择关联，核对完整地址与两笔交易哈希。"; };
        table.SelectionChanged += (_, _) => { if (table.SelectedItem is PathRow row) details.Text = $"A：{row.A}\nB：{row.B}\nC：{row.C}\nA→B：{row.FirstHash}\nB→C：{row.SecondHash}"; };
    }
}
