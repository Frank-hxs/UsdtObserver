using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.WalletWorker;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try { return await RunAsync(args).ConfigureAwait(false); }
        catch (Exception) { return 24; } // Never emit exception text or signing material to a console/log.
    }

    private static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 3 || !args[0].StartsWith("UsdtObserver.wallet.", StringComparison.Ordinal) ||
            !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parentId) ||
            !long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var parentStarted)) return 10;
        using var parent = Process.GetProcessById(parentId);
        if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != parentStarted) return 12;
        using var self = Process.GetCurrentProcess();
        try { self.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return 24; }
        await using var pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using (var connect = new CancellationTokenSource(TimeSpan.FromSeconds(20))) await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverId) || serverId != parentId) return 11;
        using var stop = new CancellationTokenSource();
        WalletVaultSession? session = null;
        MySqlWalletShardSet? plain = null;
        FileStream? lease = null;
        byte[]? password = null;
        Task controls = Task.CompletedTask; Task parentWatch = Task.CompletedTask;
        long total = 0; var lastAddress = ""; var failure = "VaultUnavailable";
        var reporting = Stopwatch.StartNew();
        try
        {
            WalletGenerationConfiguration configuration;
            MySqlStorageOptions storageOptions;
            using (var bootstrap = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                configuration = await WalletGenerationProtocol.ReadPublicAsync<WalletGenerationConfiguration>(pipe, bootstrap.Token).ConfigureAwait(false);
                ValidateLocalPath(configuration.VaultPath); ValidateLocalPath(configuration.CatalogPath); ValidateLocalPath(configuration.MonitoringDatabasePath);
                password = await WalletGenerationProtocol.ReadPasswordAsync(pipe, bootstrap.Token).ConfigureAwait(false);
                failure = "MySqlConfigurationUnavailable";
                var profile = configuration.MySqlConfigurationPath;
                if (string.IsNullOrWhiteSpace(profile))
                    throw new InvalidDataException("The wallet worker requires a MySQL storage profile.");
                ValidateLocalPath(profile);
                storageOptions = MySqlStorageConfiguration.Load(profile, configuration.MonitoringDatabasePath,
                    configuration.CatalogPath, configuration.VaultPath);
            }
            controls = ReadControlsAsync(pipe, stop);
            parentWatch = WatchParentAsync(parent, stop);
            failure = "AlreadyRunning";
            var leaseDirectory = Path.GetDirectoryName(configuration.VaultPath)!;
            Directory.CreateDirectory(leaseDirectory);
            lease = new FileStream(Path.Combine(leaseDirectory, "wallet-generation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            failure = "VaultUnavailable";
            EnsureDiskReserve(configuration);
            if (storageOptions.WalletPrivateKeysPlaintext)
            {
                CryptographicOperations.ZeroMemory(password); password = null;
                plain = new(configuration.VaultPath);
                await ShardedPlainWalletGeneration.RunAsync(configuration, plain, async (kind, count, address, force) =>
                {
                    total = count; lastAddress = address;
                    await ReportAsync(kind, force).ConfigureAwait(false);
                }, () => EnsureDiskReserve(configuration), code => failure = code, stop.Token).ConfigureAwait(false);
                return 0;
            }
            var vault = new WalletVaultStore(configuration.VaultPath, configuration.MonitoringDatabasePath, configuration.CatalogPath);
            if (!StorageBackend.HasData(configuration.VaultPath)) await vault.CreateAsync(password, stop.Token).ConfigureAwait(false);
            session = await vault.UnlockAsync(password, stop.Token).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(password); password = null;
            var summary = await session.SummaryAsync(stop.Token).ConfigureAwait(false);
            total = summary.Count;
            failure = "CatalogUnavailable";
            var catalog = new OwnWalletCatalogStore(configuration.CatalogPath, configuration.MonitoringDatabasePath);
            await catalog.InitializeAsync(stop.Token).ConfigureAwait(false);
            var catalogSummary = await catalog.SummaryAsync(stop.Token).ConfigureAwait(false);
            var catalogId = catalogSummary.CatalogId;
            var checkpoint = await session.ReadCatalogSyncAsync(catalogId, stop.Token).ConfigureAwait(false);
            if (checkpoint > 0)
            {
                var page = await session.ReadPageAsync(checkpoint - 1, 1, stop.Token).ConfigureAwait(false);
                var entry = page.Rows.FirstOrDefault();
                var projection = entry == null ? null : await catalog.FindAsync(Chain.Tron, entry.Address, stop.Token).ConfigureAwait(false);
                if (entry?.Id != checkpoint || projection?.WalletId != session.VaultId || projection?.KeyReference != KeyReference(session.VaultId, entry!))
                {
                    checkpoint = 0;
                    await session.SaveCatalogSyncAsync(catalogId, 0, stop.Token, reset: true).ConfigureAwait(false);
                }
                else lastAddress = entry!.Address;
            }
            while (true)
            {
                stop.Token.ThrowIfCancellationRequested(); EnsureDiskReserve(configuration);
                var page = await session.ReadPageAsync(checkpoint, 100, stop.Token).ConfigureAwait(false);
                if (page.Rows.Count == 0) break;
                await catalog.RegisterBatchAsync(page.Rows.Select(entry =>
                    new OwnWalletRegistration(Chain.Tron, entry.Address, session.VaultId, KeyReference(session.VaultId, entry))).ToArray(), stop.Token).ConfigureAwait(false);
                lastAddress = page.Rows[^1].Address;
                checkpoint = page.Rows[^1].Id;
                await session.SaveCatalogSyncAsync(catalogId, checkpoint, stop.Token).ConfigureAwait(false);
                await ReportAsync("preparing", force: false).ConfigureAwait(false);
            }
            await ReportAsync("ready", force: true).ConfigureAwait(false);
            while (true)
            {
                stop.Token.ThrowIfCancellationRequested(); EnsureDiskReserve(configuration);
                failure = "VaultUnavailable";
                var generated = new List<GeneratedTronWallet>(WalletGenerationProtocol.BatchSize);
                IReadOnlyList<WalletVaultEntry> entries;
                try
                {
                    for (var index = 0; index < WalletGenerationProtocol.BatchSize; index++)
                    { stop.Token.ThrowIfCancellationRequested(); generated.Add(TronWalletGenerator.Generate()); }
                    entries = await session.SaveBatchAsync(generated.Select(wallet => new WalletVaultKey(wallet.Address, wallet.PrivateKey)).ToArray(), stop.Token).ConfigureAwait(false);
                }
                finally { foreach (var wallet in generated) wallet.Dispose(); }
                var saved = await session.SummaryAsync(stop.Token).ConfigureAwait(false); total = saved.Count;
                if (entries.Count > 0) lastAddress = entries[^1].Address;
                failure = "CatalogUnavailable";
                if (entries.Count > 0)
                    await catalog.RegisterBatchAsync(entries.Select(entry =>
                        new OwnWalletRegistration(Chain.Tron, entry.Address, session.VaultId, KeyReference(session.VaultId, entry))).ToArray(), stop.Token).ConfigureAwait(false);
                if (entries.Count > 0) await session.SaveCatalogSyncAsync(catalogId, entries[^1].Id, stop.Token).ConfigureAwait(false);
                await ReportAsync("progress", force: false).ConfigureAwait(false);
                await Task.Delay(WalletGenerationProtocol.BatchDelayMilliseconds, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { await SendFinalAsync("stopped", "").ConfigureAwait(false); return 0; }
        catch (LowDiskSpaceException)
        { await SendFinalAsync("fault", "DiskSpaceLow").ConfigureAwait(false); return 22; }
        catch (MainWalletException exception)
        {
            var code = exception.Code switch
            {
                "PermissionDenied" => "MainWalletPermissionDenied",
                "MainWalletConflict" => "MainWalletConflict",
                _ => "MainWalletUnavailable"
            };
            await SendFinalAsync("fault", code).ConfigureAwait(false); return 24;
        }
        catch (Exception exception)
        {
            await SendFinalAsync("fault", failure, exception).ConfigureAwait(false);
            return 24;
        }
        finally
        {
            if (password != null) CryptographicOperations.ZeroMemory(password);
            try { if (session != null) await session.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                lease?.Dispose();
                await stop.CancelAsync().ConfigureAwait(false);
                await pipe.DisposeAsync().ConfigureAwait(false);
                await Task.WhenAll(controls, parentWatch).ConfigureAwait(false);
            }
        }

        async Task ReportAsync(string kind, bool force)
        {
            if (!force && reporting.Elapsed < TimeSpan.FromSeconds(1)) return;
            await WalletGenerationProtocol.WritePublicAsync(pipe, new WalletGenerationMessage(kind, total, lastAddress), stop.Token).ConfigureAwait(false);
            reporting.Restart();
        }

        async Task SendFinalAsync(string kind, string code, Exception? exception = null)
        {
            var countVerified = false;
            if (plain != null)
            {
                try
                {
                    using var read = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    var overview = await plain.ReadOverviewAsync(read.Token).ConfigureAwait(false);
                    total = overview.Summary.Count;
                    lastAddress = overview.Latest?.Address ?? "";
                    countVerified = true;
                }
                catch (Exception) { }
            }
            if (session != null)
            {
                try
                {
                    using var read = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    total = (await session.SummaryAsync(read.Token).ConfigureAwait(false)).Count;
                    countVerified = true;
                    if (total > 0)
                    {
                        var last = await session.ReadPageAsync(total - 1, 1, read.Token).ConfigureAwait(false);
                        if (last.Rows.Count == 1) lastAddress = last.Rows[0].Address;
                    }
                }
                catch (Exception) { }
            }
            try
            {
                using var send = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var final = new WalletGenerationMessage(kind, total, lastAddress, code, countVerified)
                {
                    Cause = exception switch
                    {
                        MySqlConnector.MySqlException => "MySql",
                        TimeoutException => "Timeout",
                        OperationCanceledException => "Canceled",
                        OutOfMemoryException => "OutOfMemory",
                        IOException => "IO",
                        null => null,
                        _ => "Other"
                    },
                    MySqlNumber = (exception as MySqlConnector.MySqlException)?.Number
                };
                await WalletGenerationProtocol.WritePublicAsync(pipe, final, send.Token).ConfigureAwait(false);
            }
            catch (Exception) { }
        }
    }

    private static async Task ReadControlsAsync(Stream pipe, CancellationTokenSource stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var message = await WalletGenerationProtocol.ReadPublicAsync<WalletGenerationMessage>(pipe, stop.Token).ConfigureAwait(false);
                if (message.Kind != "stop") throw new InvalidDataException();
                await stop.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (Exception) { await stop.CancelAsync().ConfigureAwait(false); }
    }

    private static async Task WatchParentAsync(Process parent, CancellationTokenSource stop)
    {
        try { await parent.WaitForExitAsync(stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        catch (Exception) { }
        await stop.CancelAsync().ConfigureAwait(false);
    }

    private static string KeyReference(string vaultId, WalletVaultEntry entry) =>
        $"vault:{vaultId}/session/{entry.SessionId}/key/{entry.Id.ToString(CultureInfo.InvariantCulture)}";
    private static void ValidateLocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal)) throw new InvalidDataException();
    }
    private static void EnsureDiskReserve(WalletGenerationConfiguration configuration)
    {
        foreach (var path in new[] { configuration.VaultPath, configuration.CatalogPath }.Select(Path.GetPathRoot).Distinct(StringComparer.OrdinalIgnoreCase))
            if (path == null || new DriveInfo(path).AvailableFreeSpace < WalletGenerationProtocol.DiskReserveBytes) throw new LowDiskSpaceException();
    }
    private sealed class LowDiskSpaceException : IOException { }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
}
