using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record MySqlWalletShard(int Index, MySqlPlainWalletStore Wallet, OwnWalletCatalogStore Catalog,
    OwnWalletSuffixIndexStore SuffixIndex);
public sealed record WalletShardOverview(PlainWalletSummary Summary, PlainWalletEntry? Latest);

/// <summary>A bounded set of independent wallet transactions. Local row ids are never treated as global ids.</summary>
public sealed class MySqlWalletShardSet
{
    public const string RouteVersion = "sha256-address-v1";
    public WalletShardRegistration Registration { get; }
    public IReadOnlyList<MySqlWalletShard> Shards { get; }

    public MySqlWalletShardSet(string baseVaultPath)
    {
        if (!WalletShardRegistry.TryGetByVault(baseVaultPath, out var registration) || !registration.Options.WalletPrivateKeysPlaintext)
            throw new InvalidOperationException("The wallet shard layout is unavailable.");
        MySqlWalletLayout.Validate(registration.Options);
        Registration = registration;
        Shards = Enumerable.Range(0, registration.Options.WalletShardCount).Select(index => new MySqlWalletShard(index,
            new MySqlPlainWalletStore(MySqlWalletLayout.GetLogicalPath(registration.VaultPath, index)),
            new OwnWalletCatalogStore(MySqlWalletLayout.GetLogicalPath(registration.CatalogPath, index), registration.MonitoringDatabasePath),
            new OwnWalletSuffixIndexStore(registration, index))).ToArray();
    }

