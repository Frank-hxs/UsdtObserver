using System.Windows.Input;
using Observer.Core;

namespace Observer.Desktop;

public sealed partial class MainWalletViewModel
{
    private readonly CancellationTokenSource _preferenceStop = new();
    private readonly SemaphoreSlim _preferenceLock = new(1, 1);
    private Task _preferenceRead = Task.CompletedTask, _preferenceWrite = Task.CompletedTask;
    private bool _settingOutgoing, _preferenceLoaded;
    private string _preferenceError = "";
    private DateTimeOffset _nextPreferenceRead;
    private OutgoingWalletPreference _outgoing = OutgoingWalletPreference.None;
    public ICommand SetOutgoingCommand { get; }
    public ICommand VerifySelectedCommand { get; }
    public bool CanSetOutgoing => CanImport && !_settingOutgoing && Selected?.Entry is { HasPrivateKey: true, Chain: Chain.Tron } row &&
        (row.Address != _outgoing.Wallet?.Address || _preferenceError.Length > 0);
    public bool CanVerifySelected => !_shutdownRequested && Selected != null && _chainStore != null && !IsBalanceBusy && DateTimeOffset.UtcNow >= _resumeAfter;
    public string OutgoingTitle => _outgoing.Wallet is { } wallet ? (wallet.Label.Length == 0 ? "未填写备注" : wallet.Label) :
        _preferenceError.Length != 0 ? "默认钱包待核对" :
        _outgoing.Selection == OutgoingWalletSelection.ChooseWallet ? "请选择转出主钱包" :
        !_preferenceLoaded && HasStore ? "正在读取" : "暂无可转出的主钱包";
    public string OutgoingAddress => _outgoing.Wallet?.Address ?? "—";
    public string OutgoingNote => _preferenceError.Length > 0 ? _preferenceError : _settingOutgoing ? "正在保存选择…" :
        _outgoing.Wallet != null ? $"{(_outgoing.Selection == OutgoingWalletSelection.Automatic ? "自动指定" : "手动指定")} · {DateTimeOffset.FromUnixTimeMilliseconds(_outgoing.EffectiveUtc).LocalDateTime:yyyy-MM-dd HH:mm:ss}" :
        _outgoing.Selection == OutgoingWalletSelection.ChooseWallet ? "选中一个钱包，点击「设为默认转出」。" : "只有一个可转出钱包时自动指定。";
    public string TaskReviewWalletText => _outgoing.Wallet == null ? OutgoingTitle :
        $"{_outgoing.Wallet.Address}（{OutgoingNote}）";

    private Task RefreshOutgoingPreferenceAsync()
    {
        if (_store == null || _shutdownRequested) return Task.CompletedTask;
        _nextPreferenceRead = DateTimeOffset.UtcNow.AddMinutes(1);
        return !_preferenceRead.IsCompleted ? _preferenceRead : _preferenceRead = ChangeOutgoingAsync(null);
    }
    internal void RefreshOutgoingWhenVisible()
    {
        if (_autoVerify && !_settingOutgoing) _ = RefreshOutgoingPreferenceAsync();
    }
    private Task SetSelectedOutgoingAsync() => CanSetOutgoing && Selected != null
        ? _preferenceWrite = ChangeOutgoingAsync(Selected.Address) : Task.CompletedTask;

    private async Task ChangeOutgoingAsync(string? address)
    {
        var token = _preferenceStop.Token;
        if (address != null) { _settingOutgoing = true; NotifyPreference(); }
        try
        {
            await _preferenceLock.WaitAsync(token);
            try
            {
                var preference = address == null ? await _store!.OutgoingPreferenceAsync(token) :
                    await _store!.SetOutgoingPreferenceAsync(address, token);
                if (_shutdownRequested) return;
                ApplyOutgoingPreference(preference);
            }
            finally { _preferenceLock.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _preferenceError = ex switch
            {
                MainWalletException { Code: "WalletNotEligible" } => "该钱包不可用于转出，请刷新主钱包列表。",
                MainWalletException { Code: "PermissionDenied" } => "MySQL 账号缺少读取钱包或保存设置的权限。",
                _ => address == null ? "暂时无法核对默认钱包，请刷新重试。" : "指定未能确认，请刷新查看数据库中的选择。"
            };
        }
        finally { if (address != null) _settingOutgoing = false; NotifyPreference(); NotifyHeader(); }
    }

    private void ApplyOutgoingPreference(OutgoingWalletPreference preference)
    {
        bool firstLoad = !_preferenceLoaded;
        _preferenceError = "";
        _preferenceLoaded = true; _outgoing = preference;
        foreach (var row in Rows) row.IsDefaultOutgoing = row.Address == preference.Wallet?.Address;
        var entry = preference.Wallet;
        var tracked = entry == null ? null : Rows.FirstOrDefault(r => r.Entry == entry) ??
            (_trackedWallet?.Entry == entry ? _trackedWallet : new MainWalletRow(entry));
        TrackWallet(tracked);
        if (firstLoad && tracked != null && Rows.Contains(tracked)) Selected = tracked;
        NotifyHeader();
    }

    private void NotifyPreference()
    {
        Notify(nameof(OutgoingTitle)); Notify(nameof(OutgoingAddress)); Notify(nameof(OutgoingNote));
        Notify(nameof(TaskReviewWalletText)); Notify(nameof(CanSetOutgoing)); Notify(nameof(CanVerifySelected)); Notify(nameof(CanDelete));
    }
}
