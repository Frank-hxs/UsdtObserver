using System.ComponentModel;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using MySqlConnector;

namespace Observer.Desktop;

internal partial class EnergyRentalWindow : Window
{
    private readonly RentalOrderReview _orders;
    private readonly ManualEnergyRental? _rental;
    private readonly CancellationTokenSource _lifetime;
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(5) };
    private RentalJournal.Snapshot? _state;
    private EnergyQuote? _quote;
    private bool _busy, _buying, _closed, _readFailed;
    private int _polls;
    internal bool ResourcesChanged { get; private set; }
    internal bool Waiting => _state?.Attempt?.Unresolved == true;

    internal EnergyRentalWindow(RentalOrderReview orders, CancellationToken token)
    {
        _orders = orders;
        _rental = orders as ManualEnergyRental;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        InitializeComponent();
        Payer.Text = orders.Owner;
        if (_rental == null)
        {
            Title = RentalHeading.Text = "核对 TRON4U 租赁订单";
            Purchase.Visibility = QuoteHeading.Visibility = QuoteDetails.Visibility = KeySection.Visibility = Visibility.Collapsed;
            Back.Content = "关闭";
        }
        else
        {
            Usage.Text = _rental.HasDraft ? "获取报价可查看本笔需要的能量和主钱包现有能量。" : "请在普通转账窗口填写收款地址和金额后获取报价。";
            KeySection.IsExpanded = !orders.Credential.Saved;
        }
        _poll.Tick += Poll;
        Draw();
    }

    private static string Price(decimal n) => n.ToString("0.############################", CultureInfo.InvariantCulture) + " TRX";
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height);
        await RunAsync(async ct => { _state = await _orders.ReadAsync(ct); StartPoll(); });
    }

    private void Draw()
    {
        var a = _state?.Attempt;
        var q = _quote;
        Order.Text = a == null ? (_state == null ? (_readFailed ? "未能读取记录" : "正在读取记录…") : "这个地址尚无租赁记录") :
            $"{a.StatusText}　{Price(a.Price)}　{a.Energy:N0} 能量\n{a.Started.LocalDateTime:yyyy-MM-dd HH:mm:ss}" +
            (a.OrderId.Length > 0 ? "\n订单号　" + a.OrderId : "") +
            (a.Expires is { } until ? $"\n到期　{until.LocalDateTime:yyyy-MM-dd HH:mm:ss}" : "") +
            (a.TxId.Length > 0 ? "\n委托哈希　" + a.TxId : "");
        KeySection.Header = _orders.Credential.Saved ? "平台密钥已保存 · 更换" : "配置 TRON4U 平台密钥";
        Purchase.IsEnabled = _rental != null && !_busy && _state != null && q is { Lots: > 0, InStock: true } && _orders.Credential.Saved &&
            !ManualEnergyRental.Locked(a, q.PaymentId);
        Purchase.Content = q is { Lots: > 0 } ? "确认租赁 · " + Price(q.Total) : "确认租赁";
        GetQuote.IsEnabled = !_busy && _rental?.HasDraft == true;
        Check.IsEnabled = SaveKey.IsEnabled = LinkOrder.IsEnabled = Release.IsEnabled = !_busy;
        Back.IsEnabled = !_buying;
        if (a == null || a.OrderId.Length > 0 || !a.Unresolved) Recovery.Visibility = Visibility.Collapsed;
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_busy || _closed) return;
        _busy = true; Notice.Text = ""; Draw();
        try { await action(_lifetime.Token); }
        catch (Exception e) when (!_closed)
        {
            Notice.Text = e switch
            {
                RentalIssue or RentalRejected => e.Message,
                MySqlException => "租赁记录库连接失败，请检查 MySQL 设置后核对订单。",
                HttpRequestException or OperationCanceledException => "请求超时或网络中断，请重新查询。",
                _ => "未能读取有效的订单、报价或本地配置。请检查后刷新。"
            };
            try { _state = await _orders.ReadAsync(_lifetime.Token); } catch { _state = null; _readFailed = true; }
        }
        catch (Exception) when (_closed) { }
        finally { _busy = false; if (!_closed) Draw(); }
    }

    private async void QuoteClick(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_rental == null) return;
        _quote = null; Cost.Text = Bandwidth.Text = ""; Usage.Text = "等候本笔有效报价";
        _state = await _rental.ReadAsync(ct);
        var q = await _rental.QuoteAsync(ct);
        _quote = q;
        Usage.Text = $"预计用量 {q.Required:N0}　可用 {q.Available:N0}　缺口 {q.Missing:N0}";
        Cost.Text = q.Lots == 0 ? "现有能量足够，租金 0 TRX" : !q.InStock ? "当前库存不足，请稍后刷新" :
            $"{q.Lots} 份 × {Price(q.LotPrice)}　共 {q.Energy:N0} 能量\nTRON4U 账户预计扣款　{Price(q.Total)}";
        Bandwidth.Text = q.BandwidthFee is { } fee ? "本笔链上带宽费另计，预计 " + Price(fee) : "本笔链上带宽费另计，节点暂未给出估算。";
        if (ManualEnergyRental.Locked(_state.Attempt, q.PaymentId)) Notice.Text = "本笔或本钱包已有租赁记录，可在下方核对。";
    });

    private async void SaveClick(object sender, RoutedEventArgs e) => await RunAsync(ct =>
    {
        if (_rental == null) return Task.CompletedTask;
        _orders.Credential.Save(Secret.Password); Secret.Clear(); KeySection.IsExpanded = false;
        Notice.Text = "已保存 TRON4U API Key。"; return Task.CompletedTask;
    });

    private async void BuyClick(object sender, RoutedEventArgs e)
    {
        if (_rental == null || _busy || _quote is not { } q || _state is not { } shown || !Purchase.IsEnabled) return;
        if (MessageBox.Show(this, $"TRON4U 平台账户将支付 {Price(q.Total)}，为以下付款主钱包租用 {q.Energy:N0} 能量。\n\n{_rental.Owner}\n\n确认现在下单？",
            "确认支付能量租金", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _buying = true;
        try
        {
            await RunAsync(async ct =>
            {
                _quote = null;
                _state = await _rental.PurchaseAsync(q, shown, ct);
                Notice.Text = "平台已接单，正在查询委托状态。"; StartPoll();
            });
        }
        finally { _buying = false; if (!_closed) Draw(); }
    }

    private void StartPoll()
    {
        if (_state?.Attempt is { Status: RentalStatus.Pending, OrderId.Length: > 0 })
        { _polls = 4; _poll.Start(); }
    }
    private async void Poll(object? sender, EventArgs e)
    {
        if (_busy || _closed) return;
        if (_polls-- <= 0 || _state?.Attempt?.Status != RentalStatus.Pending) { _poll.Stop(); return; }
        await RunAsync(CheckAsync);
    }
    private async void CheckClick(object sender, RoutedEventArgs e) => await RunAsync(CheckAsync);
    private async Task CheckAsync(CancellationToken ct)
    {
        _state = await _orders.ReadAsync(ct);
        if (_state.Attempt is not { } a) return;
        if (a.OrderId.Length > 0)
        {
            _state = await _orders.RefreshAsync(_state, a.OrderId, ct);
            ResourcesChanged |= _state.Attempt?.Status == RentalStatus.Delegated;
            if (ResourcesChanged) Notice.Text = _rental == null ? "平台已确认委托，核对结果已保存。" : "委托已生效，返回转账可查看更新后的网络费。";
            return;
        }
        if (!a.Unresolved) return;
        Recovery.Visibility = Visibility.Visible; Release.Visibility = Visibility.Collapsed;
        Candidates.Text = "可输入这笔租赁在 TRON4U 的订单号。";
        var results = await _orders.FindAsync(_state, ct);
        if (results.Candidates.Count > 0)
        {
            Candidates.Text = "相符的平台订单，请核对订单号后关联：" + string.Join("、", results.Candidates.Select(o => o.Id));
            if (results.Candidates.Count == 1) OrderInput.Text = results.Candidates[0].Id;
        }
        else
        {
            Candidates.Text = results.Complete ? "平台当前订单列表未找到相符记录，请核对下单账户的账单。" :
                "已检索的平台订单未覆盖全部记录，请到 TRON4U 核对当时的完整账单。";
            if (string.IsNullOrEmpty(a.Account)) Candidates.Text += " 这笔旧记录未保存平台账号，继续保留待核对状态。";
            if (results.CanRelease) Release.Visibility = Visibility.Visible;
        }
    }

    private async void LinkClick(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (_state == null) return;
        _state = await _orders.RefreshAsync(_state, OrderInput.Text.Trim(), ct);
        ResourcesChanged |= _state.Attempt?.Status == RentalStatus.Delegated;
        Notice.Text = "已核对并关联平台订单。"; StartPoll();
    });
    private async void ReleaseClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _state is not { } state) return;
        if (MessageBox.Show(this, "请先在 TRON4U 订单和扣款记录中核实这笔租赁。确认平台没有接单或扣款？",
            "核对未下单", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunAsync(async ct => { _state = await _orders.ReleaseAsync(state, ct); _quote = null; Notice.Text = "已记录核对结果。"; });
    }
    private void BackClick(object sender, RoutedEventArgs e) => Close();
    private void OnClosing(object? sender, CancelEventArgs e) { if (_buying && !_lifetime.IsCancellationRequested) e.Cancel = true; }
    private void OnClosed(object? sender, EventArgs e) { _closed = true; _poll.Stop(); _poll.Tick -= Poll; _lifetime.Cancel(); _lifetime.Dispose(); }
}
