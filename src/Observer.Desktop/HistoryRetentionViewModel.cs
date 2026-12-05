using System.Windows.Input;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

public sealed class HistoryRetentionViewModel : BindableModel
{
    private readonly ObserverStore _store;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private Task? _worker;
    private Task _save = Task.CompletedTask;
    private DataClearScope _draft, _saved;
    private bool _loaded, _saving;
    private int _saveRevision;
    private string _status = "正在读取清理设置";
    private string _lastRun = "";
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string LastRun { get => _lastRun; private set => Set(ref _lastRun, value); }
    public bool CanEdit => _loaded && !_saving && !_stop.IsCancellationRequested;
    public bool CanSave => CanEdit && _draft != _saved;
    public bool Notifications { get => _draft.HasFlag(DataClearScope.Notifications); set => Select(DataClearScope.Notifications, value); }
    public bool Observations { get => _draft.HasFlag(DataClearScope.Observations); set => Select(DataClearScope.Observations, value); }
    public bool RiskHistory { get => _draft.HasFlag(DataClearScope.Risks); set => Select(DataClearScope.Risks, value); }
    public ICommand SaveCommand { get; }
    public event Func<DataClearScope, Task>? Pruned;

    public HistoryRetentionViewModel(ObserverStore store)
    {
        _store = store;
        SaveCommand = new AsyncCommand(() => _save = SaveAsync(), _ => Status = "设置保存失败，请检查数据库连接后重新保存");
    }

    private void Select(DataClearScope scope, bool enabled)
    {
        if (!CanEdit) return;
        _draft = enabled ? _draft | scope : _draft & ~scope;
        NotifyChoices();
    }
    private void NotifyChoices()
    {
        Notify(nameof(Notifications)); Notify(nameof(Observations)); Notify(nameof(RiskHistory));
        Notify(nameof(CanEdit)); Notify(nameof(CanSave));
    }
    private async Task SaveAsync()
    {
        if (!CanSave) return;
        _saveRevision++; _saving = true; NotifyChoices();
        try
        {
            var scope = _draft;
            await Task.Run(() => _store.SaveHistoryRetentionAsync(scope, _stop.Token), _stop.Token);
            _saved = scope;
            Status = scope == 0 ? "自动清理已关闭" : "已启用，正在检查所选记录";
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { _saving = false; NotifyChoices(); }
    }

    public void Start()
    {
        if (_worker == null && !_stop.IsCancellationRequested) _worker = RunAsync(_stop.Token);
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var wait = TimeSpan.FromMinutes(1);
                try
                {
                    var revision = _saveRevision;
                    var saved = await Task.Run(_store.HistoryRetentionScopes, token);
                    if (revision != _saveRevision || _saving) { await _wake.WaitAsync(TimeSpan.FromSeconds(1), token); continue; }
                    if (!_loaded || _draft == _saved) _draft = saved;
                    _saved = saved; _loaded = true; NotifyChoices();
                    if (saved == 0) Status = "自动清理已关闭";
                    else
                    {
                        var batch = await Task.Run(() => _store.PruneExpiredHistoryAsync(token), token);
                        Status = batch.More ? "正在分批检查过期记录" : "已启用，每分钟检查一次";
                        if (batch.More) wait = TimeSpan.FromSeconds(1);
                        if (batch.Deleted > 0)
                        {
                            LastRun = $"{DateTime.Now:MM-dd HH:mm:ss} · 最近一批清理 {batch.Deleted:N0} 条";
                            if (Pruned != null) await Pruned(batch.Scope);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception e)
                {
                    Status = "自动清理暂未完成，稍后重试"; App.Log(e);
                }
                await _wake.WaitAsync(wait, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void RequestShutdown() => _ = UiCancellation.Signal(_stop);
    public async Task ShutdownAsync()
    {
        RequestShutdown();
        await Task.WhenAll(_worker ?? Task.CompletedTask, _save);
    }
}
