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
    private readonly CatFeeDirectRental _rental;
    private readonly Func<CancellationToken, Task<DirectPaymentLimits>>? _readLimits;
    private DirectPaymentLimits? _limits;
    private readonly CancellationTokenSource _lifetime;
    private MainWalletEntry? _owner;
    private DirectPayment? _draft;
    private CatFeeQuote? _rentalQuote;
    private CancellationTokenSource? _quote;
    private bool _sending, _closed, _ready;
    public bool HasRecord { get; private set; }
    public bool ShowHistory { get; private set; }

    public DirectPaymentWindow(DirectPaymentService service, CancellationToken stop, Func<CancellationToken, Task<DirectPaymentLimits>>? readLimits = null)
        : this(service, stop, readLimits, null) { }

    internal DirectPaymentWindow(DirectPaymentService service, CancellationToken stop, Func<CancellationToken, Task<DirectPaymentLimits>>? readLimits,
        ApplicationPaths? rentalPaths)
    {
        _service = service;
        _rental = new(rentalPaths ?? new ApplicationPaths(AppContext.BaseDirectory), CatFeeApi.Live, service.ActivityLog);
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
        ResetQuote();
        if (_owner == null || string.IsNullOrWhiteSpace(Recipient.Text) || string.IsNullOrWhiteSpace(Amount.Text)) return;
        try
        {
            var payment = DirectPayment.Review(_owner.Address, Recipient.Text, Amount.Text, Fee.Text);
            _limits?.Validate(payment);
            _draft = payment;
        }
        catch (FormatException ex) { Feedback.Text = ex.Message; return; }
        StartQuote(_draft, 400);
    }

    private void ResetQuote()
    {
        _ready = false;
        _rentalQuote = null;
        RecipientVerified.IsChecked = false;
        Continue.IsEnabled = false;
        EnergyCost.Text = BandwidthCost.Text = "—";
        TotalCost.Text = "待估算";
        Balances.Text = RentalCost.Text = "";
        Feedback.Text = "";
        FeeStatus.Text = "填写完整收款地址和金额后自动估算。";
    }

    private void StartQuote(DirectPayment payment, int delayMilliseconds)
    {
        FeeStatus.Text = "正在核对主钱包余额、资源和预计链上费用…";
        _quote = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _ = QuoteAsync(payment, _quote, delayMilliseconds);
    }

    private async Task QuoteAsync(DirectPayment draft, CancellationTokenSource query, int delayMilliseconds)
    {
        try
        {
            await Task.Delay(delayMilliseconds, query.Token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(query.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(18));
            var funding = await _service.ReadFundingAsync(draft, timeout.Token);
            if (query.IsCancellationRequested || _draft != draft || _closed) return;
            var fees = funding.Fees;
            TotalCost.Text = fees.TotalTrx is { } total ? Trx(total) : "暂未能算出合计";
            EnergyCost.Text = DescribeFee(fees.EnergyTrx, fees.GrossEnergyTrx, fees.EnergyUsed, "能量");
            BandwidthCost.Text = DescribeFee(fees.BandwidthTrx, fees.GrossBandwidthTrx, fees.Bandwidth, "带宽");
            Balances.Text = $"主钱包余额　{UsdtAmount.SunText(funding.UsdtSun)} USDT　·　{UsdtAmount.SunText(funding.TrxSun)} TRX";
            FeeStatus.Text = "链上实付以回执为准。";
            var hold = funding.HoldReason(draft);
            if (hold.Length > 0) { Feedback.Text = hold; return; }
            if (funding.EnergyToRent > 0)
            {
                var quote = await _rental.QuoteAsync(funding.EnergyToRent, timeout.Token);
                if (query.IsCancellationRequested || _draft != draft || _closed) return;
                _rentalQuote = quote;
                TotalCost.Text = fees.BandwidthTrx is { } bandwidth ? Trx(bandwidth) : "费用未知";
                EnergyCost.Text = $"{fees.EnergyUsed:N0} 能量 · 预计由现有能量和租赁覆盖";
                // 能量与带宽同时不足时，带宽会改由无感节点承担，这里要如实写明付钱的人。
                var walletPaysBandwidth = fees.BandwidthTrx is { } bandwidthFee2 && funding.TrxSun / 1_000_000m >= bandwidthFee2;
                RentalCost.Text = $"CatFee 预计租金　{UsdtAmount.SunText(quote.PriceSun)} TRX · {quote.Energy:N0} 能量\n" +
                    (walletPaysBandwidth
                        ? "从 CatFee 平台账户扣费，主钱包承担链上带宽费。平台市价不锁定，复查报价上涨时会要求重新确认。"
                        : "从 CatFee 平台账户扣费；主钱包 TRX 不足以付带宽费，广播将走 CatFee 无感节点、带宽费同样由平台承担（以广播时实际资源为准）。");
            }
            // 与广播同一套带宽规则：带宽费为 0 表示单源带宽已覆盖；null 表示资源未核实，不提前承诺由谁付。
            else RentalCost.Text = fees.BandwidthTrx is null
                ? "带宽资源尚未核实，广播时按实际带宽/余额决定是否改走 CatFee 无感节点。"
                : fees.BandwidthTrx <= 0
                    ? "主钱包带宽足够，本笔不产生带宽费。"
                    : funding.TrxSun / 1_000_000m >= fees.BandwidthTrx.Value
                        ? $"主钱包将直接支付带宽费约 {fees.BandwidthTrx:0.######} TRX。"
                        : DirectPaymentService.SeamlessEndpoint != null
                            ? "主钱包带宽与 TRX 不足：广播将改走 CatFee 无感节点，带宽费由平台承担（以广播时实际资源为准）。"
                            : "主钱包 TRX 不足以覆盖带宽费，会在广播前被拦截。";
            _ready = true;
        }
        catch (OperationCanceledException) when (query.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (_quote != query || _draft != draft || _closed) return;
            Feedback.Text = e is OperationCanceledException ? "费用或余额查询超时，请重新估算。" : ErrorText(e);
        }
        finally
        {
            if (_quote == query)
            {
                _quote = null;
                if (!_closed) UpdateContinue();
            }
            query.Dispose();
        }
    }

    private static string Trx(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture) + " TRX";

    private void OnRecipientVerified(object sender, RoutedEventArgs e) => UpdateContinue();

    private void UpdateContinue()
    {
        Continue.IsEnabled = !_sending && (HasRecord || (_ready && _draft != null && _quote == null &&
            RecipientVerified.IsChecked == true && !_lifetime.IsCancellationRequested));
    }

    private void RequoteClick(object sender, RoutedEventArgs e)
    {
        if (_draft is not { } payment || _closed || _sending || HasRecord) return;
        _quote?.Cancel();
        ResetQuote();
        StartQuote(payment, 0);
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
        if (!_ready || _draft is not { } payment || _owner == null || _quote != null ||
            RecipientVerified.IsChecked != true || _lifetime.IsCancellationRequested) return;
        _sending = true;
        Inputs.IsEnabled = Requote.IsEnabled = Continue.IsEnabled = CloseAction.IsEnabled = false;
        Feedback.Text = "正在复查费用和钱包余额…";
        CatFeeOrder? order = null;
        try
        {
            var token = _lifetime.Token;
            if (_readLimits != null) ShowLimits(await _readLimits(token));
            var funding = await _service.ReadFundingAsync(payment, token, fresh: true);
            var hold = funding.HoldReason(payment);
            if (hold.Length > 0) throw new RentalIssue(hold);
            if (funding.EnergyToRent > 0)
            {
                if (_rentalQuote is not { } approved || funding.EnergyToRent > approved.Energy)
                    throw new CatFeeQuoteChanged("主钱包资源已变化，请核对最新的租赁报价。");
                await _service.CheckRentalPaymentAsync(payment, _limits, token);
                Feedback.Text = "正在确认 CatFee 租赁订单及链上委托…";
                order = await _rental.RentAsync(payment, Math.Max(65_000, (int)funding.EnergyToRent), approved, token);
                funding = await _service.ReadFundingAsync(payment, token, fresh: true);
                hold = funding.HoldReason(payment);
                if (hold.Length > 0 || funding.Fees.EnergyTrx is not 0m)
                    throw new RentalIssue(hold.Length > 0 ? hold : "节点尚未读到足够的可用能量，请稍后刷新费用。");
            }
            else if (_rentalQuote != null && funding.Fees.EnergyTrx > 0)
                throw new CatFeeQuoteChanged("钱包资源已变化，请核对直接支付的预计链上费用。");
            Feedback.Text = "正在提交这笔 USDT 转账…";
            var rentNote = order?.PaidSun is { } paidSun
                ? $"CatFee 租金实付 {UsdtAmount.SunText(paidSun)} TRX（订单 {order.Id}）" : "";
            var result = await _service.SubmitReviewedAsync(payment, token, _limits, rentNote);
            if (_closed) return;
            HasRecord = true;
            Heading.Text = "转账提交结果";
            Hash.Text = result.Hash; Receipt.Visibility = Visibility.Visible;
            Feedback.Text = result.Message + CatFeeReceipt(order);
            CloseAction.Content = "关闭";
            Continue.Content = "查看转账记录";
        }
        catch (MainWalletException error) when (error.Code == "FundingWalletChanged")
        {
            _service.ActivityLog?.Invoke("手动转账 · 提交前停止 · 默认主钱包已更改");
            _draft = null;
            await ReadOwnerAsync();
            if (!_closed && _owner != null) Feedback.Text = "默认主钱包已变更，请核对上方的新付款地址再确认。" + CatFeeReceipt(order);
        }
        catch (CatFeeQuoteChanged error)
        {
            if (_closed) return;
            ResetQuote();
            StartQuote(payment, 0);
            Feedback.Text = error.Message;
        }
        catch (Exception ex)
        {
            _service.ActivityLog?.Invoke("手动转账 · 提交调用未完成 · " + OperationDiagnostics.DatabaseFailure(ex));
            if (!_closed) Feedback.Text = ErrorText(ex) + CatFeeReceipt(order);
        }
        finally
        {
            _sending = false;
            if (!_closed)
            {
                CloseAction.IsEnabled = true;
                Inputs.IsEnabled = Requote.IsEnabled = !HasRecord;
                UpdateContinue();
            }
        }
    }

    private static string CatFeeReceipt(CatFeeOrder? order) => order?.PaidSun is { } paid
        ? $" CatFee 订单 {order.Id} · 实付 {UsdtAmount.SunText(paid)} TRX。" : "";

    internal static string ErrorText(Exception e) => e switch
    {
        MainWalletException { Code: "AlreadySubmitted" } => "已有相同的交易哈希，请查看转账记录。",
        MainWalletException { Code: "InvalidPrivateKey" } => "付款主钱包的签名密钥不可用。",
        MainWalletException { Code: "DailyLimitExceeded" } => "本笔金额加上今日已提交的金额超过每日上限，未提交转账。",
        MainWalletException { Code: "SpendingDayChanged" } => "已跨入新的限额统计日，请重新确认。",
        RentalIssue rental => rental.Message,
        CatFeeRejected rejected => rejected.Message,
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
