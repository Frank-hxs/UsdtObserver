using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.UiSmoke;

internal static partial class Program
{
    private sealed class DashboardNode : HttpMessageHandler
    {
        public volatile bool Fail;
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            var body = request.RequestUri!.AbsolutePath switch
            {
                "/wallet/triggerconstantcontract" => Fail ? """{"result":{"result":false}}""" :
                    JsonSerializer.Serialize(new { result = new { result = true }, constant_result = new[] { 121920000L.ToString("x64") } }),
                "/wallet/getaccount" => """{"balance":68217383}""",
                _ => throw new InvalidDataException("Unexpected call outside read-only wallet balances")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static async Task CheckWalletDashboardAsync(ShellViewModel vm, MainWindow window, DashboardNode node,
        ReadOnlyRequestDispatcher requests, string directory)
    {
        Directory.CreateDirectory(directory); var checks = new List<string>();
        void Check(bool condition, string name) { if (!condition) throw new InvalidDataException(name); checks.Add(name); }
        async Task LayoutAsync() => await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        void SavePreview(FrameworkElement element, string name)
        {
            var width = (int)Math.Ceiling(element.ActualWidth); var height = (int)Math.Ceiling(element.ActualHeight);
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen()) drawing.DrawRectangle(new VisualBrush(element), null, new Rect(0, 0, width, height));
            var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); image.Render(visual);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(directory, name)); png.Save(file);
        }
        try
        {
            var badge = (Button)window.FindName("MainWalletBadge");
            Check(vm.MainWallets.HeaderState == "钱包库未连接", "an unavailable wallet store is identifiable");
            ExecuteCatalogButton(badge); await LayoutAsync();
            Check(vm.SelectedTab == ShellTabs.MainWallets && FindChild<MainWalletPanel>(window) != null, "the header opens the main-wallet tab");
            var first = new MainWalletRow(new(1, Chain.Tron, TronAddress.FromHex("41" + new string('2', 40)), "日常收款", false, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            vm.MainWallets.Rows.Add(first); vm.MainWallets.Selected = first;
            await WaitForCatalogAsync(() => vm.MainWallets.HeaderVerified && !vm.MainWallets.IsBalanceBusy);
            Check(vm.MainWallets.HeaderAmounts.Contains("121.92 USDT") && vm.MainWallets.HeaderAmounts.Contains("68.217383 TRX") &&
                node.Calls == 2, "choosing a wallet automatically verifies both balances");
            Check(vm.MainWallets.HeaderDetail.Contains(first.Address) && vm.MainWallets.HeaderWallet.Contains("日常收款"), "the header identifies the selected wallet");
            await LayoutAsync();
            SavePreview(badge, "main-wallet-badge.png");
            var time = first.BalanceTime;
            requests.InvalidateCache(); node.Fail = true;
            vm.MainWallets.VerifyCurrentCommand.Execute(null);
            await WaitForCatalogAsync(() => !vm.MainWallets.IsBalanceBusy && vm.MainWallets.HeaderState == "余额未核实");
            Check(!vm.MainWallets.HeaderVerified && vm.MainWallets.HeaderAmounts.Contains("上次 121.92") && first.BalanceTime == time,
                "a rejected refresh keeps the last confirmed numbers labelled as historical");
            vm.SelectedTab = ShellTabs.WalletTransfers; await LayoutAsync();
            Check(FindChild<WalletTransferHistoryView>(window) != null, "transfers have a separate paginated view");
            vm.SelectedTab = ShellTabs.WalletGeneration; await LayoutAsync();
            Check(FindChild<WalletGenerationPanel>(window) != null && FindChild<OwnWalletCatalogPanel>(window) != null, "generation and its public catalog share their own tab");
            vm.SelectedTab = ShellTabs.Settings; await LayoutAsync();
            Check(FindChild<WalletGenerationPanel>(window) == null && FindChild<MainWalletPanel>(window) == null, "settings does not duplicate wallet panels");
            var retention = FindChild<HistoryRetentionPanel>(window)!;
            retention.BringIntoView(); await LayoutAsync();
            await WaitForCatalogAsync(() => vm.HistoryRetention.CanEdit);
            var notification = CatalogDescendants<CheckBox>(retention).Single(c => Equals(c.Content, "通知记录"));
            var save = CatalogDescendants<Button>(retention).Single(b => Equals(b.Content, "保存清理设置"));
            Check(!save.IsEnabled && notification.IsChecked == false, "no categories are deleted by default");
            notification.IsChecked = true; await LayoutAsync();
            Check(save.IsEnabled && vm.HistoryRetention.Notifications && !vm.HistoryRetention.Observations, "retention can be selected independently in settings");
            ExecuteCatalogButton(save);
            await WaitForCatalogAsync(() => !vm.HistoryRetention.CanSave && vm.HistoryRetention.Status.StartsWith("已启用"));
            await LayoutAsync(); SavePreview(retention, "history-settings.png");
            notification.IsChecked = false; await LayoutAsync(); ExecuteCatalogButton(save);
            await WaitForCatalogAsync(() => vm.HistoryRetention.Status == "自动清理已关闭");
            Check(!vm.HistoryRetention.CanSave && notification.IsChecked == false, "clearing and saving selections stops retention");
            var tabs = FindChild<TabControl>(window)!;
            var ids = tabs.Items.OfType<TabItem>().Select(i => i.Tag).ToArray();
            Check(ids.Distinct().Count() == ids.Length && ids.Contains(ShellTabs.Disbursement), "all navigation tags are unique and the previous record tab remains");
            Check(node.Calls == 3, "tab navigation does not repeat balance calls");
            File.WriteAllLines(Path.Combine(directory, "wallet-checks.txt"), checks);
        }
        catch (Exception e)
        {
            Environment.ExitCode = 2;
            File.WriteAllLines(Path.Combine(directory, "wallet-checks.txt"), checks.Append("FAIL " + e));
        }
    }
}
