using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record WalletWorkerExit(long RunId, long DurationSeconds, string StopRequest, string Code,
    string Cause, int? MySqlNumber, int? ExitCode, bool CountVerified);

/// <summary>Owns one isolated ordinary-wallet worker. Private keys never enter this process.</summary>
public sealed class WalletGenerationProcess : IAsyncDisposable
{
    private sealed class Run(long id, NamedPipeServerStream pipe, Process process)
    {
        public long Id { get; } = id;
        public NamedPipeServerStream Pipe { get; } = pipe;
        public Process Process { get; } = process;
        public CancellationTokenSource Lifetime { get; } = new();
        public SemaphoreSlim WriteGate { get; } = new(1, 1);
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task StopWorker { get; set; } = Task.CompletedTask;
        public bool Started { get; set; }
        public string StopRequest { get; set; } = "";
        public bool StopRequested => StopRequest.Length != 0;
        public long StartTicks { get; } = Stopwatch.GetTimestamp();
        public bool ForcedKill { get; set; }
        public bool Finalizing { get; set; }
        public long LastNotification { get; set; }
    }

    private readonly object _gate = new();
    private readonly string _workerDirectory;
    private readonly WalletGenerationConfiguration _configuration;
    private readonly Action<WalletWorkerExit>? _recordExit;
    private Run? _active;
    private long _nextId;
    private bool _shutdownRequested;
    private Task _completion = Task.CompletedTask;
    private WalletGenerationSnapshot _snapshot = new(WalletGenerationState.Idle);

    public WalletGenerationProcess(string workerDirectory, string vaultPath, string catalogPath, string monitoringDatabasePath,
        string? mySqlConfigurationPath = null, Action<WalletWorkerExit>? recordExit = null)
    {
        _workerDirectory = Path.GetFullPath(workerDirectory);
        _recordExit = recordExit;
        _configuration = new(Path.GetFullPath(vaultPath), Path.GetFullPath(catalogPath), Path.GetFullPath(monitoringDatabasePath),
            mySqlConfigurationPath == null ? null : Path.GetFullPath(mySqlConfigurationPath));
    }

    public event Action? Changed;
    public WalletGenerationSnapshot Snapshot { get { lock (_gate) return _snapshot; } }
    public Task Completion { get { lock (_gate) return _completion; } }
    public bool IsShutdownRequested { get { lock (_gate) return _shutdownRequested; } }

    public Task StartWithoutPasswordAsync()
    {
        byte[] bootstrap = [0];
        try { return StartAsync(bootstrap); }
        finally { CryptographicOperations.ZeroMemory(bootstrap); }
    }