    /// <summary>Stable distribution of complete public addresses; no prefix/suffix similarity is used.</summary>
    public static int RouteAddress(string address, int shardCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (shardCount is < 1 or > 64 || (shardCount & (shardCount - 1)) != 0) throw new ArgumentOutOfRangeException(nameof(shardCount));
        if (address.Any(character => character > 127)) throw new ArgumentException("The public address must be ASCII.", nameof(address));
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(address));
        return (int)(BinaryPrimitives.ReadUInt32BigEndian(hash) % (uint)shardCount);
    }

    public async Task<bool> HasDataAsync(CancellationToken token = default)
    {
        await MySqlWalletTopology.VerifyRuntimeAsync(Registration.VaultPath, token).ConfigureAwait(false);
        var initialized = await ReadBoundedAsync((shard, cancellation) => shard.Wallet.HasDataAsync(cancellation), token).ConfigureAwait(false);
        return initialized.Any(value => value);
    }

    public async Task<PlainWalletSummary> SummaryAsync(CancellationToken token = default) =>
        (await ReadOverviewCoreAsync(includeLatest: false, token).ConfigureAwait(false)).Summary;

    public async Task<PlainWalletEntry?> LatestEntryAsync(CancellationToken token = default) =>
        (await ReadOverviewCoreAsync(includeLatest: true, token).ConfigureAwait(false)).Latest;

    public Task<WalletShardOverview> ReadOverviewAsync(CancellationToken token = default) =>
        ReadOverviewCoreAsync(includeLatest: true, token);

    private async Task<WalletShardOverview> ReadOverviewCoreAsync(bool includeLatest, CancellationToken token)
    {
        var entries = await ReadBoundedAsync(async (shard, cancellation) =>
        {
            if (!await shard.Wallet.HasDataAsync(cancellation).ConfigureAwait(false))
                return new WalletShardOverview(new("", 0, 0), null);
            var summary = await shard.Wallet.SummaryAsync(cancellation).ConfigureAwait(false);
            var latest = includeLatest ? await shard.Wallet.LatestEntryAsync(cancellation).ConfigureAwait(false) : null;
            return new WalletShardOverview(summary, latest);
        }, token).ConfigureAwait(false);
        return new(new(entries[0].Summary.VaultId, entries.Sum(entry => entry.Summary.Count),
                entries.Max(entry => entry.Summary.LastCreatedUtc)),
            entries.Select(entry => entry.Latest).Where(entry => entry != null).OrderByDescending(entry => entry!.CreatedUtc).FirstOrDefault());
    }

    /// <summary>Acquires in deterministic order and releases already acquired leases if any shard is busy.</summary>
    public async Task<IAsyncDisposable> AcquireGenerationLeasesAsync(CancellationToken token = default)
    {
        var leases = new List<IAsyncDisposable>(Shards.Count);
        try
        {
            foreach (var shard in Shards)
                leases.Add(await shard.Wallet.AcquireGenerationLeaseAsync(token).ConfigureAwait(false));
            return new LeaseSet(leases);
        }
        catch { await ReleaseAsync(leases).ConfigureAwait(false); throw; }
    }

    public async Task BackupAsync(string targetPath, CancellationToken token = default)
    {
        await MySqlWalletTopology.VerifyRuntimeAsync(Registration.VaultPath, token).ConfigureAwait(false);
        var target = Path.GetFullPath(targetPath);
        if (File.Exists(target) || Directory.Exists(target) || StorageRegistry.IsMySql(target))
            throw new ArgumentException("A backup must use a new independent file.", nameof(targetPath));
        await using var leases = await AcquireGenerationLeasesAsync(token).ConfigureAwait(false);
        // This check under the base-wallet lease closes the race with topology activation.
        await MySqlWalletTopology.VerifyRuntimeAsync(Registration.VaultPath, token).ConfigureAwait(false);
        // All shards remain stopped until the complete archive has been atomically published.
        var parent = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(parent);
        if (Shards.Count == 1)
        {
            var temporary = Path.Combine(parent, ".wallet-backup-" + Guid.NewGuid().ToString("N") + ".db");
            try
            {
                await Shards[0].Wallet.ExportWithHeldGenerationLeaseAsync(temporary, token).ConfigureAwait(false);
                Shards[0].Wallet.VerifyHeldGenerationLease();
                token.ThrowIfCancellationRequested(); File.Move(temporary, target, overwrite: false);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            return;
        }
        var working = Path.Combine(parent, ".wallet-backup-" + Guid.NewGuid().ToString("N"));
        var archivePath = working + ".zip";
        Directory.CreateDirectory(working);
        try
        {
            var records = new List<BackupShard>(Shards.Count);
            foreach (var shard in Shards)
            {
                token.ThrowIfCancellationRequested();
                var relative = "shard-" + shard.Index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
                var directory = Path.Combine(working, relative); Directory.CreateDirectory(directory);
                var walletFile = Path.Combine(directory, "wallet.db");
                await shard.Wallet.ExportWithHeldGenerationLeaseAsync(walletFile, token).ConfigureAwait(false);
                var catalogFile = Path.Combine(directory, "catalog.db");
                using (var connection = RelationalConnection.Open(shard.Catalog.DatabasePath,
                    new SqliteConnectionStringBuilder { DataSource = shard.Catalog.DatabasePath }.ToString()))
                    await MySqlSnapshot.ExportAsync((MySqlConnection)RelationalConnection.Unwrap(connection),
                        RelationalStoreRole.Catalog, catalogFile, token).ConfigureAwait(false);
                var summary = await shard.Wallet.HasDataAsync(token).ConfigureAwait(false)
                    ? await shard.Wallet.SummaryAsync(token).ConfigureAwait(false) : new PlainWalletSummary("", 0, 0);
                records.Add(new(shard.Index, MySqlWalletLayout.GetVaultDatabase(Registration.Options, shard.Index),
                    MySqlWalletLayout.GetCatalogDatabase(Registration.Options, shard.Index), summary.VaultId, summary.Count,
                    relative + "/wallet.db", relative + "/catalog.db",
                    await DigestAsync(walletFile, token).ConfigureAwait(false), await DigestAsync(catalogFile, token).ConfigureAwait(false)));
            }
            var manifest = new { Format = "UsdtObserver.WalletShards", Version = 1, RouteVersion,
                CreatedUtc = DateTimeOffset.UtcNow, PrivateKeysPlaintext = true, ShardCount = Shards.Count,
                SavedCount = records.Sum(record => record.SavedCount), Shards = records };
            await File.WriteAllBytesAsync(Path.Combine(working, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(manifest,
                new JsonSerializerOptions { WriteIndented = true }), token).ConfigureAwait(false);
            await using (var stream = new FileStream(archivePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                    foreach (var file in Directory.EnumerateFiles(working, "*", SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        var entry = zip.CreateEntry(Path.GetRelativePath(working, file).Replace('\\', '/'), CompressionLevel.Fastest);
                        await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
                        await using var output = entry.Open();
                        await input.CopyToAsync(output, token).ConfigureAwait(false);
                    }
                await stream.FlushAsync(token).ConfigureAwait(false); stream.Flush(flushToDisk: true);
            }
            await ReadBoundedAsync(async (shard, cancellation) =>
            {
                await Task.Run(shard.Wallet.VerifyHeldGenerationLease, cancellation).ConfigureAwait(false);
                return true;
            }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested(); File.Move(archivePath, target, overwrite: false);
        }
        finally
        {
            if (File.Exists(archivePath)) File.Delete(archivePath);
            if (Directory.Exists(working)) Directory.Delete(working, recursive: true);
        }
    }

    private static async Task<string> DigestAsync(string path, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
    }

    private sealed record BackupShard(int Index, string WalletDatabase, string CatalogDatabase, string VaultId,
        long SavedCount, string WalletFile, string CatalogFile, string WalletSha256, string CatalogSha256);

    private async Task<T[]> ReadBoundedAsync<T>(Func<MySqlWalletShard, CancellationToken, Task<T>> read, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var slots = new SemaphoreSlim(2, 2);
        var tasks = Shards.Select(async shard =>
        {
            await slots.WaitAsync(stop.Token).ConfigureAwait(false);
            try { return await read(shard, stop.Token).ConfigureAwait(false); }
            catch { await stop.CancelAsync().ConfigureAwait(false); throw; }
            finally { slots.Release(); }
        }).ToArray();
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task ReleaseAsync(List<IAsyncDisposable> leases)
    {
        List<Exception>? errors = null;
        for (var index = leases.Count - 1; index >= 0; index--)
            try { await leases[index].DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { (errors ??= []).Add(error); }
        if (errors != null) throw new AggregateException("Some wallet leases could not be released.", errors);
    }

    private sealed class LeaseSet(List<IAsyncDisposable> leases) : IAsyncDisposable
    {
        private List<IAsyncDisposable>? _leases = leases;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _leases, null) is { } owned
            ? new(ReleaseAsync(owned)) : ValueTask.CompletedTask;
    }
}
