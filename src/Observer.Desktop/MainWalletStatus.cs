using System.ComponentModel;
using System.Windows.Input;
using System.Windows.Threading;

namespace Observer.Desktop;

public sealed partial class MainWalletViewModel
{
    private readonly DispatcherTimer _balanceTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private static readonly TimeSpan VerifyInterval = TimeSpan.FromMinutes(5);
    private DateTimeOffset _nextCheck, _resumeAfter;
    private MainWalletRow? _trackedWallet;
    private IReadOnlyList<MainWalletRow> _reading = [];
    private bool _autoVerify;
    private Task _balanceWork = Task.CompletedTask;
    public event Action? WalletImported;
    public ICommand VerifyCurrentCommand { get; }
    public bool CanVerifyCurrent => !_shutdownRequested && _trackedWallet != null && _chainStore != null && !IsBalanceBusy && DateTimeOffset.UtcNow >= _resumeAfter;

    public string HeaderWallet => _trackedWallet is not { } row ? "主钱包" :
        (_outgoing.Wallet == null ? "主钱包 · " : "转出主钱包 · ") + (row.Entry.Label.Length > 0 ? row.Entry.Label + " · " : "") +
        (row.Address.Length > 11 ? row.Address[..5] + "…" + row.Address[^5..] : row.Address);
    public string HeaderState
    {
        get
        {
            if (_preferenceError.Length != 0) return "转出钱包待核对";
            if (_trackedWallet is not { } row)
            {
                if (_preferenceLoaded) return _outgoing.Selection == Observer.Core.OutgoingWalletSelection.ChooseWallet ? "待指定转出钱包" : "暂无可转出钱包";
                return !HasStore ? "钱包库未连接" : IsBusy ? "读取中" : _operation.Snapshot.State == Observer.Core.BackgroundOperationState.Faulted ? "钱包库读取失败" :
                    _autoVerify ? "尚未导入" : "待载入";
            }
            if (_reading.Contains(row)) return "核实中";
            if (row.BalanceStatus == "已取得余额")
                return row.VerifiedAt is { } time && DateTimeOffset.UtcNow - time <= VerifyInterval + TimeSpan.FromMinutes(1) ? "已核实" : "待复核";
            return row.BalanceStatus.Split(" · ", StringSplitOptions.None)[0];
        }
    }
    public bool HeaderVerified => HeaderState == "已核实";
    public string HeaderAmounts => _trackedWallet is not { } row ? "打开主钱包" :
        $"{row.UsdtBalance} USDT  ·  {row.TrxBalance} TRX" +
        (row.BalanceStatus == "已取得余额" ? $"  ·  {row.BalanceTime[^8..]}" : "");
    public string HeaderDetail => _trackedWallet is { } row
        ? $"{row.Address}\n{row.BalanceDetail}\n点击打开主钱包"
        : $"{HeaderState}　点击打开主钱包";

    internal MainWalletRow? ObserveBalanceForDisplay(string address)
    {
        var row = _trackedWallet;
        if (_shutdownRequested || row == null || !string.Equals(row.Address, address, StringComparison.Ordinal)) return null;
        var now = DateTimeOffset.UtcNow;
        var fresh = row.BalanceStatus == "已取得余额" && row.VerifiedAt is { } time && now - time <= VerifyInterval;
        if (!fresh && CanVerifyCurrent && now >= _nextCheck) _ = BeginRead([row]);
        return row;
    }

    private void TrackWallet(MainWalletRow? row)
    {
        if (ReferenceEquals(_trackedWallet, row)) return;
        if (_trackedWallet != null) _trackedWallet.PropertyChanged -= TrackedChanged;
        _trackedWallet = row;
        if (row != null) row.PropertyChanged += TrackedChanged;
        _nextCheck = DateTimeOffset.MinValue;
        NotifyHeader();
        if (_autoVerify && !_shutdownRequested) _ = _dispatcher.BeginInvoke(new Action(CheckWhenDue));
    }

    private void TrackedChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWalletRow.BalanceStatus)) NotifyHeader();
    }
    private void NotifyHeader()
    {
        Notify(nameof(HeaderWallet)); Notify(nameof(HeaderState)); Notify(nameof(HeaderVerified)); Notify(nameof(HeaderAmounts));
        Notify(nameof(HeaderDetail)); Notify(nameof(CanVerifyCurrent)); Notify(nameof(CanQueryBalance)); Notify(nameof(CanVerifySelected));
    }
    private void BalanceTick(object? sender, EventArgs e)
    {
        if (!_shutdownRequested && DateTimeOffset.UtcNow >= _nextPreferenceRead) _ = RefreshOutgoingPreferenceAsync();
        NotifyHeader(); CheckWhenDue();
    }
    private void CheckWhenDue()
    {
        if (_autoVerify && CanVerifyCurrent && DateTimeOffset.UtcNow >= _nextCheck) _ = VerifyCurrentAsync();
    }
    internal Task VerifyCurrentAsync() => CanVerifyCurrent && _trackedWallet is { } row ? BeginRead([row]) : Task.CompletedTask;
    private Task BeginRead(IReadOnlyList<MainWalletRow> rows)
    {
        if (_shutdownRequested || IsBalanceBusy || DateTimeOffset.UtcNow < _resumeAfter) return _balanceWork;
        if (_trackedWallet != null && rows.Contains(_trackedWallet)) _nextCheck = DateTimeOffset.UtcNow + VerifyInterval;
        return _balanceWork = ReadBalancesAsync(rows);
    }
    internal void NodeChanged()
    {
        _balanceQuery?.Cancel(); _resumeAfter = default;
        _nextCheck = DateTimeOffset.MinValue;
        foreach (var row in Rows) row.MarkBalanceUnverified("节点已更新");
        if (_trackedWallet != null && !Rows.Contains(_trackedWallet)) _trackedWallet.MarkBalanceUnverified("节点已更新");
        CheckWhenDue();
    }
}
