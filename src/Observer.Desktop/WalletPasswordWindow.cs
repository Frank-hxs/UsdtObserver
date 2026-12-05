using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Observer.Desktop;

public sealed class WalletPasswordWindow : Window, IDisposable
{
    private readonly PasswordBox _password = new() { MaxLength = 256, MinHeight = 36 };
    private readonly PasswordBox _confirmation = new() { MaxLength = 256, MinHeight = 36 };
    private readonly TextBlock _error = new() { Foreground = Brushes.Salmon, TextWrapping = TextWrapping.Wrap };
    private byte[]? _acceptedPassword;

    public WalletPasswordWindow(bool creating)
    {
        Title = creating ? "创建钱包库密码" : "解锁钱包库";
        Width = 520; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(20, 30, 48)); Foreground = Brushes.White;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = Title, FontSize = 22, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(new TextBlock
        {
            Text = "私钥将加密保存到独立钱包库。密码不会保存，遗失后无法恢复。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16)
        });
        panel.Children.Add(new TextBlock { Text = "钱包库密码（至少 12 个字符）", Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(_password);
        if (creating)
        {
            panel.Children.Add(new TextBlock { Text = "再次输入密码", Margin = new Thickness(0, 14, 0, 6) });
            panel.Children.Add(_confirmation);
        }
        _error.Margin = new Thickness(0, 10, 0, 0); panel.Children.Add(_error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        var accept = new Button { Content = creating ? "创建并开始" : "解锁并开始", IsDefault = true, Margin = new Thickness(0, 0, 10, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true };
        accept.Click += (_, _) => Accept(creating); buttons.Children.Add(accept); buttons.Children.Add(cancel);
        panel.Children.Add(buttons); Content = panel;
        Loaded += (_, _) => _password.Focus();
        Closed += (_, _) =>
        {
            _password.Clear(); _confirmation.Clear();
            if (DialogResult != true && _acceptedPassword != null)
            { CryptographicOperations.ZeroMemory(_acceptedPassword); _acceptedPassword = null; }
        };
    }

    public byte[] TakePassword()
    {
        var result = _acceptedPassword ?? throw new InvalidOperationException("没有已确认的钱包库密码");
        _acceptedPassword = null; return result;
    }

    public void Dispose()
    {
        _password.Clear(); _confirmation.Clear();
        if (_acceptedPassword != null) { CryptographicOperations.ZeroMemory(_acceptedPassword); _acceptedPassword = null; }
    }

    private void Accept(bool creating)
    {
        byte[]? password = null; byte[]? confirmation = null;
        try
        {
            using var protectedPassword = _password.SecurePassword;
            if (protectedPassword.Length < 12) { _error.Text = "请使用至少 12 个字符的密码。"; return; }
            password = ReadPassword(_password);
            if (password.Length > 1024) { _error.Text = "密码过长。"; return; }
            if (creating)
            {
                confirmation = ReadPassword(_confirmation);
                if (!CryptographicOperations.FixedTimeEquals(password, confirmation))
                { _error.Text = "两次输入的密码不一致。"; return; }
            }
            _acceptedPassword = password; password = null; DialogResult = true;
        }
        finally
        {
            if (password != null) CryptographicOperations.ZeroMemory(password);
            if (confirmation != null) CryptographicOperations.ZeroMemory(confirmation);
        }
    }

    private static byte[] ReadPassword(PasswordBox box)
    {
        using var secured = box.SecurePassword;
        var pointer = Marshal.SecureStringToGlobalAllocUnicode(secured);
        var characters = new char[secured.Length];
        try
        {
            Marshal.Copy(pointer, characters, 0, characters.Length);
            return Encoding.UTF8.GetBytes(characters);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(characters.AsSpan()));
            Marshal.ZeroFreeGlobalAllocUnicode(pointer);
        }
    }
}
