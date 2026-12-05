using System.Windows.Input;

namespace Observer.Desktop;

internal static class UiCancellation
{
    // MySQL and HTTP can do work inside their cancellation callbacks. Signal on the UI thread and run the callbacks off it.
    internal static async Task Signal(CancellationTokenSource? source)
    {
        if (source == null) return;
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (AggregateException error)
        {
            System.Diagnostics.Trace.TraceWarning("Shutdown callback failed ({0}).", error.GetBaseException().GetType().Name);
        }
    }
}

public sealed class AsyncCommand(Func<Task> execute, Action<Exception> error) : ICommand
{
    private bool _busy;
    public bool CanExecute(object? parameter) => !_busy;
    public async void Execute(object? parameter)
    {
        if (_busy) return; _busy = true; CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        try { await execute(); }
        catch (Exception ex) { error(ex); }
        finally { _busy = false; CanExecuteChanged?.Invoke(this, EventArgs.Empty); }
    }
    public event EventHandler? CanExecuteChanged;
}
