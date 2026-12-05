using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.DirectPayments;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var paths = new ApplicationPaths(AppContext.BaseDirectory);
        if (!File.Exists(paths.MySqlConfigurationPath))
        {
            var choose = new OpenFolderDialog { Title = "选择已经配置 MySQL 的澄镜程序目录" };
            if (choose.ShowDialog() != true) return 0;
            paths = new ApplicationPaths(choose.FolderName);
        }
        try
        {
            // Read the active profile under the current Windows account. Pending changes belong to the main application's startup.
            MySqlStorageConfiguration.Load(paths.MySqlConfigurationPath, paths.MonitoringDatabasePath, paths.CatalogDatabasePath, paths.WalletDatabasePath);
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Theme.xaml") });
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 32 * 1024 * 1024 };
            var reads = new ReadOnlyRequestDispatcher(http);
            var monitor = new ObserverStore(paths.MonitoringDatabasePath);
            var ledger = WalletHistoryStore.ForMainWallets(paths.WalletDatabasePath) ?? throw new InvalidDataException();
            var wallets = new MainWalletViewModel(paths.WalletDatabasePath,monitor,reads);
            var direct = new DirectPaymentService(new MySqlMainWalletStore(paths.WalletDatabasePath),ledger,
                () => monitor.Connection(Chain.Tron), new ChainReader(http,reads,monitor.Connection),reads);
            var transfers = new WalletTransferHistoryViewModel(ledger,null,direct,Path.Combine(paths.DataDirectory,"disbursements.db"))
                { HistorySection = 1, RentalPaths = paths };
            var tabs = new TabControl { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(14) };
            var walletTab = new TabItem { Header = "主钱包", Content = new ScrollViewer { Content = new MainWalletPanel { DataContext = wallets } } };
            var historyTab = new TabItem { Header = "转账记录", Content = new WalletTransferHistoryView { DataContext = transfers } };
            tabs.Items.Add(historyTab); tabs.Items.Add(walletTab); tabs.SelectedIndex = 0;
            var window = new Window
            {
                Title = "澄镜 · 普通转账", Width = 1140, Height = 720, MinWidth = 680, MinHeight = 460,
                Background = new SolidColorBrush(Color.FromRgb(12,18,32)), Foreground = Brushes.White,
                FontFamily = new FontFamily("Microsoft YaHei UI"), WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Content = tabs, DataContext = new { WalletTransfers = transfers }
            };
            transfers.OpenHistory += () => tabs.SelectedItem = historyTab;
            window.Loaded += (_,_) => transfers.SetVisible(true);
            tabs.SelectionChanged += async (_,e) =>
            {
                if (!ReferenceEquals(e.OriginalSource,tabs)) return;
                transfers.SetVisible(tabs.SelectedItem == historyTab);
                if (tabs.SelectedItem == walletTab) await wallets.RefreshAsync();
            };
            bool closing = false, finished = false;
            window.Closing += async (_,e) =>
            {
                if (finished) return;
                e.Cancel = true;
                if (closing) return;
                closing = true; window.IsEnabled = false;
                try { await Task.WhenAll(transfers.ShutdownAsync(),wallets.ShutdownAsync()); }
                finally
                {
                    finished = true;
                    _ = window.Dispatcher.BeginInvoke(new Action(window.Close));
                }
            };
            app.MainWindow = window;
            app.ShutdownMode = ShutdownMode.OnMainWindowClose;
            return app.Run(window);
        }
        catch (Exception)
        {
            MessageBox.Show("未能打开主钱包转账。请选择含有 config 文件夹的澄镜程序目录，并使用原来保存 MySQL 配置的 Windows 账号。",
                "澄镜 · 普通转账",MessageBoxButton.OK,MessageBoxImage.Information);
            return 1;
        }
    }
}
