using System.Windows;
using System.Windows.Controls;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed class FollowSettingsWindow : Window
{
    public FollowOptions? Options { get; private set; }
    public FollowSettingsWindow(FollowOptions initial)
    {
        Title = "自动二层跟踪设置"; Width = 570; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(12, 18, 32)); Foreground = System.Windows.Media.Brushes.White;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
        MaxHeight = SystemParameters.WorkArea.Height - 40;
        var panel = new StackPanel { Margin = new Thickness(24) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var enabled = new CheckBox { Content = "启用 A→B→C 自动跟踪和 C 观察", IsChecked = initial.Enabled, Foreground = Foreground, Margin = new Thickness(0, 0, 0, 18) }; panel.Children.Add(enabled);
        TextBox Field(string label, int value, string name = "")
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6) });
            var box = new TextBox { Name = name, Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture), Margin = new Thickness(0, 0, 0, 12) };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            panel.Children.Add(box); return box;
        }
        void Presets(string name, TextBox target, params int[] values)
        {
            var presets = new WrapPanel { Name = name, Margin = new Thickness(0, 0, 0, 8) };
            foreach (var value in values)
            {
                var preset = new Button { Content = value + " 分钟", Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 4), ToolTip = "选择后点击保存生效" };
                preset.Click += (_, _) => target.Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture); presets.Children.Add(preset);
            }
            panel.Children.Add(presets);
        }
        var minutes = Field("每笔首跳后的跟踪时长 / 自动发现回溯（1–10080 分钟）", initial.WindowMinutes, "FirstHopMinutesInput");
        Presets("FirstHopMinutePresets", minutes, 1, 5, 15, 30, 60);
        var durationHint = new TextBlock { Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 0, 0, 12), TextWrapping = TextWrapping.Wrap };
        void UpdateDurationHint() => durationHint.Text = int.TryParse(minutes.Text, out var value) && value is >= 1 and <= 10080
            ? $"当前时长：{value} 分钟（{value / 60} 小时 {value % 60} 分钟）；已建立线索的截止时间保持原值。"
            : "请输入 1–10080 的整数分钟。";
        minutes.TextChanged += (_, _) => UpdateDurationHint(); UpdateDurationHint(); panel.Children.Add(durationHint);
        var cMinutes = Field("C收款后观察时长（1–1440 分钟，默认5分钟）", initial.CObservationMinutes, "CObservationMinutesInput");
        Presets("CObservationMinutePresets", cMinutes, 1, 3, 5, 10, 15, 30);
        var cDurationHint = new TextBlock { Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 0, 0, 12), TextWrapping = TextWrapping.Wrap };
        void UpdateCDurationHint() => cDurationHint.Text = int.TryParse(cMinutes.Text, out var value) && value is >= 1 and <= 1440
            ? $"新观察从C收款时刻起计算 {value} 分钟；修改仅影响新建观察，已有观察保留各自截止时间。"
            : "C观察时长请输入 1–1440 的整数分钟。";
        cMinutes.TextChanged += (_, _) => UpdateCDurationHint(); UpdateCDurationHint(); panel.Children.Add(cDurationHint);
        var pending = Field("首跳 / C观察各自上限（10–10000；满额暂停新发现）", initial.MaxPending);
        var round = Field("每轮 B / C 各类地址上限（1–8；共享 API 配额）", initial.TargetsPerRound);
        var poll = Field("已追平地址的轮询间隔（10–3600 秒）", initial.PollSeconds);
        panel.Children.Add(new TextBlock
        {
            Text = "未终止的首跳链发现C后自动观察，无需逐个登记地址。父任务和二层跟踪运行时自动查询；C观察只显示在两层路径，不会增加工作台任务。窗口内B向其他地址转出，则本次A→B整链放弃：停止B及该链所有C的查询，也不继续跟踪新接收地址。以后新的A→B可建立新链。C转出则结束该次C观察。",
            TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 0, 0, 14)
        });
        panel.Children.Add(new TextBlock { Text = "首跳跟踪时长与C观察时长分别计算。到期后自动核验B和C在整个窗口内的交易：数据齐备且未见B分流、C转出时结束观察并重点提醒；数据未齐显示到期待核验，恢复后自动补查。观察结果不能作为安全证明。", TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 0, 0, 14) });
        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.Salmon, TextWrapping = TextWrapping.Wrap }; panel.Children.Add(error);
        var save = new Button { Content = "保存跟踪设置", Margin = new Thickness(0, 10, 0, 0) }; panel.Children.Add(save);
        save.Click += (_, _) =>
        {
            try
            {
                if (!int.TryParse(minutes.Text, out var m) || !int.TryParse(cMinutes.Text, out var cm) || !int.TryParse(pending.Text, out var p) || !int.TryParse(round.Text, out var r) || !int.TryParse(poll.Text, out var s)) throw new FormatException("参数必须填写整数");
                Options = ObserverStore.ValidateFollowSettings(initial with { Enabled = enabled.IsChecked == true, WindowMinutes = m, CObservationMinutes = cm, MaxPending = p, TargetsPerRound = r, PollSeconds = s }); DialogResult = true;
            }
            catch (FormatException ex) { error.Text = ex.Message; }
        };
    }
}
