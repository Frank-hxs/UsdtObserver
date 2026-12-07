using System.Windows;
namespace Observer.Desktop;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _vm;
    private bool _shutdownComplete;
    private bool _shuttingDown;
    public MainWindow(ShellViewModel vm)
    {
        InitializeComponent(); DataContext = _vm = vm;
        var settings = new CatFeeSettingsPanel(vm.WalletTransfers.RentalPaths.ConfigurationDirectory, CatFeeApi.Live);
        settings.AccountSaved += () => _ = vm.MainWallets.ReloadCatFeeAccountAsync();
        settings.SavedAccountVerified += vm.MainWallets.ShowValidatedCatFeeBalance;
        CatFeeSettingsHost.Child = settings;
        Closing += async (_, e) =>
        {
            if (_shutdownComplete) return;
            e.Cancel = true;
            if (_shuttingDown) return;
            _shuttingDown = true;
            var normalTitle = Title;
            Title = normalTitle + " · 正在关闭";
            var body = (UIElement)Content;
            body.IsEnabled = false;
            try
            {
                await _vm.ShutdownAsync();
                _shutdownComplete = true;
                // Even an already-stopped engine can finish synchronously. Close only after this Closing event returns.
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(Close));
            }
            catch (Exception ex)
            {
                App.Log(ex); _shuttingDown = false; body.IsEnabled = true; Title = normalTitle;
                MessageBox.Show(this, "后台停止尚未完成，请稍后再关闭；已提交数据保留。", "澄镜", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        };
    }

}
