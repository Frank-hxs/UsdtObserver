namespace Observer.Core;

public enum BackgroundOperationState { Idle, Running, Stopping, Stopped, Completed, Faulted }

public sealed record BackgroundOperationSnapshot(long OperationId, BackgroundOperationState State,
    long ProcessedCount = 0, string Message = "", string Error = "");

public sealed class BackgroundOperationContext
{
    private readonly Func<long, string, bool> _report;
    internal BackgroundOperationContext(long operationId, CancellationToken cancellationToken, Func<long, string, bool> report)
    {
        OperationId = operationId; CancellationToken = cancellationToken; _report = report;
    }
    public long OperationId { get; }
    public CancellationToken CancellationToken { get; }
    public bool TryReport(long processedCount, string message = "")
    {
        ArgumentOutOfRangeException.ThrowIfNegative(processedCount);
        ArgumentNullException.ThrowIfNull(message);
        return _report(processedCount, message);
    }
}

/// <summary>
/// Owns one independent, cooperatively cancellable operation. Stopping never starts another delegate
/// until the previous delegate and its cancellation callbacks have finished.
/// </summary>
public sealed class BackgroundOperation : IAsyncDisposable
{
    private sealed class Run(long id)
    {
        public long Id { get; } = id;
        public CancellationTokenSource Source { get; } = new();
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Cancellation { get; set; } = Task.CompletedTask;
        public bool StopRequested { get; set; }
        public bool DelegateFinished { get; set; }
    }

    private readonly object _gate = new();
    private Run? _active;
    private long _nextId;
    private bool _shutdownRequested;
    private Task _completion = Task.CompletedTask;
    private BackgroundOperationSnapshot _snapshot = new(0, BackgroundOperationState.Idle);

    /// <summary>Raised on the caller or worker thread. Read Snapshot for the latest state.</summary>
    public event Action? Changed;
    public BackgroundOperationSnapshot Snapshot { get { lock (_gate) return _snapshot; } }
    public Task Completion { get { lock (_gate) return _completion; } }
    public bool IsShutdownRequested { get { lock (_gate) return _shutdownRequested; } }

    /// <summary>Schedules work without blocking the caller. Throws when a run is still active or shutdown has begun.</summary>
    public Task<long> StartAsync(Func<BackgroundOperationContext, Task> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        long id;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdownRequested, this);
            if (_active != null) throw new InvalidOperationException("A background operation is already active.");
            id = checked(++_nextId);
            var run = new Run(id);
            _active = run; _completion = run.Finished.Task;
            _snapshot = new(id, BackgroundOperationState.Running);
            _ = Task.Run(() => ExecuteAsync(run, operation));
        }
        NotifyChanged();
        return Task.FromResult(id);
    }

    /// <summary>Requests cancellation without running cancellation callbacks on the caller's thread.</summary>
    public void RequestStop()
    {
        bool changed;
        lock (_gate) changed = RequestStopLocked();
        if (changed) NotifyChanged();
    }

    /// <summary>Requests cancellation and waits for the run captured by this call, including cancellation callbacks.</summary>
    public Task StopAsync()
    {
        bool changed; Task completion;
        lock (_gate) { changed = RequestStopLocked(); completion = _completion; }
        if (changed) NotifyChanged();
        return completion;
    }

    /// <summary>Permanently rejects future starts, requests cancellation, and waits for active work to finish.</summary>
    public Task ShutdownAsync()
    {
        bool changed; Task completion;
        lock (_gate)
        {
            changed = !_shutdownRequested; _shutdownRequested = true;
            changed |= RequestStopLocked(); completion = _completion;
        }
        if (changed) NotifyChanged();
        return completion;
    }

    public ValueTask DisposeAsync() => new(ShutdownAsync());

    private bool RequestStopLocked()
    {
        if (_active is not { StopRequested: false, DelegateFinished: false } run) return false;
        run.StopRequested = true;
        _snapshot = _snapshot with { State = BackgroundOperationState.Stopping };
        // CancelAsync marks the token immediately and runs user callbacks asynchronously.
        // The run retains ownership of the source until those callbacks have been observed.
        run.Cancellation = run.Source.CancelAsync();
        return true;
    }

    private bool TryReport(Run run, long count, string message)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_active, run) || run.StopRequested || run.DelegateFinished || count < _snapshot.ProcessedCount) return false;
            _snapshot = _snapshot with { ProcessedCount = count, Message = message };
        }
        NotifyChanged();
        return true;
    }

    private async Task ExecuteAsync(Run run, Func<BackgroundOperationContext, Task> operation)
    {
        var state = BackgroundOperationState.Completed;
        var error = "";
        try
        {
            await operation(new(run.Id, run.Source.Token, (count, message) => TryReport(run, count, message))).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.Source.IsCancellationRequested) { state = BackgroundOperationState.Stopped; }
        catch (Exception ex) { state = BackgroundOperationState.Faulted; error = Describe(ex); }

        Task cancellation;
        lock (_gate)
        {
            run.DelegateFinished = true;
            cancellation = run.Cancellation;
            if (run.StopRequested && state == BackgroundOperationState.Completed) state = BackgroundOperationState.Stopped;
        }
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (state != BackgroundOperationState.Faulted) { state = BackgroundOperationState.Faulted; error = Describe(ex); }
        }
        run.Source.Dispose();
        lock (_gate)
        {
            if (ReferenceEquals(_active, run))
            {
                _snapshot = _snapshot with { State = state, Error = error };
                _active = null;
            }
            // Completion is always observed successfully; operation failures are represented by Snapshot.
            run.Finished.TrySetResult();
        }
        NotifyChanged();
    }

    private static string Describe(Exception error) => $"{error.GetType().Name}: {error.Message}";
    private void NotifyChanged()
    {
        foreach (Action subscriber in Changed?.GetInvocationList() ?? [])
        {
            try { subscriber(); }
            catch (Exception) { /* A UI subscriber must not break operation completion or shutdown. */ }
        }
    }
}
