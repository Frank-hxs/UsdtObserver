using System.Collections.ObjectModel;
using System.Data.Common;
using System.Windows.Input;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed class NotificationCenterViewModel : BindableModel
{
    private readonly ObserverStore _store;
    private int _generation, _refreshVersion, _bannerVersion;
    private long[] _bannerAlertIds = [];
    private bool _maintenanceSuspended;
    public bool MaintenanceSuspended => _maintenanceSuspended;
    public event Action? Cleared;
    private bool _polling, _desktop = true, _sound = true, _unreadOnly, _showHistorical;
    private int _unread;
    private bool _isPriority;
    public bool IsPriority { get => _isPriority; private set => Set(ref _isPriority, value); }
    private string _banner = "", _message = "默认显示确认交易与规则提醒；历史补查单独勾选查看，不计入通知徽标。";
    private TransferAlert? _selected;
    private bool _visible;
    public CursorList<TransferAlert,TransactionCursor> Pages { get; }
    public IReadOnlyList<TransferAlert> Rows => Pages.Rows;
    public bool Empty => Rows.Count == 0;
    public bool Desktop { get => _desktop; set => Set(ref _desktop, value); }
    public bool Sound { get => _sound; set => Set(ref _sound, value); }
    public bool UnreadOnly { get => _unreadOnly; set { if (_unreadOnly == value) return; Set(ref _unreadOnly, value); _ = RefreshFiltersAsync(); } }
    public bool ShowHistorical { get => _showHistorical; set { if (_showHistorical == value) return; Set(ref _showHistorical, value); _ = RefreshFiltersAsync(); } }
    public string Badge => _unread >= 1000 ? "通知 999+" : $"通知 {_unread}";
    public string Banner { get => _banner; private set { Set(ref _banner, value); Notify(nameof(HasBanner)); } }
    public bool HasBanner => Banner.Length > 0;
    public string Message { get => _message; private set => Set(ref _message, value); }
    public TransferAlert? Selected { get => _selected; set { Set(ref _selected, value); Notify(nameof(HasSelection)); Notify(nameof(Details)); Notify(nameof(CanViewFollow)); } }
    public bool HasSelection => Selected != null;
    public bool CanViewFollow => Selected is { Chain: Chain.Tron } row && (row.Direction == "转出" || row.FirstHash.Length > 0);
    public string Details => Selected is not { } row ? "选择通知可查看完整信息；可跳转到对应交易。" : $"{row.Label} · {row.Direction} {row.Amount} USDT · {row.Time} · {row.State}\n发送：{row.From}\n接收：{row.To}\n哈希：{row.Hash}" + (row.FirstHash.Length > 0 ? $"\n父地址 A：{row.RootAddress}\n关联首跳 A→B：{row.FirstHash}\n{(row.Kind == "CObservation" ? "本通知为规则观察结果，不是新转账，也不证明资金安全。上方哈希为关联B→C交易。" : "本通知为 B→C 后续转出；时间关联不证明同一笔资金。")}" : "");
    public ICommand DismissCommand { get; }
    public ICommand ReadAllCommand { get; }
    public ICommand ReadCommand { get; }
    public ICommand SaveCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand TestCommand { get; }
    public event Action<IReadOnlyList<TransferAlert>>? Arrived;
    public event Action? TestRequested;
    public NotificationCenterViewModel(ObserverStore store)
    {
        _store = store;
        Pages = new(new(long.MaxValue, long.MaxValue), (key, take, token) =>
        {
            var unread = UnreadOnly; var historical = ShowHistorical;
            return Task.Run(() => store.AlertPage(unread, historical, key, take, token), token);
        }, row => new(row.TimeUtc, row.Id), Report);
        long? selectedId = null;
        Pages.Applying += () => selectedId = Selected?.Id;
        Pages.Applied += () => { Notify(nameof(Rows)); Notify(nameof(Empty)); Selected = Rows.FirstOrDefault(row => row.Id == selectedId); };
        DismissCommand = new UiCommand(_ => ClearBanner());
        RefreshCommand = new AsyncCommand(RefreshAsync, Report);
        ReadAllCommand = new AsyncCommand(async () => { await Task.Run(() => _store.MarkAlertsReadAsync()); ClearBanner(); await RefreshAsync(); }, Report);
        ReadCommand = new AsyncCommand(async () => { if (Selected is { } row) { await Task.Run(() => _store.MarkAlertsReadAsync(row.Id)); await RefreshAsync(); } }, Report);
        SaveCommand = new AsyncCommand(async () => { await Task.Run(() => _store.SaveNotificationSettingsAsync(new(Desktop, Sound))); Message = "提醒设置已保存；Windows 通知和勿扰设置会影响桌面显示，通知记录仍保留"; }, Report);
        TestCommand = new UiCommand(_ =>
        {
            TestRequested?.Invoke();
            Message = Desktop || Sound ? "已请求本机测试提醒；若未显示，请检查 Windows 通知/勿扰设置。测试不会创建交易记录。" : "桌面提醒和额外提示音均已关闭；打开所需选项后再测试。";
        });
    }
    public async Task InitializeAsync()
    {
        var preferences = await Task.Run(_store.NotificationSettings); Desktop = preferences.Desktop; Sound = preferences.Sound; await RefreshBadgeAsync();
    }
    public void SetVisible(bool visible)
    {
        _visible = visible;
        if (visible && !_maintenanceSuspended) _ = Pages.RefreshAsync();
        else Pages.Cancel();
    }
    public async Task PollAsync()
    {
        if (_polling || _maintenanceSuspended) return; _polling = true;
        var generation = _generation;
        try
        {
            var batch = await Task.Run(() => _store.TakePendingAlertsAsync());
            if (generation != _generation || _maintenanceSuspended) return;
            if (batch.Count > 0)
            {
                SetBanner(batch);
                Arrived?.Invoke(batch);
            }
            await RefreshBadgeAsync();
            if (_visible) await Pages.RefreshFirstIfIdleAsync();
        }
        catch (Exception ex) when (ex is DbException or System.IO.IOException or InvalidOperationException or TimeoutException) { Report(ex); }
        finally { _polling = false; }
    }
    public async Task RefreshAsync()
    {
        if (_maintenanceSuspended) return;
        await Task.WhenAll(Pages.RefreshAsync(), RefreshBadgeAsync());
    }
    private async Task RefreshBadgeAsync()
    {
        if (_maintenanceSuspended) return;
        var generation = _generation; var refreshVersion = ++_refreshVersion; var bannerVersion = _bannerVersion;
        var bannerIds = _bannerAlertIds;
        var result = await Task.Run(() => (Unread: _store.UnreadAlertCount(includeHistorical: false), Banner: _store.GetDeliverableAlerts(bannerIds)));
        if (generation != _generation || refreshVersion != _refreshVersion || _maintenanceSuspended) return;
        _unread = result.Unread; Notify(nameof(Badge));
        if (bannerVersion == _bannerVersion && bannerIds.Length > 0) SetBanner(result.Banner);
    }
    /// <summary>Null means maintenance interrupted the check; the desktop queue must retain this batch.</summary>
    public async Task<IReadOnlyList<TransferAlert>?> GetDeliverableAlertsAsync(IReadOnlyCollection<long> ids, CancellationToken token = default)
    {
        if (_maintenanceSuspended) return null;
        var generation = _generation;
        var rows = await Task.Run(() => _store.GetDeliverableAlerts(ids), token);
        return generation == _generation && !_maintenanceSuspended ? rows : null;
    }
    private async Task RefreshFiltersAsync()
    {
        try { if (!_maintenanceSuspended) await Pages.FirstAsync(); }
        catch (Exception ex) { Report(ex); }
    }
    private void SetBanner(IReadOnlyList<TransferAlert> batch)
    {
        if (batch.Count == 0) { ClearBanner(); return; }
        _bannerAlertIds = batch.Select(row => row.Id).Distinct().ToArray(); ++_bannerVersion;
        var last = batch.FirstOrDefault(a => a.IsPriorityObservation) ?? batch[^1];
        IsPriority = last.IsPriorityObservation;
        Banner = last.Kind == "CObservation" ? $"{last.Label} · {last.Direction} · {last.Time}" : batch.Count == 1 ? $"{last.Label} · 已确认{last.Direction} {last.Amount} USDT · {last.Time}" : $"新增 {batch.Count} 条提醒 · 最近：{last.Label} {last.Direction} {last.Amount} USDT";
    }
    private void ClearBanner() { _bannerAlertIds = []; ++_bannerVersion; Banner = ""; IsPriority = false; }
    public async Task SuspendForMaintenanceAsync()
    {
        _maintenanceSuspended = true; ++_generation; Pages.Cancel();
        while (_polling) await Task.Delay(10);
    }
    public void ResetAfterCleanup()
    {
        ++_generation; Pages.Clear(); Notify(nameof(Rows)); Selected = null; _unread = 0; ClearBanner();
        Notify(nameof(Badge)); Notify(nameof(Empty)); Cleared?.Invoke();
    }
    public void ResumeAfterMaintenance() => _maintenanceSuspended = false;
    private void Report(Exception ex) { Message = "提醒记录读取未完成，请检查诊断记录；已保存交易不会因此删除"; App.Log(ex); }
}
