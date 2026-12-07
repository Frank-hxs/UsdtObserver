using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Observer.Core;

namespace Observer.Desktop;

public partial class CatFeeSettingsPanel : UserControl
{
    private readonly CatFeeCredential _account;
    private readonly CatFeeNodeCredential _node;
    private readonly CatFeeApi _api;
    private bool _loadedSettings;
    internal event Action? AccountSaved;
    internal event Action<CatFeeAccountBalance>? SavedAccountVerified;

    internal CatFeeSettingsPanel(string directory, CatFeeApi api)
    {
        _account = new(directory);
        _node = new(directory);
        _api = api;
        InitializeComponent();
        IsVisibleChanged += (_, e) => { if ((bool)e.NewValue && !_loadedSettings) LoadSettings(); };
    }

    private void LoadSettings()
    {
        AccountStatus.Text = NodeStatus.Text = "尚未配置";
        try
        {
            if (_account.Saved)
            {
                var account = _account.ReadSaved();
                CatFeeKeyInput.Password = account.Key;
                CatFeeSecretInput.Password = account.Secret;
                EnableRental.IsChecked = account.Enabled;
                AccountStatus.Text = SavedStatus(account.Enabled);
            }
        }
        catch (Exception ex) { AccountStatus.Text = "读取失败"; AccountFeedback.Text = ErrorText(ex); }
        try
        {
            if (_node.Saved)
            {
                var node = _node.Read();
                CatFeeNodeUrlInput.Text = node.Url;
                CatFeeNodeKeyInput.Password = node.Key;
                EnableNode.IsChecked = node.Enabled;
                NodeStatus.Text = SavedStatus(node.Enabled);
            }
        }
        catch (Exception ex) { NodeStatus.Text = "读取失败"; NodeFeedback.Text = ErrorText(ex); }
        _loadedSettings = true;
    }

    private static string SavedStatus(bool enabled) => enabled ? "已保存 · 已启用" : "已保存 · 已停用";
    private void AccountEdited(object sender, RoutedEventArgs e)
    {
        if (!_loadedSettings) return;
        AccountStatus.Text = "有未保存的修改";
        AccountFeedback.Text = "";
    }
    private void NodeEdited(object sender, RoutedEventArgs e)
    {
        if (!_loadedSettings) return;
        NodeStatus.Text = "有未保存的修改";
        NodeFeedback.Text = "";
    }

    private CatFeeCredentials AccountInput() =>
        CatFeeCredentials.Review(CatFeeKeyInput.Password, CatFeeSecretInput.Password, EnableRental.IsChecked == true);
    private CatFeeNodeSettings NodeInput()
    {
        var node = CatFeeNodeSettings.Review(CatFeeNodeUrlInput.Text, CatFeeNodeKeyInput.Password, EnableNode.IsChecked == true);
        if (node.Url.Length == 0) throw new RentalIssue("请填写无感节点域名。");
        return node;
    }

    private void SaveAccountClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var account = AccountInput();
            _account.Save(account);
            CatFeeKeyInput.Password = account.Key;
            CatFeeSecretInput.Password = account.Secret;
            AccountStatus.Text = SavedStatus(account.Enabled);
            AccountFeedback.Text = account.Enabled ? "账户设置已生效。" : "能量租赁已停用，密钥已保留。";
            AccountSaved?.Invoke();
        }
        catch (Exception ex) { AccountFeedback.Text = ErrorText(ex); }
    }

    private void SaveNodeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var node = NodeInput();
            _node.Save(node);
            node.Apply();
            CatFeeNodeUrlInput.Text = node.Url;
            CatFeeNodeKeyInput.Password = node.Key;
            NodeStatus.Text = SavedStatus(node.Enabled);
            NodeFeedback.Text = node.Enabled ? "节点设置已生效。" : "无感节点已停用，域名和密钥已保留。";
        }
        catch (Exception ex) { NodeFeedback.Text = ErrorText(ex); }
    }

    private void ClearNodeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _node.Clear();
            new CatFeeNodeSettings("", "", false).Apply();
            CatFeeNodeUrlInput.Clear();
            CatFeeNodeKeyInput.Clear();
            EnableNode.IsChecked = true;
            NodeStatus.Text = "尚未配置";
            NodeFeedback.Text = "节点配置已清除。";
        }
        catch (Exception ex) { NodeFeedback.Text = ErrorText(ex); }
    }

    private async void TestClick(object sender, RoutedEventArgs e)
    {
        bool testAccount = ReferenceEquals(sender, TestAccount);
        var editor = testAccount ? AccountEditor : NodeEditor;
        var feedback = testAccount ? AccountFeedback : NodeFeedback;
        if (!editor.IsEnabled) return;
        editor.IsEnabled = false;
        feedback.Text = testAccount ? "正在查询账户余额…" : "正在读取节点区块头…";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        RoutedEventHandler cancel = (_, _) => timeout.Cancel();
        Unloaded += cancel;
        try
        {
            if (testAccount)
            {
                var input = AccountInput();
                var balance = await _api.ReadAccountBalanceAsync(input, timeout.Token);
                feedback.Text = $"账户测试通过 · {UsdtAmount.SunText(balance.TrxSun)} TRX" +
                    (balance.UsdtSun is { } usdt ? $" · {UsdtAmount.SunText(usdt)} USDT" : " · USDT 余额未返回");
                if (_account.Saved && _account.ReadSaved() is { } saved && saved.Key == input.Key && saved.Secret == input.Secret)
                    SavedAccountVerified?.Invoke(balance);
            }
            else
            {
                var height = await _api.ReadNodeHeightAsync(NodeInput(), timeout.Token);
                feedback.Text = $"节点只读连接通过 · 最新区块 {height:N0}。";
            }
        }
        catch (Exception ex) { feedback.Text = ErrorText(ex); }
        finally { Unloaded -= cancel; editor.IsEnabled = true; }
    }

    private static string ErrorText(Exception ex) => ex switch
    {
        RentalIssue or CatFeeRejected => ex.Message,
        OperationCanceledException => "测试超时或已取消。",
        HttpRequestException => "连接失败，请检查网络后重试。",
        JsonException => "服务返回了无效的响应。",
        IOException or UnauthorizedAccessException => "配置读写失败，请检查程序 config 目录权限。",
        _ => "操作失败，请检查设置后重试。"
    };
}
