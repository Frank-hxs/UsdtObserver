using System.Windows.Input;

namespace Observer.Desktop;

public sealed class AsyncParameterCommand(Func<object?, Task> execute, Action<Exception> error) : ICommand
{
    private bool _busy;
    public bool CanExecute(object? parameter) => !_busy;
    public async void Execute(object? parameter)
    {
        if (_busy) return;
        _busy = true; CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        try { await execute(parameter); }
        catch (Exception ex) { error(ex); }
        finally { _busy = false; CanExecuteChanged?.Invoke(this, EventArgs.Empty); }
    }
    public event EventHandler? CanExecuteChanged;
}
