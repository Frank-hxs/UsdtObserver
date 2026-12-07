using System.ComponentModel;
using System.Windows.Input;
using System.Windows.Threading;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed partial class MainWalletViewModel
{
    private readonly DispatcherTimer _balanceTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private static readonly TimeSpan VerifyInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PlatformRefreshInterval = TimeSpan.FromMinutes(1);
    private readonly CatFeeCredential _platformCredential = new(new ApplicationPaths(AppContext.BaseDirectory).ConfigurationDirectory);
    private readonly CancellationTokenSource _platformStop = new();
    private DateTimeOffset _nextCheck, _resumeAfter;
    private DateTimeOffset _nextPlatform;
    private CatFeeAccountBalance? _platformBalance;
    private string _platformStatus = "待读取";
    private string _platformIssue = "";
    private int _platformGeneration;
    private Task _platformWork = Task.CompletedTask;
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
    public string HeaderPlatform => _platformBalance is { } balance
        ? $"CatFee · {UsdtAmount.SunText(balance.TrxSun)} TRX" +
          (balance.UsdtSun is { } usdt ? $" · {UsdtAmount.SunText(usdt)} USDT" : " · USDT 未返回")
        : "CatFee · " + _platformStatus;
    private string PlatformDetail => _platformIssue.Length == 0 ? HeaderPlatform : $"{HeaderPlatform}\n{_platformIssue}";
    public string HeaderAmounts => _trackedWallet is not { } row ? "打开主钱包" :
        $"{row.UsdtBalance} USDT  ·  {row.TrxBalance} TRX" +
        (row.BalanceStatus == "已取得余额" ? $"  ·  {row.BalanceTime[^8..]}" : "");
    public string HeaderDetail => _trackedWallet is { } row
        ? $"{row.Address}\n{row.BalanceDetail}\n{PlatformDetail}\n点击打开主钱包"
        : $"{HeaderState}\n{PlatformDetail}\n点击打开主钱包";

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
        Notify(nameof(HeaderDetail)); Notify(nameof(HeaderPlatform)); Notify(nameof(CanVerifyCurrent)); Notify(nameof(CanQueryBalance)); Notify(nameof(CanVerifySelected));
    }
    private void BalanceTick(object? sender, EventArgs e)
    {
        if (!_shutdownRequested && DateTimeOffset.UtcNow >= _nextPreferenceRead) _ = RefreshOutgoingPreferenceAsync();
        if (!_shutdownRequested && DateTimeOffset.UtcNow >= _nextPlatform) _ = RefreshPlatformAsync();
        NotifyHeader(); CheckWhenDue();
    }

    internal void ShowValidatedCatFeeBalance(CatFeeAccountBalance balance)
    {
        if (_shutdownRequested) return;
        ++_platformGeneration;
        _nextPlatform = DateTimeOffset.UtcNow + PlatformRefreshInterval;
        SetPlatformDisplay(balance, "", "");
    }

    internal async Task ReloadCatFeeAccountAsync()
    {
        if (_shutdownRequested) return;
        var generation = ++_platformGeneration;
        SetPlatformDisplay(null, "待读取", "");
        await _platformWork;
        if (!_shutdownRequested && generation == _platformGeneration)
            await RefreshPlatformAsync();
    }

    private Task RefreshPlatformAsync()
    {
        if (_shutdownRequested || !_platformWork.IsCompleted) return _platformWork;
        _nextPlatform = DateTimeOffset.UtcNow + PlatformRefreshInterval;
        return _platformWork = ReadPlatformAsync(_platformGeneration, _platformStop.Token);
    }

    private async Task ReadPlatformAsync(int generation, CancellationToken token)
    {
        CatFeeAccountBalance? balance;
        try
        {
            balance = await Task.Run<CatFeeAccountBalance?>(async () =>
            {
                if (!_platformCredential.Saved) return null;
                return await CatFeeApi.Live.ReadAccountBalanceAsync(_platformCredential.ReadSaved(), token).ConfigureAwait(false);
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            var detail = error switch
            {
                RentalIssue or CatFeeRejected => error.Message,
                OperationCanceledException => "CatFee 账户查询超时。",
                _ => "请检查平台连接或程序目录下的 CatFee 配置。"
            };
            if (!_shutdownRequested && generation == _platformGeneration) SetPlatformDisplay(null, "查询失败", detail);
            return;
        }
        if (!_shutdownRequested && generation == _platformGeneration)
            SetPlatformDisplay(balance, balance == null ? "未配置平台密钥" : "", "");
    }

    private void SetPlatformDisplay(CatFeeAccountBalance? balance, string status, string detail)
    {
        _platformBalance = balance;
        _platformStatus = status;
        _platformIssue = detail;
        Notify(nameof(HeaderPlatform));
        Notify(nameof(HeaderDetail));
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
