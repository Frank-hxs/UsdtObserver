using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public partial class DirectPaymentWindow : Window
{
    private readonly DirectPaymentService _service;
    private readonly ApplicationPaths _rentalPaths;
    private readonly Func<CancellationToken, Task<DirectPaymentLimits>>? _readLimits;
    private DirectPaymentLimits? _limits;
    private readonly CancellationTokenSource _lifetime;
    private MainWalletEntry? _owner;
    private DirectPayment? _draft;
    private CancellationTokenSource? _quote;
    private bool _sending, _closed;
    public bool HasRecord { get; private set; }
    public bool ShowHistory { get; private set; }

    public DirectPaymentWindow(DirectPaymentService service, CancellationToken stop, Func<CancellationToken, Task<DirectPaymentLimits>>? readLimits = null)
        : this(service, stop, readLimits, null) { }

    internal DirectPaymentWindow(DirectPaymentService service, CancellationToken stop, Func<CancellationToken, Task<DirectPaymentLimits>>? readLimits,
        ApplicationPaths? rentalPaths)
    {
        _service = service;
        _rentalPaths = rentalPaths ?? new ApplicationPaths(AppContext.BaseDirectory);
        _readLimits = readLimits;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        InitializeComponent();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        await ReadOwnerAsync();
    }

    private async Task ReadOwnerAsync()
    {
        _owner = null;
        Rental.IsEnabled = false;
        FromAddress.Clear();
        Continue.IsEnabled = false;
        try
        {
            if (_readLimits != null)
            {
                var policy = await _readLimits(_lifetime.Token);
                if (_closed) return;
                if (_limits == null) Fee.Text = UsdtAmount.SunText(policy.EnergyCapSun);
                ShowLimits(policy);
            }
            var preference = await _service.CurrentWalletAsync(_lifetime.Token);
            if (_closed) return;
            _owner = preference.Wallet;
            if (_owner == null)
            {
                WalletName.Text = preference.Selection == OutgoingWalletSelection.ChooseWallet ? "尚未指定付款钱包" : "暂无可转出的主钱包";
                Feedback.Text = "请在「主钱包」中导入或指定付款钱包。";
                return;
            }
            WalletName.Text = string.IsNullOrEmpty(_owner.Label) ? "默认转出主钱包" : _owner.Label;
            FromAddress.Text = _owner.Address;
            Rental.IsEnabled = _owner.HasPrivateKey && _owner.Chain == Chain.Tron;
            UpdateDraft();
            Recipient.Focus();
        }
        catch (Exception e) { if (!_closed) { WalletName.Text = "无法读取付款主钱包"; Feedback.Text = ErrorText(e); } }
    }

    private void InputsChanged(object sender, TextChangedEventArgs e)
    {
        if (_owner != null && !_sending && !_closed) UpdateDraft();
    }

    private void UpdateDraft()
    {
        _quote?.Cancel();
        _quote = null;
        _draft = null;
        Continue.IsEnabled = false;
        EnergyCost.Text = BandwidthCost.Text = "—";
        TotalCost.Text = "待估算";
        Feedback.Text = "";
        FeeStatus.Text = "填写完整收款地址和金额后自动估算。";
        if (_owner == null || string.IsNullOrWhiteSpace(Recipient.Text) || string.IsNullOrWhiteSpace(Amount.Text)) return;
        try
        {
            var payment = DirectPayment.Review(_owner.Address, Recipient.Text, Amount.Text, Fee.Text);
            _limits?.Validate(payment);
            _draft = payment;
        }
        catch (FormatException ex) { Feedback.Text = ex.Message; return; }
        FeeStatus.Text = "正在读取节点费率和付款钱包的可用资源…";
        _quote = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = QuoteAsync(_draft, _quote);
    }

    private async Task QuoteAsync(DirectPayment draft, CancellationTokenSource query, int delayMilliseconds = 400)
    {
        try
        {
            await Task.Delay(delayMilliseconds, query.Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(query.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(7));
            var fees = await _service.EstimateFeesAsync(draft, timeout.Token);
            if (query.IsCancellationRequested || _draft != draft || _closed) return;
            TotalCost.Text = fees.TotalTrx is { } total ? Trx(total) : "暂未能算出合计";
            EnergyCost.Text = DescribeFee(fees.EnergyTrx, fees.GrossEnergyTrx, fees.EnergyUsed, "能量");
            BandwidthCost.Text = DescribeFee(fees.BandwidthTrx, fees.GrossBandwidthTrx, fees.Bandwidth, "带宽");
            FeeStatus.Text = (fees.Notice.Length > 0 ? fees.Notice + " " : "") + "按付款方承担全部能量估算，合计包含带宽费。实际扣费以链上回执为准。";
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (_draft != draft || _closed) return;
            TotalCost.Text = "费用未知";
            EnergyCost.Text = BandwidthCost.Text = "未取得";
            FeeStatus.Text = (e is OperationCanceledException ? "费用查询超时。" : ErrorText(e)) + " 仍可确认提交，实际费用以链上回执为准。";
        }
        finally
        {
            if (_quote == query)
            {
                _quote = null;
                if (!_closed && !query.IsCancellationRequested && _draft == draft) Continue.IsEnabled = true;
            }
            query.Dispose();
        }
    }

    private static string Trx(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture) + " TRX";

    private async void RentalClick(object sender, RoutedEventArgs e)
    {
        if (_owner == null || _closed || _sending || HasRecord) return;
        var owner = _owner;
        var draft = _draft;
        var rental = new ManualEnergyRental(owner, draft, _service.CurrentWalletAsync, _service.EstimateFeesAsync, Tron4uApi.Live,
            new Tron4uCredential(_rentalPaths.ConfigurationDirectory), new RentalJournal(_rentalPaths.MonitoringDatabasePath, owner.Address));
        var dialog = new EnergyRentalWindow(rental, _lifetime.Token) { Owner = this };
        dialog.ShowDialog();
        if (_closed || _lifetime.IsCancellationRequested) return;
        try
        {
            var selected = (await _service.CurrentWalletAsync(_lifetime.Token)).Wallet;
            if (_closed || _sending || HasRecord) return;
            if (selected?.Id != owner.Id || selected.Address != owner.Address)
            {
                await ReadOwnerAsync();
                if (!_closed) Feedback.Text = "默认转出主钱包已更改，请核对付款地址。";
                return;
            }
            if (dialog.Waiting) Feedback.Text = "能量租赁仍待核对。可在「租赁能量」查看订单进度。";
            if (dialog.ResourcesChanged && draft != null && draft == _draft)
            {
                _quote?.Cancel();
                Continue.IsEnabled = false;
                FeeStatus.Text = "正在重新读取委托后的可用资源…";
                _quote = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                await QuoteAsync(draft, _quote, 5100);
            }
        }
        catch (Exception ex) { if (!_closed) Feedback.Text = ErrorText(ex); }
    }

    private void ShowLimits(DirectPaymentLimits limits)
    {
        _limits = limits;
        Policy.Text = $"单笔上限 {limits.SingleUsdt:0.######} USDT  ·  每日上限 {limits.DailyUsdt:0.######} USDT（UTC 日）";
        Policy.Visibility = Visibility.Visible;
    }

    private static string DescribeFee(decimal? cost, decimal? gross, long? units, string unit)
    {
        var value = cost.HasValue ? Trx(cost.Value) : gross.HasValue ? Trx(gross.Value) + "（未抵扣资源）" : "未取得";
        return units.HasValue ? $"{units.Value:N0} {unit}  ·  {value}" : value;
    }

    private async void ContinueClick(object sender, RoutedEventArgs e)
    {
        if (_sending || _closed) return;
        if (HasRecord) { ShowHistory = true; Close(); return; }
        if (_draft == null || _owner == null || _quote != null || _lifetime.IsCancellationRequested) return;
        _sending = true;
        Rental.IsEnabled = Inputs.IsEnabled = Continue.IsEnabled = CloseAction.IsEnabled = false;
        Feedback.Text = "正在提交，请稍候…";
        try
        {
            if (_readLimits != null) ShowLimits(await _readLimits(_lifetime.Token));
            var result = await _service.SubmitReviewedAsync(_draft, _lifetime.Token, _limits);
            if (_closed) return;
            HasRecord = true;
            Heading.Text = "转账提交结果";
            Hash.Text = result.Hash; Receipt.Visibility = Visibility.Visible;
            Feedback.Text = result.Message;
            CloseAction.Content = "关闭";
            Continue.Content = "查看转账记录";
        }
        catch (MainWalletException error) when (error.Code == "FundingWalletChanged")
        {
            App.LogActivity("手动转账 · 提交前停止 · 默认主钱包已更改");
            _draft = null;
            await ReadOwnerAsync();
            if (!_closed && _owner != null) Feedback.Text = "默认主钱包已变更，请核对上方的新付款地址再确认。";
        }
        catch (Exception ex)
        {
            App.LogActivity("手动转账 · 提交调用未完成 · " + OperationDiagnostics.DatabaseFailure(ex));
            if (!_closed) Feedback.Text = ErrorText(ex);
        }
        finally
        {
            _sending = false;
            if (!_closed)
            {
                CloseAction.IsEnabled = true;
                Inputs.IsEnabled = !HasRecord;
                Rental.IsEnabled = !HasRecord && _owner is { HasPrivateKey: true, Chain: Chain.Tron };
                Continue.IsEnabled = HasRecord || (_draft != null && _quote == null && !_lifetime.IsCancellationRequested);
            }
        }
    }

    internal static string ErrorText(Exception e) => e switch
    {
        MainWalletException { Code: "AlreadySubmitted" } => "已有相同的交易哈希，请查看转账记录。",
        MainWalletException { Code: "InvalidPrivateKey" } => "付款主钱包的签名密钥不可用。",
        MainWalletException { Code: "DailyLimitExceeded" } => "本笔金额加上今日已提交的金额超过每日上限，未提交转账。",
        MainWalletException { Code: "SpendingDayChanged" } => "已跨入新的限额统计日，请重新确认。",
        FormatException format => format.Message,
        MainWalletException { Code: "ReferenceBlockInvalid" } => "参考区块过旧或无效，请检查 TRON 节点和本机时间。",
        MainWalletException { Code: "PermissionDenied" } => "MySQL 账号缺少读取主钱包或写入转账记录的权限。",
        MainWalletException => "未能准备转账，请检查主钱包和 MySQL 连接。",
        SourceRequestException { QuotaExhausted: true } => "节点 API 额度已耗尽。",
        HttpRequestException or OperationCanceledException => "节点或数据库连接中断，请检查连接。",
        InvalidDataException => "节点或转账记录库返回的数据无效，请检查配置。",
        InvalidOperationException => "请检查 TRON 主网节点和转账记录库的配置。",
        _ => "未能完成操作，请检查节点和数据库。"
    };

    private void OnActionPress(object sender, System.Windows.Input.MouseButtonEventArgs e) { if (e.ClickCount > 1) e.Handled = true; }
    private void CloseClick(object sender, RoutedEventArgs e) { if (!_sending) Close(); }
    private void OnClosing(object? sender, CancelEventArgs e) { if (_sending && !_lifetime.IsCancellationRequested) e.Cancel = true; }
    private void OnClosed(object? sender, EventArgs e) { _closed = true; _lifetime.Cancel(); _lifetime.Dispose(); }
}
