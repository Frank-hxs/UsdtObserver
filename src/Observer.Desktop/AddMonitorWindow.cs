using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed class AddMonitorWindow : Window
{
    public MonitorConfig? Config { get; private set; }
    public AddMonitorWindow(ObserverStore store, MonitorConfig? editing = null, bool allowObservationChanges = false, IChainReader? probe = null)
    {
        Title = "添加只读监控"; Width = 620; Height = 800; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(20, 30, 48)); Foreground = Brushes.White;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        var panel = new StackPanel { Margin = new Thickness(30) }; Content = new ScrollViewer { Content = panel };
        var lifetime = new CancellationTokenSource(); Closing += (_, _) => lifetime.Cancel();
        panel.Children.Add(new TextBlock { Text = "配置观察任务", FontSize = 25, Margin = new Thickness(0, 0, 0, 15) });
        var chain = new ComboBox { ItemsSource = Enum.GetValues<Chain>(), SelectedItem = Chain.Tron, Padding = new Thickness(8) }; Label("网络"); panel.Children.Add(chain);
        var label = Field("任务名称", "我的观察任务");
        panel.Children.Add(new TextBlock { Text = "API Key 在「节点设置」统一管理，这里只添加观察目标。", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Aquamarine, Margin = new Thickness(0, 12, 0, 4) });
        var address = Field("公开观察地址（要监听的钱包，通常不是代币合约）", "");
        var silence = Field("静默观察秒数", "300");
        panel.Children.Add(new TextBlock { Text = "新交易确认后会自动提醒。确认、额外区块余量与索引缓冲可能带来数分钟延迟；实际覆盖时间见「运行质量」。", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 10, 0, 8) });
        var advanced = new StackPanel(); panel.Children.Add(new Expander { Header = "高级设置 · 合约、历史起点与确认余量", Content = advanced, Foreground = Brushes.White, Margin = new Thickness(0, 10, 0, 0) });
        var basic = panel;
        panel = advanced;
        var contract = Field("经你核验的 USDT 合约地址", "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t");
        var start = Field("起始高度（留空从当前确认边界开始）", "");
        var decimals = Field("合约精度", "6");
        var confirms = Field("确认深度（TRON 已固化后再留余量）", "20");
        panel = basic;
        if (editing != null)
        {
            Title = "修改监控任务"; chain.SelectedItem = editing.Chain; chain.IsEnabled = allowObservationChanges;
            label.Text = editing.Label;
            contract.Text = editing.Contract; address.Text = editing.Address; start.Text = editing.StartBlock.ToString();
            decimals.Text = editing.Decimals.ToString(); confirms.Text = editing.Confirmations.ToString(); silence.Text = editing.SilenceSeconds.ToString();
            foreach (var box in new[] { contract, address, start, decimals, confirms }) box.IsReadOnly = !allowObservationChanges;
            panel.Children.Add(new TextBlock { Text = allowObservationChanges ? "尚无扫描证据，可以修改观察范围。" : "可修改任务名称和静默时间。接口与 API Key 在统一节点设置修改；更换观察范围请新建任务。", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 10, 0, 0) });
        }
        var contractWatch = new CheckBox { Content = new TextBlock { Text = "我确实要观察代币合约本身，而不是某个钱包", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGoldenrodYellow }, Margin = new Thickness(0, 12, 0, 0), Visibility = Visibility.Collapsed };
        panel.Children.Add(contractWatch);
        void UpdateWarning() => contractWatch.Visibility = address.Text.Trim() == contract.Text.Trim() ? Visibility.Visible : Visibility.Collapsed;
        address.TextChanged += (_, _) => UpdateWarning(); contract.TextChanged += (_, _) => UpdateWarning(); UpdateWarning();
        var ack = new CheckBox { Content = "我已核对钱包地址、网络及高级设置中的 USDT 合约", IsChecked = editing != null && !allowObservationChanges, Foreground = Brushes.White, Margin = new Thickness(0, 18, 0, 10) }; panel.Children.Add(ack);
        var error = new TextBlock { Foreground = Brushes.Salmon, TextWrapping = TextWrapping.Wrap }; panel.Children.Add(error);
        var save = new Button { Content = "保存观察任务", Padding = new Thickness(12), Margin = new Thickness(0, 15, 0, 0) }; panel.Children.Add(save);
        save.Click += async (_, _) =>
        {
            panel.IsEnabled = false;
            try
            {
                var network = (Chain)chain.SelectedItem;
                var node = store.Connection(network) ?? throw new FormatException("请先在主界面的「节点设置」配置该网络；所有地址会共用它。");
                if (ack.IsChecked != true) throw new FormatException("请先核验资产合约与精度");
                if (string.IsNullOrWhiteSpace(label.Text) || label.Text.Length > 100) throw new FormatException("任务名称需要 1～100 字符");
                long height = 0;
                if (!string.IsNullOrWhiteSpace(start.Text) && (!long.TryParse(start.Text, out height) || height < 1)) throw new FormatException("起始高度必须留空或为大于零的整数");
                if (!int.TryParse(decimals.Text, out var precision) || precision is < 0 or > 36) throw new FormatException("精度必须为 0～36");
                if (!int.TryParse(confirms.Text, out var depth) || depth is < 1 or > 1000) throw new FormatException("确认深度必须为 1～1000");
                if (!int.TryParse(silence.Text, out var seconds) || seconds is < 30 or > 86400) throw new FormatException("静默时间必须为 30～86400 秒");
                string Normalize(string text) => network == Chain.Tron ? TronAddress.FromHex(TronAddress.ToHex(text.Trim())) : AddressRules.Evm(text);
                Config = new(editing?.Id ?? Guid.NewGuid().ToString("N"), label.Text.Trim(), network, node.Endpoint, Normalize(contract.Text), Normalize(address.Text), precision, height, depth, seconds, Enabled: editing?.Enabled ?? false, ApiKey: node.ApiKey);
                if (Config.Address == Config.Contract && contractWatch.IsChecked != true && (editing == null || allowObservationChanges)) throw new FormatException("观察地址填成了代币合约。请填写目标钱包地址；有意观察合约本身时请勾选相应说明。");
                if (height == 0)
                {
                    var head = store.RecentHead(network);
                    if (head == null)
                    {
                        error.Text = "正在获取共享确认边界…";
                        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                        head = await (probe ?? new ChainReader(http)).GetHeadAsync(Config, lifetime.Token); store.RememberHead(network, head.Value);
                    }
                    Config = Config with { StartBlock = Math.Max(1, head.Value - depth) };
                }
                if (!lifetime.IsCancellationRequested) DialogResult = true;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (FormatException ex) { error.Text = ex.Message; }
            catch (Exception ex) { App.Log(ex); error.Text = "只读接口验证失败；请检查地址、网络、配额或 API Key。配置尚未保存。"; }
            finally { panel.IsEnabled = true; }
        };
        void Label(string text) => panel.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 10, 0, 5), Foreground = new SolidColorBrush(Color.FromRgb(150, 170, 195)) });
        TextBox Field(string caption, string value) { Label(caption); var box = new TextBox { Text = value, Padding = new Thickness(8), FontSize = 13, Background = new SolidColorBrush(Color.FromRgb(29, 42, 64)), Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(48, 64, 88)), CaretBrush = Brushes.Aquamarine }; panel.Children.Add(box); return box; }
    }
}
