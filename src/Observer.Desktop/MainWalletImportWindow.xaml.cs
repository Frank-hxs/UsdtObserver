using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public partial class MainWalletImportWindow : Window
{
    private readonly MainWalletViewModel _wallets;
    private bool _saving, _closeRequested, _closed;

    public MainWalletImportWindow(MainWalletViewModel wallets)
    {
        _wallets = wallets;
        InitializeComponent();
        Loaded += (_, _) => MainWalletKeyInput.Focus();
    }

    public bool ImportSucceeded { get; private set; }
    public string PreviewAddress => MainWalletAddressPreview.Text;

    private void PrivateKey_Changed(object sender, RoutedEventArgs e)
    {
        if (MainWalletAddressPreview == null || SaveMainWalletButton == null) return;
        MainWalletAddressPreview.Text = "";
        SaveMainWalletButton.IsEnabled = false;
        if (_saving) return;
        byte[]? key = null;
        try
        {
            key = ReadPrivateKey(MainWalletKeyInput);
            MainWalletAddressPreview.Text = TronWalletGenerator.DeriveAddress(key);
            MainWalletImportStatus.Text = "请核对公开地址后保存";
            SaveMainWalletButton.IsEnabled = _wallets.CanImport;
        }
        catch (Exception)
        {
            using var password = MainWalletKeyInput.SecurePassword;
            MainWalletImportStatus.Text = password.Length == 0 ? "" : "请输入有效的 64 位十六进制 TRON 私钥，可带 0x 前缀";
        }
        finally { if (key != null) CryptographicOperations.ZeroMemory(key); }
    }

    private void ImportQrFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择二维码私钥图片",
            Filter = "二维码图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif|全部文件|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        var decoded = QrKeyDecoder.TryDecodeFile(dialog.FileName);
        ApplyDecodedKey(decoded, "图片");
    }

    private void ImportQrClipboard_Click(object sender, RoutedEventArgs e) =>
        ApplyDecodedKey(QrKeyDecoder.TryDecodeClipboard(), "剪贴板");

    /// <summary>识别成功后只写入密码框（立即转为 SecureString），再走统一的地址预览校验。</summary>
    private void ApplyDecodedKey(string? decoded, string source)
    {
        if (MainWalletImportStatus == null) return;
        var normalized = QrKeyDecoder.NormalizePrivateKeyText(decoded);
        if (normalized == null)
        {
            MainWalletImportStatus.Text = string.IsNullOrWhiteSpace(decoded)
                ? $"未能从{source}中识别出二维码，请确认图片清晰完整"
                : $"二维码内容不是有效的 TRON 私钥（识别到 {decoded!.Trim().Length} 个字符，需要 64 位十六进制）";
            return;
        }
        MainWalletKeyInput.Clear();
        MainWalletKeyInput.Password = normalized;
        MainWalletImportStatus.Text = $"已从{source}识别私钥，请核对下方公开地址后保存";
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync();

    public async Task<bool> SaveAsync()
    {
        if (_saving || !_wallets.CanImport) return false;
        byte[]? key = null;
        try
        {
            key = ReadPrivateKey(MainWalletKeyInput);
            var address = TronWalletGenerator.DeriveAddress(key);
            _saving = true;
            MainWalletLabelInput.IsEnabled = false; MainWalletKeyInput.IsEnabled = false;
            SaveMainWalletButton.IsEnabled = false;
            MainWalletKeyInput.Clear();
            MainWalletAddressPreview.Text = address;
            MainWalletImportStatus.Text = "正在保存主钱包…";
            CancelMainWalletButton.Content = "停止并关闭";
            var saved = await _wallets.ImportPrivateKeyAsync(MainWalletLabelInput.Text, key);
            MainWalletImportStatus.Text = _wallets.Status;
            ImportSucceeded = saved;
            if (saved)
            {
                _saving = false;
                Close();
            }
            return saved;
        }
        catch (Exception exception)
        {
            MainWalletImportStatus.Text = exception is ArgumentException
                ? "私钥无效，请填写有效的 64 位十六进制 TRON 私钥"
                : MainWalletViewModel.DescribeFailure(exception);
            return false;
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
            _saving = false;
            MainWalletLabelInput.IsEnabled = true; MainWalletKeyInput.IsEnabled = true;
            CancelMainWalletButton.Content = "取消";
            if (_closeRequested && !_closed) Close();
        }
    }

    private static byte[] ReadPrivateKey(PasswordBox box)
    {
        using var secured = box.SecurePassword;
        var pointer = Marshal.SecureStringToGlobalAllocUnicode(secured);
        byte[]? key = null;
        try
        {
            var start = 0; var end = secured.Length;
            char At(int index) => (char)Marshal.ReadInt16(pointer, index * 2);
            while (start < end && char.IsWhiteSpace(At(start))) start++;
            while (end > start && char.IsWhiteSpace(At(end - 1))) end--;
            if (end - start == 66 && At(start) == '0' && At(start + 1) is 'x' or 'X') start += 2;
            if (end - start != 64) throw new ArgumentException("Invalid private-key format.");
            key = new byte[32];
            for (var index = 0; index < key.Length; index++)
            {
                var high = Hex(At(start + index * 2)); var low = Hex(At(start + index * 2 + 1));
                if (high < 0 || low < 0) throw new ArgumentException("Invalid private-key format.");
                key[index] = (byte)((high << 4) | low);
            }
            var result = key; key = null; return result;
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
            Marshal.ZeroFreeGlobalAllocUnicode(pointer);
        }
    }

    private static int Hex(char value) => value switch
    {
        >= '0' and <= '9' => value - '0', >= 'a' and <= 'f' => value - 'a' + 10,
        >= 'A' and <= 'F' => value - 'A' + 10, _ => -1
    };

    private async void Cancel_Click(object sender, RoutedEventArgs e) => await RequestCloseAsync();
    private async Task RequestCloseAsync()
    {
        _closeRequested = true;
        MainWalletKeyInput.Clear();
        if (_saving)
        {
            MainWalletImportStatus.Text = "正在停止，等待当前保存操作结束…";
            await _wallets.StopAsync();
        }
        if (!_saving && !_closed) Close();
    }

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true; await RequestCloseAsync();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_saving) return;
        e.Cancel = true; await RequestCloseAsync();
    }

    private void Window_Closed(object? sender, EventArgs e) { _closed = true; MainWalletKeyInput.Clear(); }
}
