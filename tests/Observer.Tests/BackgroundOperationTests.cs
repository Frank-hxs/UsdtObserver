using Observer.Core;

namespace Observer.Tests;

public sealed class BackgroundOperationTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ReportsProgressAndCompletesWithoutBlockingStart()
    {
        await using var operation = new BackgroundOperation();
        Assert.Equal(BackgroundOperationState.Idle, operation.Snapshot.State);
        Assert.True(operation.Completion.IsCompletedSuccessfully);
        var entered = Signal(); var release = Signal();
        var id = await operation.StartAsync(async context =>
        {
            Assert.True(context.TryReport(12, "saved")); entered.SetResult();
            await release.Task.WaitAsync(context.CancellationToken);
        });
        try
        {
            await entered.Task.WaitAsync(Timeout);
            Assert.Equal(new(id, BackgroundOperationState.Running, 12, "saved"), operation.Snapshot);
            Assert.False(operation.Completion.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await operation.Completion.WaitAsync(Timeout);
        Assert.Equal(BackgroundOperationState.Completed, operation.Snapshot.State);
        Assert.Empty(operation.Snapshot.Error);
    }

    [Fact]
    public async Task ConcurrentStartsAcceptOnlyOneDelegate()
    {
        await using var operation = new BackgroundOperation();
        var entered = Signal(); var delegates = 0;
        var starts = Enumerable.Range(0, 32).Select(_ => Task.Run(async () =>
        {
            try
            {
                return await operation.StartAsync(async context =>
                {
                    Interlocked.Increment(ref delegates); entered.TrySetResult();
                    await Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken);
                });
            }
            catch (InvalidOperationException) { return 0L; }
        }));
        var ids = await Task.WhenAll(starts).WaitAsync(Timeout);
        await entered.Task.WaitAsync(Timeout);
        Assert.Single(ids, id => id > 0); Assert.Equal(1, delegates);
        await operation.StopAsync().WaitAsync(Timeout);
        Assert.Equal(BackgroundOperationState.Stopped, operation.Snapshot.State);
    }

    [Fact]
    public async Task ConcurrentStopsWaitForCooperativeExitAndPreventOverlappingRestart()
    {
        await using var operation = new BackgroundOperation();
        var entered = Signal(); var release = Signal();
        await operation.StartAsync(async _ => { entered.SetResult(); await release.Task; });
        await entered.Task.WaitAsync(Timeout);
        var first = operation.StopAsync(); var second = operation.StopAsync();
        try
        {
            Assert.Same(first, second); Assert.False(first.IsCompleted);
            Assert.Equal(BackgroundOperationState.Stopping, operation.Snapshot.State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => operation.StartAsync(_ => Task.CompletedTask));
        }
        finally { release.TrySetResult(); }
        await first.WaitAsync(Timeout);
        Assert.Equal(BackgroundOperationState.Stopped, operation.Snapshot.State);
    }

    [Fact]
    public async Task RequestStopDoesNotBlockOnCancellationCallbacksAndCompletionWaitsForThem()
    {
        await using var operation = new BackgroundOperation();
        var entered = Signal(); var callbackEntered = Signal(); var callbackRelease = Signal();
        var callbackRegistration = default(CancellationTokenRegistration);
        await operation.StartAsync(async context =>
        {
            callbackRegistration = context.CancellationToken.Register(() =>
            {
                callbackEntered.TrySetResult(); callbackRelease.Task.GetAwaiter().GetResult();
            });
            entered.SetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken);
        });
        await entered.Task.WaitAsync(Timeout);
        try
        {
            await Task.Run(operation.RequestStop).WaitAsync(Timeout);
            await callbackEntered.Task.WaitAsync(Timeout);
            Assert.False(operation.Completion.IsCompleted);
            Assert.Equal(BackgroundOperationState.Stopping, operation.Snapshot.State);
        }
        finally { callbackRelease.TrySetResult(); }
        await operation.Completion.WaitAsync(Timeout);
        callbackRegistration.Dispose();
        Assert.Equal(BackgroundOperationState.Stopped, operation.Snapshot.State);
    }

    [Fact]
    public async Task OldContextsCannotOverwriteLaterRunsAndProgressCannotMoveBackwards()
    {
        await using var operation = new BackgroundOperation();
        BackgroundOperationContext? old = null;
        var firstId = await operation.StartAsync(context => { old = context; context.TryReport(10); return Task.CompletedTask; });
        await operation.Completion.WaitAsync(Timeout);
        Assert.False(old!.TryReport(100, "late"));
        var entered = Signal();
        var secondId = await operation.StartAsync(async context =>
        {
            context.TryReport(2, "current"); Assert.False(context.TryReport(1, "old count")); entered.SetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken);
        });
        await entered.Task.WaitAsync(Timeout);
        Assert.True(secondId > firstId); Assert.False(old.TryReport(1000, "old run"));
        Assert.Equal(new(secondId, BackgroundOperationState.Running, 2, "current"), operation.Snapshot);
        operation.RequestStop(); Assert.False(old.TryReport(2000));
        await operation.Completion.WaitAsync(Timeout);
    }

    [Fact]
    public async Task DelegateFailuresAreObservedAndPermitRestart()
    {
        await using var operation = new BackgroundOperation();
        await operation.StartAsync(_ => throw new InvalidOperationException("maintenance failed"));
        await operation.Completion.WaitAsync(Timeout);
        Assert.Equal(BackgroundOperationState.Faulted, operation.Snapshot.State);
        Assert.Contains("InvalidOperationException", operation.Snapshot.Error);
        Assert.True(operation.Completion.IsCompletedSuccessfully);
        await operation.StartAsync(_ => Task.CompletedTask);
        await operation.Completion.WaitAsync(Timeout);
        Assert.Equal(BackgroundOperationState.Completed, operation.Snapshot.State);
        Assert.Empty(operation.Snapshot.Error);
    }

    [Fact]
    public async Task UnrelatedCancellationIsReportedAsFailure()
    {
        await using var operation = new BackgroundOperation();
        await operation.StartAsync(_ => Task.FromCanceled(new CancellationToken(true)));
        await operation.Completion.WaitAsync(Timeout);
        Assert.Equal(BackgroundOperationState.Faulted, operation.Snapshot.State);
    }

    [Fact]
    public async Task CancellationCallbackFailuresAreObserved()
    {
        await using var operation = new BackgroundOperation();
        var entered = Signal(); var registration = default(CancellationTokenRegistration);
        await operation.StartAsync(async context =>
        {
            registration = context.CancellationToken.Register(() => throw new InvalidOperationException("callback failed"));
            entered.SetResult(); await Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken);
        });
        await entered.Task.WaitAsync(Timeout); await operation.StopAsync().WaitAsync(Timeout);
        registration.Dispose();
        Assert.Equal(BackgroundOperationState.Faulted, operation.Snapshot.State);
        Assert.Contains("callback failed", operation.Snapshot.Error);
        Assert.True(operation.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task RapidStartStopCyclesKeepIdsIncreasingAndDelegatesExclusive()
    {
        await using var operation = new BackgroundOperation();
        var active = 0; var peak = 0; long previous = 0;
        for (var i = 0; i < 30; i++)
        {
            var id = await operation.StartAsync(async context =>
            {
                var count = Interlocked.Increment(ref active); peak = Math.Max(peak, count);
                try { await Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken); }
                finally { Interlocked.Decrement(ref active); }
            });
            Assert.True(id > previous); previous = id;
            await operation.StopAsync().WaitAsync(Timeout);
            Assert.Equal(BackgroundOperationState.Stopped, operation.Snapshot.State);
            Assert.Equal(0, active);
        }
        Assert.Equal(1, peak);
    }

    [Fact]
    public async Task ShutdownPermanentlyRejectsStartsAndWaitsForActiveWork()
    {
        var operation = new BackgroundOperation();
        var entered = Signal(); var release = Signal();
        await operation.StartAsync(async _ => { entered.SetResult(); await release.Task; });
        await entered.Task.WaitAsync(Timeout);
        var shutdown = operation.ShutdownAsync();
        try
        {
            Assert.True(operation.IsShutdownRequested); Assert.False(shutdown.IsCompleted);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => operation.StartAsync(_ => Task.CompletedTask));
            Assert.Same(shutdown, operation.ShutdownAsync());
        }
        finally { release.TrySetResult(); }
        await shutdown.WaitAsync(Timeout); await operation.DisposeAsync(); await operation.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => operation.StartAsync(_ => Task.CompletedTask));
    }

    [Fact]
    public async Task ShutdownBeforeFirstRunIsPermanentAndSubscriberFailuresAreIsolated()
    {
        await using var idle = new BackgroundOperation();
        await idle.ShutdownAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => idle.StartAsync(_ => Task.CompletedTask));
        await using var operation = new BackgroundOperation();
        var notifications = 0;
        operation.Changed += () => throw new InvalidOperationException("UI failure");
        operation.Changed += () => Interlocked.Increment(ref notifications);
        await operation.StartAsync(_ => Task.CompletedTask); await operation.Completion.WaitAsync(Timeout);
        Assert.True(notifications > 0); Assert.Equal(BackgroundOperationState.Completed, operation.Snapshot.State);
    }
}
