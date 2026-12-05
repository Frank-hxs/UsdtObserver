using System.Windows;
namespace Observer.Desktop;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _vm;
    private readonly Tron4uCredential _tron4uCredential;
    private bool _shutdownComplete;
    private bool _shuttingDown;
    public MainWindow(ShellViewModel vm)
    {
        _tron4uCredential = new(vm.WalletTransfers.RentalPaths.ConfigurationDirectory);
        InitializeComponent(); DataContext = _vm = vm;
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

    private void Tron4uSettingsVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue)
            RefreshTron4uKeyStatus();
        else
        {
            Tron4uKeyInput.Clear();
            Tron4uKeyFeedback.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshTron4uKeyStatus() =>
        Tron4uKeyStatus.Text = _tron4uCredential.Saved ? "已保存 · 可输入新密钥更换" : "尚未配置";

    private void ReviewRentalOrdersClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var owner = OwnAddressLookup.Normalize(RentalReviewAddress.Text);
            var journal = new RentalJournal(_vm.WalletTransfers.RentalPaths.MonitoringDatabasePath, owner);
            var review = new RentalOrderReview(owner, Tron4uApi.Live, _tron4uCredential, journal);
            new EnergyRentalWindow(review, CancellationToken.None) { Owner = this }.ShowDialog();
        }
        catch (FormatException)
        {
            Tron4uKeyFeedback.Text = "请填写此次租赁的完整 TRON 能量接收地址。";
            Tron4uKeyFeedback.Visibility = Visibility.Visible;
            RentalReviewAddress.Focus();
        }
    }

    private void Tron4uPasswordChanged(object sender, RoutedEventArgs e)
    {
        using var input = Tron4uKeyInput.SecurePassword;
        SaveTron4uKey.IsEnabled = input.Length > 0;
        Tron4uKeyFeedback.Visibility = Visibility.Collapsed;
    }

    private void SaveTron4uKeyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _tron4uCredential.Save(Tron4uKeyInput.Password);
            Tron4uKeyInput.Clear();
            RefreshTron4uKeyStatus();
            Tron4uKeyFeedback.Text = "密钥已保存，普通转账立即生效。";
        }
        catch (RentalIssue error) { Tron4uKeyFeedback.Text = error.Message; }
        catch (Exception error)
        {
            App.Log(error);
            Tron4uKeyFeedback.Text = "密钥保存失败，请检查当前 Windows 用户对程序 config 目录的写入权限。";
        }
        Tron4uKeyFeedback.Visibility = Visibility.Visible;
    }
}