    /// <summary>Copies raw UTF-8 password bytes, then zeroes that copy immediately after the pipe bootstrap.</summary>
    public async Task StartAsync(ReadOnlyMemory<byte> passwordUtf8)
    {
        if (passwordUtf8.Length is < 1 or > WalletGenerationProtocol.MaximumPasswordBytes) throw new ArgumentOutOfRangeException(nameof(passwordUtf8));
        byte[]? secret = passwordUtf8.ToArray();
        Run? accepted = null;
        try
        {
            Run run;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_shutdownRequested, this);
                if (_active != null) throw new InvalidOperationException("A wallet worker is already active.");
                var id = checked(_nextId + 1);
                var pipeName = "UsdtObserver.wallet." + Guid.NewGuid().ToString("N");
                var process = new Process { StartInfo = CreateStartInfo(pipeName) };
                NamedPipeServerStream pipe;
                try { pipe = new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly); }
                catch { process.Dispose(); throw; }
                run = new(id, pipe, process); _nextId = id;
                accepted = run;
                _active = run; _completion = run.Finished.Task;
                _snapshot = new(WalletGenerationState.Starting, Message: "正在启动独立钱包进程…", OperationId: run.Id);
            }
            NotifyChanged();
            var ownedSecret = secret;
            _ = Task.Run(() => SuperviseAsync(run, ownedSecret));
            secret = null; // The supervisor now owns and zeroes this buffer.
            await run.Ready.Task.ConfigureAwait(false);
        }
        catch (Exception ex) when (accepted == null && ex is not ObjectDisposedException && ex is not InvalidOperationException)
        {
            var code = ex is FileNotFoundException ? "WorkerUnavailable" : "StartupFailed";
            var changed = false;
            lock (_gate)
            {
                if (_active == null && !_shutdownRequested)
                { _snapshot = new(WalletGenerationState.Faulted, Message: FinalMessage(WalletGenerationState.Faulted, code), Error: code, OperationId: _nextId); changed = true; }
            }
            if (changed)
            {
                RecordExit(new(0, 0, "", code, "", null, null, false));
                NotifyChanged();
            }
            throw new InvalidOperationException("Wallet worker startup failed: " + code);
        }
        finally { if (secret != null) CryptographicOperations.ZeroMemory(secret); }
    }

    public Task StopAsync() => Stop(permanent: false);
    public Task ShutdownAsync() => Stop(permanent: true);
    public ValueTask DisposeAsync() => new(ShutdownAsync());

    private Task Stop(bool permanent)
    {
        Task completion;
        lock (_gate)
        {
            if (permanent) _shutdownRequested = true;
            if (_active is { StopRequested: false, Finalizing: false } run)
            {
                run.StopRequest = permanent ? "ApplicationClosing" : "UserStop";
                _snapshot = _snapshot with { State = WalletGenerationState.Stopping, Message = "正在停止独立钱包进程…" };
                run.StopWorker = Task.Run(() => StopChildAsync(run));
            }
            completion = _completion;
        }
        NotifyChanged();
        return completion;
    }

    private ProcessStartInfo CreateStartInfo(string pipeName)
    {
        var executable = Path.Combine(_workerDirectory, "Observer.WalletWorker.exe");
        var assembly = Path.Combine(_workerDirectory, "Observer.WalletWorker.dll");
        var info = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = _workerDirectory };
        if (File.Exists(executable)) info.FileName = executable;
        else if (File.Exists(assembly)) { info.FileName = "dotnet"; info.ArgumentList.Add(assembly); }
        else throw new FileNotFoundException("Wallet worker files are unavailable.");
        info.ArgumentList.Add(pipeName);
        info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var parent = Process.GetCurrentProcess();
        info.ArgumentList.Add(parent.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        return info;
    }

    private async Task SuperviseAsync(Run run, byte[] secret)
    {
        var finalState = WalletGenerationState.Faulted;
        var error = "StartupFailed";
        var finalCountVerified = false;
        var receivedFinal = false;
        var cause = "";
        int? mySqlNumber = null;
        try
        {
            lock (_gate)
            {
                if (run.StopRequested) throw new OperationCanceledException();
                run.Started = run.Process.Start();
                if (!run.Started) throw new InvalidOperationException();
            }
            try { run.Process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            using (var connection = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token))
            {
                connection.CancelAfter(TimeSpan.FromSeconds(20));
                await run.Pipe.WaitForConnectionAsync(connection.Token).ConfigureAwait(false);
            }
            if (!GetNamedPipeClientProcessId(run.Pipe.SafePipeHandle, out var clientId) || clientId != run.Process.Id)
            { error = "ProtocolError"; throw new InvalidDataException(); }
            using (var bootstrap = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token))
            {
                bootstrap.CancelAfter(TimeSpan.FromSeconds(30));
                await run.WriteGate.WaitAsync(bootstrap.Token).ConfigureAwait(false);
                try
                {
                    await WalletGenerationProtocol.WritePublicAsync(run.Pipe, _configuration, bootstrap.Token).ConfigureAwait(false);
                    await WalletGenerationProtocol.WritePasswordAsync(run.Pipe, secret, bootstrap.Token).ConfigureAwait(false);
                }
                finally { run.WriteGate.Release(); CryptographicOperations.ZeroMemory(secret); }
            }

            var ready = false;
            while (true)
            {
                using var response = CancellationTokenSource.CreateLinkedTokenSource(run.Lifetime.Token);
                response.CancelAfter(TimeSpan.FromSeconds(60));
                WalletGenerationMessage message;
                try { message = await WalletGenerationProtocol.ReadPublicAsync<WalletGenerationMessage>(run.Pipe, response.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (response.IsCancellationRequested && !run.Lifetime.IsCancellationRequested)
                { error = "NoWorkerStatus"; throw; }
                catch (IOException) { error = "WorkerDisconnected"; throw; }
                ValidateProgress(message);
                switch (message.Kind)
                {
                    case "preparing":
                        Publish(run, WalletGenerationState.Starting, message, force: false);
                        break;
                    case "ready":
                        if (ready) { error = "ProtocolError"; throw new InvalidDataException(); }
                        ready = true;
                        error = "WorkerFailed";
                        Publish(run, WalletGenerationState.Running, message, force: true);
                        lock (_gate)
                        {
                            if (run.StopRequested) run.Ready.TrySetCanceled();
                            else run.Ready.TrySetResult();
                        }
                        break;
                    case "progress" when ready:
                        Publish(run, WalletGenerationState.Running, message, force: false);
                        break;
                    case "stopped":
                        receivedFinal = true;
                        finalCountVerified = message.CountVerified;
                        Publish(run, WalletGenerationState.Stopping, message, force: false);
                        lock (_gate)
                        {
                            finalState = run.StopRequested ? WalletGenerationState.Stopped : WalletGenerationState.Faulted;
                            error = run.StopRequested ? "" : "UnexpectedStop";
                        }
                        goto Finished;
                    case "fault":
                        receivedFinal = true;
                        finalCountVerified = message.CountVerified;
                        Publish(run, WalletGenerationState.Stopping, message, force: false);
                        error = WalletGenerationProtocol.SafeErrorCode(message.Code);
                        cause = WalletGenerationProtocol.SafeCause(message.Cause);
                        mySqlNumber = cause == "MySql" ? message.MySqlNumber : null;
                        goto Finished;
                    default:
                        error = "ProtocolError"; throw new InvalidDataException();
                }
            }
        Finished:
            await run.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (receivedFinal && ex is TimeoutException)
                {
                    finalState = WalletGenerationState.Faulted;
                    if (error.Length == 0) error = "StopTimedOut";
                }
                else if (!receivedFinal && run.StopRequested && !run.ForcedKill) { finalState = WalletGenerationState.Stopped; error = ""; }
                else if (ex is InvalidDataException or System.Text.Json.JsonException) error = "ProtocolError";
            }
        }
        finally
        {
            Task stopWorker;
            lock (_gate) { run.Finalizing = true; stopWorker = run.StopWorker; }
            CryptographicOperations.ZeroMemory(secret);
            await run.Lifetime.CancelAsync().ConfigureAwait(false);
            run.Pipe.Dispose();
            if (run.Started && !HasExited(run.Process))
            {
                TryKill(run);
                try { await run.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch (Exception) { error = "TerminationFailed"; finalState = WalletGenerationState.Faulted; }
            }
            await stopWorker.ConfigureAwait(false);
            var exited = !run.Started || HasExited(run.Process);
            int? exitCode = null;
            if (run.Started && exited)
            {
                try { exitCode = run.Process.ExitCode; }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
            WalletWorkerExit report;
            lock (_gate)
            {
                if (run.ForcedKill) { error = exited ? "StopTimedOut" : "TerminationFailed"; finalState = WalletGenerationState.Faulted; }
                if (ReferenceEquals(_active, run))
                {
                    _snapshot = _snapshot with { State = finalState, Error = error, Message = FinalMessage(finalState, error),
                        CountVerified = finalCountVerified && exited && !run.ForcedKill };
                    // Do not permit a second process when the OS could not terminate the first one.
                    if (exited) _active = null;
                }
                if (!run.Ready.Task.IsCompleted)
                {
                    if (run.StopRequested && error.Length == 0) run.Ready.TrySetCanceled();
                    else run.Ready.TrySetException(new InvalidOperationException("Wallet worker could not become ready: " + WalletGenerationProtocol.SafeErrorCode(error)));
                }
                report = new(run.Id, (long)Stopwatch.GetElapsedTime(run.StartTicks).TotalSeconds, run.StopRequest,
                    error, cause, mySqlNumber, exitCode, finalCountVerified && exited && !run.ForcedKill);
            }
            RecordExit(report);
            if (exited) run.Process.Dispose();
            run.Lifetime.Dispose(); run.WriteGate.Dispose();
            run.Finished.TrySetResult();
            NotifyChanged();
        }
    }

    private async Task StopChildAsync(Run run)
    {
        try
        {
            if (!run.Started) return;
            if (run.Pipe.IsConnected)
            {
                using var send = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var acquired = false;
                try
                {
                    await run.WriteGate.WaitAsync(send.Token).ConfigureAwait(false); acquired = true;
                    await WalletGenerationProtocol.WritePublicAsync(run.Pipe, new WalletGenerationMessage("stop"), send.Token).ConfigureAwait(false);
                }
                catch (Exception) { }
                finally { if (acquired) run.WriteGate.Release(); }
            }
            else await run.Lifetime.CancelAsync().ConfigureAwait(false);
            try { await run.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                lock (_gate) run.ForcedKill = true;
                TryKill(run);
                try { await run.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch (Exception) { }
            }
        }
        catch (Exception) { TryKill(run); }
        finally { await run.Lifetime.CancelAsync().ConfigureAwait(false); }
    }

    private void Publish(Run run, WalletGenerationState state, WalletGenerationMessage message, bool force)
    {
        bool notify;
        lock (_gate)
        {
            if (!ReferenceEquals(_active, run)) return;
            if (run.StopRequested && state is WalletGenerationState.Starting or WalletGenerationState.Running) state = WalletGenerationState.Stopping;
            _snapshot = new(state, message.SavedTotal, message.LastAddress, state switch
            {
                WalletGenerationState.Starting => "正在解锁钱包并同步公开地址目录…",
                WalletGenerationState.Running => "独立钱包进程正在生成普通收款地址",
                WalletGenerationState.Stopping => "正在停止独立钱包进程…",
                _ => _snapshot.Message
            }, OperationId: run.Id, CountVerified: message.CountVerified);
            var now = Stopwatch.GetTimestamp();
            notify = force || Stopwatch.GetElapsedTime(run.LastNotification, now) >= TimeSpan.FromSeconds(1);
            if (notify) run.LastNotification = now;
        }
        if (notify) NotifyChanged();
    }

    private static void ValidateProgress(WalletGenerationMessage message)
    {
        if (message.SavedTotal < 0 || message.LastAddress.Length > 34) throw new InvalidDataException();
        if (message.LastAddress.Length > 0) _ = TronAddress.ToHex(message.LastAddress);
    }

    private static bool HasExited(Process process) { try { return process.HasExited; } catch (InvalidOperationException) { return true; } }
    private static void TryKill(Run run) { try { if (run.Started && !HasExited(run.Process)) run.Process.Kill(entireProcessTree: true); } catch (Exception) { } }
    private static string FinalMessage(WalletGenerationState state, string code) => state == WalletGenerationState.Stopped
        ? "生成已停止；已提交的钱包已保存" : "钱包生成未完成，状态代码：" + WalletGenerationProtocol.SafeErrorCode(code);
    private void RecordExit(WalletWorkerExit report)
    {
        try { _recordExit?.Invoke(report); }
        catch (Exception) { /* Recording an exit must never hold up shutdown. */ }
    }
    private void NotifyChanged()
    {
        foreach (Action subscriber in Changed?.GetInvocationList() ?? [])
        { try { subscriber(); } catch (Exception) { } }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
