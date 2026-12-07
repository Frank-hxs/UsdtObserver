using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed record DisbursementExecutionPlan(decimal Amount, long FeeLimitSun)
{
    public DisbursementPreflight? ReviewedFees { get; init; }
}

/// <summary>
/// 两跳执行确认窗：展示默认转出主钱包、两跳地址与金额、两跳费用估算、余额预检与费用补充方案；金额可现场修改
/// （第一笔已广播时锁定）。点击「确认并执行」后由视图模型调用 DisbursementPaymentService 连贯完成两跳。
/// </summary>
public sealed class DisbursementExecuteWindow : Window
{
    private readonly TextBox _amount;
    private readonly TextBlock _fee;
    private readonly Button _confirm;
    public DisbursementExecutionPlan? Plan { get; private set; }

    public DisbursementExecuteWindow(DisbursementRow row, string mainWallet, OutgoingWalletPreference preference,
        DisbursementOptions options, DisbursementPreflight? preflight, MainWalletRow? displayWallet = null)
    {
        Title = "确认执行两跳转账";
        Width = 660; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(12, 18, 32));
        Foreground = System.Windows.Media.Brushes.White;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
        MaxHeight = SystemParameters.WorkArea.Height - 40;
        var panel = new StackPanel { Margin = new Thickness(24) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        TextBlock Line(string label, string value)
        {
            panel.Children.Add(new TextBlock { Text = label, Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 10, 0, 4) });
            var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontFamily = new System.Windows.Media.FontFamily("Consolas") };
            panel.Children.Add(text);
            return text;
        }

        panel.Children.Add(new TextBlock { Text = "两笔转账一经广播不可撤销，请核对以下信息。", Foreground = System.Windows.Media.Brushes.Salmon, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        if (row.FirstHash.Length > 0)
            panel.Children.Add(new TextBlock
            {
                Text = $"第一笔已广播（{row.FirstHash}），本次将核对其回执并继续未完成部分；金额已锁定。",
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xC7, 0x7B)),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6)
            });
        Line("出账主钱包（当前默认转出）", mainWallet + (preference.Wallet is { Label.Length: > 0 } wallet ? $"（{wallet.Label}）" : ""));
        if (displayWallet != null && string.Equals(displayWallet.Address, mainWallet, StringComparison.Ordinal) &&
            (preflight?.MainUsdt == null || preflight.MainTrx == null) &&
            (preflight == null || string.Equals(preflight.MainAddress, mainWallet, StringComparison.Ordinal)))
            Line("主钱包余额（独立核实）", "").SetBinding(TextBlock.TextProperty,
                new Binding(nameof(MainWalletRow.BalanceDisplay)) { Source = displayWallet, Mode = BindingMode.OneWay });
        Line("第一跳 · 收款", row.MatchedAddress + $"（与 C 后 {row.MatchedSuffix} 位一致）");
        Line("第二跳 · 收款（C）", row.CAddress);
        panel.Children.Add(new TextBlock { Text = "计划金额 / USDT（最多 6 位小数）", Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 12, 0, 4) });
        _amount = new TextBox { Text = row.AmountText, FontFamily = new System.Windows.Media.FontFamily("Consolas"), IsEnabled = row.FirstHash.Length == 0 };
        System.Windows.Automation.AutomationProperties.SetName(_amount, "代付金额");
        panel.Children.Add(_amount);

        // fee_limit 按「全额链上费用」的 3 倍设置（而不是扣除已有能量后的净额）：
        // 预检时能量被租赁覆盖、广播时能量却可能已过期，fee_limit 必须留足用 TRX 补足整个能量的额度。
        var basis = preflight?.First.GrossTotalTrx ?? preflight?.First.TotalTrx;
        var feeLimit = Math.Min(options.FeeLimitSun, basis is { } total
            ? Math.Max(1_000_000L, (long)decimal.Round(total * 1_000_000m * 3m, 0))
            : options.FeeLimitSun);
        _fee = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.LightSteelBlue, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
            Text = preflight == null
                ? $"每笔合约费用上限（能量+带宽） {feeLimit / 1_000_000m:0.######} TRX，带宽费另计。本次未取得平台报价，可扣平台租金为 0 TRX。"
                : $"第一跳若直接付网络费：{preflight.First.Summary}" +
                  (preflight.First.Notice.Length > 0 ? " · " + preflight.First.Notice : "") +
                  $"\n第二跳若直接付网络费：{preflight.Second.Summary}" +
                  (preflight.Second.Notice.Length > 0 ? " · " + preflight.Second.Notice : "") +
                  $"\n每笔合约费用上限（能量+带宽） {feeLimit / 1_000_000m:0.######} TRX，带宽费另计"
        };
        panel.Children.Add(_fee);

        if (preflight != null)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"第一笔能量（主钱包）：{preflight.FirstEnergy.Text}\n第二笔能量（中间钱包）：{preflight.SecondEnergy.Text}",
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8A, 0xE6, 0xCD)),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
            });
            if (preflight.PrepareActivation || preflight.PrepareRentLots > 0 || preflight.ReserveUsdt > 0m)
            {
                var prepare = new System.Text.StringBuilder("匹配地址首次使用准备：\n");
                if (preflight.PrepareActivation) prepare.Append("① 先转 0.000001 TRX 激活该地址\n");
                if (preflight.PrepareRentLots > 0) prepare.Append($"② 租赁 {preflight.PrepareRentEnergy:N0} 能量给该地址（{preflight.PrepareRentLots} 份 · 租金 {preflight.PrepareRentTrx:0.######} TRX）\n");
                if (preflight.ReserveUsdt > 0m) prepare.Append($"③ 首笔多转 {preflight.ReserveUsdt:0.######} USDT：本次留存 0.01 USDT，下次网络费以当时估算为准");
                panel.Children.Add(new TextBlock
                {
                    Text = prepare.ToString().TrimEnd(), Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xC7, 0x7B)),
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
                });
            }
        }

        if (preflight != null)
        {
            var balances = new System.Text.StringBuilder();
            balances.Append($"本次预检余额　主钱包 USDT {Text(preflight.MainUsdt)}　主钱包 TRX {Text(preflight.MainTrx)}　中间钱包 TRX {Text(preflight.MatchedTrx)}");
            panel.Children.Add(new TextBlock
            {
                Text = balances.ToString(), Foreground = System.Windows.Media.Brushes.LightSteelBlue,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
            });

            // 预计网络费与实际转出的 TRX 分开显示：预留是估算值（×1.5 余量、受费用上限约束），不是支出硬上限。
            var cap = options.FeeLimitSun / 1_000_000m;
            var funding = new System.Text.StringBuilder();
            if (preflight.Second.TotalTrx is { } fee)
                funding.Append($"第二跳预计网络费（{(preflight.PrepareActivation ? "未激活地址的本地参考值" : "节点估算")}）：{fee:0.######} TRX" +
                               (preflight.Second.EnergyUsed is { } energy ? $"（能量 {energy:N0}）" : ""));
            else
                funding.Append("第二跳预计网络费：未取得节点估算");
            funding.Append($"\n补款预留 = 估算 × 1.5 余量，再受每笔费用上限 {cap:0.######} TRX 约束 → {Text(preflight.BurnReserveTrx)} TRX");
            if (preflight.FundTrx is { } fund)
                funding.Append(fund > 0m
                    ? $"\n本次从主钱包转出的 TRX（费用补充）：{fund:0.######} TRX" +
                      (preflight.MatchedTrx is { } own && own > 0m ? $"（匹配地址现有 {own:0.######}，实际转出 = 预留 − 现有）" : "")
                    : "\n本次从主钱包转出的 TRX（费用补充）：0 TRX");
            panel.Children.Add(new TextBlock
            {
                Text = funding.ToString(), Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF4, 0xC7, 0x7B)),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
            });
            if (preflight.BalanceReadIssues.Count > 0)
                Line("本次余额查询详情", string.Join("\n", preflight.BalanceReadIssues));
        }

        panel.Children.Add(new TextBlock
        {
            Text = $"限额：单笔 {options.SingleLimit:0.######} / 每日 {options.DailyLimit:0.######} USDT（UTC 日）。执行前仍会校验余额与费用，广播后不会重试。",
            Foreground = System.Windows.Media.Brushes.LightSteelBlue, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
        });

        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.Salmon, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        if (preflight?.HasError == true) error.Text = preflight.Error;
        else if (preflight?.FundTrx == null) error.Text = "本次预览未完成，无法核对额外 TRX 支出，已暂停执行。";
        if (preflight != null && !string.Equals(preflight.MainAddress, mainWallet, StringComparison.Ordinal))
            error.Text = "取得报价时转出主钱包已更改，请关闭并重新核对付款地址和费用。";
        panel.Children.Add(error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "取消", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 10, 0), Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x35, 0x4B)), Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xCB, 0xD5, 0xE1)) };
        _confirm = new Button { Content = "确认并执行两跳", Padding = new Thickness(14, 7, 14, 7), IsEnabled = error.Text.Length == 0 };
        buttons.Children.Add(cancel); buttons.Children.Add(_confirm);
        panel.Children.Add(buttons);
        cancel.Click += (_, _) => { DialogResult = false; Close(); };
        _confirm.Click += (_, _) =>
        {
            try
            {
                var amount = UsdtAmount.Parse(_amount.Text);
                if (amount > options.SingleLimit) throw new FormatException($"金额超过单笔上限 {options.SingleLimit:0.######} USDT");
                // 金额一旦更改，旧报价（模拟费用、留存、补款、租金）全部失效，必须重新预检。
                if (preflight is { } reviewed && amount != reviewed.AmountUsdt)
                    throw new FormatException($"本次报价对应 {reviewed.AmountUsdt:0.######} USDT。更改金额后必须重新预检，不能沿用这份报价。");
                Plan = new DisbursementExecutionPlan(amount, feeLimit) { ReviewedFees = preflight };
                DialogResult = true;
            }
            catch (FormatException ex) { error.Text = ex.Message; }
        };
        Loaded += (_, _) => _amount.Focus();
    }

    private static string Text(decimal? value) => value is { } v ? v.ToString("0.######", CultureInfo.InvariantCulture) : "未取得";
}
