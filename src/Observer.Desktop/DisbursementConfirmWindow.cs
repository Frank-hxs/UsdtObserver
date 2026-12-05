using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed record DisbursementConfirmation(decimal Amount, string MainWalletAddress);

/// <summary>代付人工确认窗：展示完整触发信息、匹配结果与两跳计划，金额可现场修改。</summary>
public sealed class DisbursementConfirmWindow : Window
{
    public DisbursementConfirmation? Result { get; private set; }
    private readonly TextBox _amount;
    private readonly TextBlock _balance;
    private readonly Func<string, Task<string?>>? _balanceProvider;
    private readonly ComboBox _wallet;
    private int _balanceQuery;

    public DisbursementConfirmWindow(DisbursementRow row, IReadOnlyList<MainWalletEntry> signableMainWallets,
        DisbursementOptions options, Func<string, Task<string?>>? balanceProvider = null)
    {
        _balanceProvider = balanceProvider;
        Title = "确认静默代付";
        Width = 620; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(12, 18, 32));
        Foreground = System.Windows.Media.Brushes.White;
        FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI");
        var panel = new StackPanel { Margin = new Thickness(24) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        MaxHeight = SystemParameters.WorkArea.Height - 40;

        void Line(string label, string value)
        {
            panel.Children.Add(new TextBlock { Text = label, Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 8, 0, 4) });
            panel.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, FontFamily = new System.Windows.Media.FontFamily("Consolas") });
        }

        panel.Children.Add(new TextBlock { Text = "请核对以下信息后确认执行。两笔转账一经广播不可撤销。", Foreground = System.Windows.Media.Brushes.Salmon, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        Line("触发时间", row.CreatedTime);
        Line("C 地址（收款后静默）", row.CAddress);
        Line("B 地址", row.BAddress);
        Line("C 收到金额", row.ObservedAmountText + " USDT");
        Line("匹配的自有地址", row.MatchedAddress + $"（与 C 后 {row.MatchedSuffix} 位一致）");
        Line("两跳计划", "① 主钱包 → 匹配的自有地址 → ② 匹配的自有地址 → C");

        panel.Children.Add(new TextBlock { Text = "代付金额 / USDT（可修改，最多 6 位小数）", Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 14, 0, 4) });
        _amount = new TextBox { Text = row.AmountText, FontFamily = new System.Windows.Media.FontFamily("Consolas") };
        System.Windows.Automation.AutomationProperties.SetName(_amount, "代付金额");
        panel.Children.Add(_amount);

        panel.Children.Add(new TextBlock { Text = "出账主钱包（均已在独立库保存私钥）", Foreground = System.Windows.Media.Brushes.LightSteelBlue, Margin = new Thickness(0, 12, 0, 4) });
        var wallet = new ComboBox { DisplayMemberPath = nameof(MainWalletEntry.Address), Width = 520, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var entry in signableMainWallets) wallet.Items.Add(entry);
        var preferred = signableMainWallets.FirstOrDefault(entry => entry.Address == options.MainWalletAddress) ?? signableMainWallets.FirstOrDefault();
        if (preferred != null) wallet.SelectedItem = preferred;
        System.Windows.Automation.AutomationProperties.SetName(wallet, "出账主钱包");
        panel.Children.Add(wallet);
        _wallet = wallet;

        _balance = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.LightSteelBlue, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0), Text = "余额查询中…"
        };
        panel.Children.Add(_balance);
        wallet.SelectionChanged += (_, _) => _ = RefreshBalanceAsync();
        Loaded += (_, _) => _ = RefreshBalanceAsync();

        panel.Children.Add(new TextBlock
        {
            Text = $"限额：单笔 {options.SingleLimit:0.##} / 今日累计 {options.DailyLimit:0.##} USDT；每笔费用上限 {options.FeeLimitSun / 1_000_000m:0.##} TRX。执行前会再次校验主钱包 USDT 与双方 TRX 余额，不足会提示且不上链。",
            Foreground = System.Windows.Media.Brushes.LightSteelBlue, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0)
        });

        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.Salmon, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "取消", Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(0, 0, 10, 0) };
        var confirm = new Button { Content = "确认并执行", Padding = new Thickness(14, 7, 14, 7) };
        buttons.Children.Add(cancel); buttons.Children.Add(confirm);
        panel.Children.Add(buttons);
        cancel.Click += (_, _) => { DialogResult = false; Close(); };
        confirm.Click += (_, _) =>
        {
            try
            {
                var amount = UsdtAmount.Parse(_amount.Text);
                if (wallet.SelectedItem is not MainWalletEntry selected) throw new FormatException("请选择出账主钱包");
                if (amount > options.SingleLimit) throw new FormatException($"金额超过单笔上限 {options.SingleLimit:0.##}");
                Result = new DisbursementConfirmation(amount, selected.Address);
                DialogResult = true;
            }
            catch (FormatException ex) { error.Text = ex.Message; }
        };
        Loaded += (_, _) => _amount.Focus();
        _ = row;
        _ = CultureInfo.InvariantCulture;
    }

    /// <summary>按当前选中的主钱包刷新余额显示；切换钱包时旧查询结果作废。</summary>
    private async Task RefreshBalanceAsync()
    {
        if (_balanceProvider == null || _wallet.SelectedItem is not MainWalletEntry selected) return;
        var generation = ++_balanceQuery;
        var text = await _balanceProvider(selected.Address);
        if (generation != _balanceQuery || !IsLoaded) return;
        _balance.Text = text ?? "余额查询未完成：请确认 TRON 节点已配置且可用；执行前仍会再次校验";
    }
}
