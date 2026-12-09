using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

/// <summary>静默代付设置窗：启用开关、触发窗口、金额模式与限额、费用与确认参数。</summary>
public sealed class DisbursementSettingsWindow : Window
{
    public DisbursementOptions? Options { get; private set; }

    public DisbursementSettingsWindow(DisbursementOptions initial)
    {
        Title = "代付设置";
        Width = 600; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(12, 18, 32));
        Foreground = System.Windows.Media.Brushes.White;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
        MaxHeight = SystemParameters.WorkArea.Height - 40;
        var panel = new StackPanel { Margin = new Thickness(24) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        var enabled = new CheckBox
        {
            Content = "启用静默观察任务登记",
            IsChecked = initial.Enabled, Foreground = Foreground, Margin = new Thickness(0, 0, 0, 14)
        };
        panel.Children.Add(enabled);

        TextBox Number(string label, decimal value, string suffix = "")
        {
            panel.Children.Add(new TextBlock { Text = label, Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 6, 0, 4), TextWrapping = TextWrapping.Wrap });
            var box = new TextBox { Text = value.ToString("0.######", CultureInfo.InvariantCulture), Width = 200, HorizontalAlignment = HorizontalAlignment.Left };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            panel.Children.Add(box);
            if (suffix.Length > 0)
                panel.Children.Add(new TextBlock { Text = suffix, Foreground = System.Windows.Media.Brushes.DimGray, Margin = new Thickness(0, 2, 0, 6) });
            return box;
        }

        var minutes = Number("静默触发窗口 / 分钟（与重点观察一致，1–1440）", initial.WindowMinutes, "收款后持续无转出达到该时长时登记观察任务。");
        var percent = Number("跟随比例 / %（C 金额 × 比例，1–10000）", initial.FollowPercent);
        var fixedAmount = Number("固定金额 / USDT（金额模式为「自定义」时使用）", initial.FixedAmount);
        var single = Number("主钱包单笔转账上限 / USDT", initial.SingleLimit);
        var daily = Number("主钱包每日累计上限 / USDT（UTC 日）", initial.DailyLimit);
        var fee = Number("每笔能量费上限 / TRX", initial.FeeLimitSun / 1_000_000m, "确认窗口可为本笔交易调低上限。带宽费另计。");
        var poll = Number("静默扫描间隔 / 秒（5–3600）", initial.PollSeconds);
        var retryMax = Number("自动重试次数（0–20，0=关闭）", initial.RetryMax, "任务失败后由后台监控自动重试的次数（平台明确拒绝不重试）。");
        var retrySeconds = Number("自动重试间隔 / 秒（10–3600）", initial.RetrySeconds, "每次自动重试之间的等待时间。");
        var confirmWait = Number("确认等待时长 / 秒（30–3600，建议 180）", initial.ConfirmTimeoutSeconds,
            "广播后等待链上固化回执的时长；到期仍无回执会停在待核实（可重新确认恢复）。");

        panel.Children.Add(new TextBlock { Text = "金额模式", Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 10, 0, 4) });
        var mode = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        mode.Items.Add(new Choice<string>("跟随 C 收到的金额（按比例）", "FollowC"));
        mode.Items.Add(new Choice<string>("自定义固定金额", "Fixed"));
        mode.DisplayMemberPath = nameof(Choice<string>.Label);
        mode.SelectedValuePath = nameof(Choice<string>.Value);
        mode.SelectedValue = initial.AmountMode == DisbursementAmountMode.FollowC ? "FollowC" : "Fixed";
        System.Windows.Automation.AutomationProperties.SetName(mode, "金额模式");
        panel.Children.Add(mode);

        panel.Children.Add(new TextBlock
        {
            Text = "金额模式用于观察记录。实际付款使用确认窗口里填写的收款地址和金额，并受上述转账限额约束。",
            Foreground = System.Windows.Media.Brushes.LightSteelBlue, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0)
        });

        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.Salmon, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(error);
        var save = new Button { Content = "保存设置", Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 7, 14, 7) };
        panel.Children.Add(save);
        save.Click += (_, _) =>
        {
            try
            {
                if (!int.TryParse(minutes.Text, out var m) || !int.TryParse(poll.Text, out var p))
                    throw new FormatException("时长与间隔必须填写整数");
                if (!decimal.TryParse(percent.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var followPercent))
                    throw new FormatException("跟随比例必须是数字");
                if (!decimal.TryParse(fixedAmount.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var fixedValue))
                    throw new FormatException("固定金额必须是数字");
                if (!decimal.TryParse(single.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var singleLimit) ||
                    !decimal.TryParse(daily.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var dailyLimit))
                    throw new FormatException("单笔和每日限额必须是数字");
                if (!int.TryParse(retryMax.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var retryLimit) || retryLimit is < 0 or > 20)
                    throw new FormatException("自动重试次数必须是 0–20 的整数");
                if (!int.TryParse(retrySeconds.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var retryDelay) || retryDelay is < 10 or > 3600)
                    throw new FormatException("自动重试间隔必须是 10–3600 的整数秒");
                if (!int.TryParse(confirmWait.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var confirmSeconds) ||
                    confirmSeconds is < 30 or > 3600)
                    throw new FormatException("确认等待时长必须是 30–3600 的整数秒");
                if (!decimal.TryParse(fee.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var feeTrx) ||
                    feeTrx <= 0m || feeTrx > 1000m || decimal.Round(feeTrx, 6) != feeTrx)
                    throw new FormatException("能量费上限须大于 0 且不超过 1000 TRX，最多支持 6 位小数");
                Options = DisbursementOptions.Validate(initial with
                {
                    Enabled = enabled.IsChecked == true,
                    WindowMinutes = m,
                    AmountMode = (string)mode.SelectedValue == "Fixed" ? DisbursementAmountMode.Fixed : DisbursementAmountMode.FollowC,
                    FollowPercent = (int)decimal.Round(followPercent, 0),
                    FixedAmount = fixedValue,
                    SingleLimit = singleLimit,
                    DailyLimit = dailyLimit,
                    FeeLimitSun = (long)(feeTrx * 1_000_000m),
                    PollSeconds = p,
                    ConfirmTimeoutSeconds = confirmSeconds
                });
                DialogResult = true;
            }
            catch (FormatException ex) { error.Text = ex.Message; }
        };
    }
}
