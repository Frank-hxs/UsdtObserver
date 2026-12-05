using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed class NodeSettingsWindow : Window
{
    public NodeConnection? SavedConnection { get; private set; }
    public NodeSettingsWindow(ObserverStore store, IChainReader? probeReader = null)
    {
        Title = "统一节点设置"; Width = 650; Height = 850; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(20, 30, 48)); Foreground = Brushes.White; FontFamily = new("Microsoft YaHei UI");
        var panel = new StackPanel { Margin = new Thickness(30) }; Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var lifetime = new CancellationTokenSource(); Closing += (_, _) => lifetime.Cancel();
        panel.Children.Add(new TextBlock { Text = "一次配置，所有地址共享。", FontSize = 24 });
        panel.Children.Add(new TextBlock { Text = "TRON 默认按地址增量查询；所有地址共用 API Key、请求预算与回执缓存。", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 15, 0, 20) });
        Label("网络"); var chain = new ComboBox { ItemsSource = Enum.GetValues<Chain>(), SelectedItem = Chain.Tron, Padding = new Thickness(8) }; panel.Children.Add(chain);
        Label("HTTPS 节点地址（TRON 填节点根地址）"); var endpoint = Input(); panel.Children.Add(endpoint);
        Label("TRON API Key（统一加密保存；留空时匿名请求保守限至每秒 1 次）");
        var key = new PasswordBox { Padding = new Thickness(10), Background = new SolidColorBrush(Color.FromRgb(29, 42, 64)), Foreground = Brushes.White }; panel.Children.Add(key);
        Label("每秒请求上限（按你的服务商配额设置，1～100）"); var rate = Input(); panel.Children.Add(rate);
        Label("每日只读请求预算（本机 UTC 日，80% 提醒，0 关闭提醒）"); var dayBudget = Input(); panel.Children.Add(dayBudget);
        Label("完整查询后的轮询间隔（秒，3～3600）"); var poll = Input(); panel.Children.Add(poll);
        Label("索引延迟缓冲（秒，5～600）"); var lag = Input(); panel.Children.Add(lag);
        Label("重叠补查范围（秒，30～3600，不能小于索引缓冲）"); var overlap = Input(); panel.Children.Add(overlap);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 20, 0, 12) }; panel.Children.Add(status);
        var save = new Button { Content = "保存节点设置", Padding = new Thickness(15), Background = Brushes.Aquamarine, Foreground = Brushes.Black }; panel.Children.Add(save);
        NodeConnection? loaded = null;
        void Load()
        {
            var network = (Chain)chain.SelectedItem; var current = loaded = store.Connection(network);
            endpoint.Text = current?.Endpoint ?? (network == Chain.Tron ? "https://api.trongrid.io" : ""); key.Password = current?.ApiKey ?? "";
            dayBudget.Text = (current?.EffectiveDailyWarningBudget ?? (network == Chain.Tron ? 100000 : 0)).ToString();
            rate.Text = (current?.RequestsPerSecond ?? 5).ToString(); poll.Text = (current?.PollSeconds ?? 10).ToString(); lag.Text = (current?.IndexLagSeconds ?? 30).ToString(); overlap.Text = (current?.OverlapSeconds ?? 120).ToString();
            status.Text = current == null ? "尚未配置。保存后添加地址不再填写 API Key。" : "已配置。修改后，所有同链监控将在下个采集周期使用新设置。";
        }
        chain.SelectionChanged += (_, _) => Load(); Load();
        save.Click += async (_, _) =>
        {
            panel.IsEnabled = false;
            try
            {
                var network = (Chain)chain.SelectedItem;
                if (!Uri.TryCreate(endpoint.Text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsoluteUri.Length > 2048) throw new FormatException("请输入有效的 HTTPS 根地址，不要在查询参数里填写 API Key");
                var apiKey = key.Password.Trim();
                if (!int.TryParse(dayBudget.Text, out var daily) || daily < 0) throw new FormatException("每日提醒预算应为非负整数");
                if (apiKey.Length > 512 || apiKey.Contains('\r') || apiKey.Contains('\n')) throw new FormatException("API Key 长度或换行格式异常，请检查复制内容");
                if (!int.TryParse(rate.Text, out var rps) || rps is < 1 or > 100 || !int.TryParse(poll.Text, out var seconds) || seconds is < 3 or > 3600 || !int.TryParse(lag.Text, out var buffer) || buffer is < 5 or > 600 || !int.TryParse(overlap.Text, out var repeat) || repeat is < 30 or > 3600 || repeat < buffer) throw new FormatException("请求预算、间隔或重叠范围不符合标注范围");
                long head, checkedUtc;
                if (loaded is { CheckedUtc: > 0 } && loaded.Chain == network && loaded.ApiKey == apiKey
                    && Uri.TryCreate(loaded.Endpoint, UriKind.Absolute, out var prior) && prior.AbsoluteUri == uri.AbsoluteUri)
                {
                    head = loaded.LastHead; checkedUtc = loaded.CheckedUtc;
                }
                else
                {
                    status.Text = "正在验证只读接口和网络…";
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                    var probe = new MonitorConfig("probe", "probe", network, uri.AbsoluteUri, "", "", 6, 1, ApiKey: apiKey);
                    head = await (probeReader ?? new ChainReader(http)).GetHeadAsync(probe, lifetime.Token);
                    checkedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
                lifetime.Token.ThrowIfCancellationRequested();
                var saved = new NodeConnection(network, uri.AbsoluteUri, apiKey, head, checkedUtc, rps, seconds, buffer, repeat) { DailyWarningBudget = daily };
                await Task.Run(() => store.SaveConnectionAsync(saved));
                SavedConnection = saved;
                if (!lifetime.IsCancellationRequested) DialogResult = true;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (FormatException ex) { status.Text = ex.Message; }
            catch (SourceRequestException ex) when (ex.QuotaExhausted) { status.Text = "服务商报告 API 额度已耗尽，节点验证暂时无法完成"; }
            catch (Exception ex) { App.Log(ex); status.Text = "验证失败，未覆盖已保存的节点。请检查网络、接口权限或 API Key。"; }
            finally { panel.IsEnabled = true; }
        };
        void Label(string text) => panel.Children.Add(new TextBlock { Text = text, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 12, 0, 6) });
        static TextBox Input() => new() { Padding = new Thickness(10), Background = new SolidColorBrush(Color.FromRgb(29, 42, 64)), Foreground = Brushes.White, CaretBrush = Brushes.Aquamarine };
    }
}
