using System.Runtime.ExceptionServices;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.WalletWorker;

internal static class ShardedPlainWalletGeneration
{
    private sealed class State(MySqlWalletShard shard, string vaultId, string catalogId, long count,
        PlainWalletEntry? latest)
    {
        public MySqlWalletShard Shard { get; } = shard;
        public string VaultId { get; } = vaultId;
        public string CatalogId { get; } = catalogId;
        public long Count { get; set; } = count;
        public PlainWalletEntry? Latest { get; set; } = latest;
    }

    public static async Task RunAsync(WalletGenerationConfiguration configuration, MySqlWalletShardSet shards,
        Func<string, long, string, bool, Task> report, Action checkDisk, Action<string> failure, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var reports = new SemaphoreSlim(1, 1);
        long savedCount = 0;
        var lastAddress = "";
        var ready = 0;
        var heartbeat = HeartbeatAsync();
        try
        {
            await RunCoreAsync(configuration, shards, async (kind, count, address, force) =>
            {
                Interlocked.Exchange(ref savedCount, count);
                Volatile.Write(ref lastAddress, address);
                await WriteAsync(kind, force).ConfigureAwait(false);
            }, checkDisk, failure, lifetime.Token).ConfigureAwait(false);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await heartbeat.ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

        async Task WriteAsync(string? kind, bool force)
        {
            await reports.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                // Select heartbeat kind under the same lock as the successful ready write.
                // The parent must never observe progress before its ready handshake.
                var outgoing = kind ?? (ready == 0 ? "preparing" : "progress");
                await report(outgoing, Interlocked.Read(ref savedCount), Volatile.Read(ref lastAddress), force).ConfigureAwait(false);
                if (outgoing == "ready") ready = 1;
            }
            finally { reports.Release(); }
        }

        async Task HeartbeatAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), lifetime.Token).ConfigureAwait(false);
                    await WriteAsync(null, false).ConfigureAwait(false);
                }
            }
            catch
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private static async Task RunCoreAsync(WalletGenerationConfiguration configuration, MySqlWalletShardSet shards,
        Func<string, long, string, bool, Task> report, Action checkDisk, Action<string> failure, CancellationToken token)
    {
        if (!string.Equals(Path.GetFullPath(configuration.VaultPath), shards.Registration.VaultPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(configuration.CatalogPath), shards.Registration.CatalogPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(configuration.MonitoringDatabasePath), shards.Registration.MonitoringDatabasePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The worker layout does not match its configured paths.");
        var options = shards.Registration.Options;
        failure("VaultUnavailable");
        await MySqlWalletTopology.VerifyRuntimeAsync(configuration.VaultPath, token).ConfigureAwait(false);
        failure("AlreadyRunning");
        await using var leases = await shards.AcquireGenerationLeasesAsync(token).ConfigureAwait(false);
        failure("VaultUnavailable");
        // A topology can be activated between the fail-fast check above and acquiring shard zero.
        await MySqlWalletTopology.VerifyRuntimeAsync(configuration.VaultPath, token).ConfigureAwait(false);
        foreach (var chunk in shards.Shards.Chunk(options.WalletWriteConcurrency))
        {
            await RunBoundedAsync(chunk, options.WalletWriteConcurrency,
                (shard, cancellation) => shard.Wallet.InitializeAsync(cancellation), token).ConfigureAwait(false);
            await report("preparing", 0, "", false).ConfigureAwait(false);
        }
        failure("CatalogUnavailable");
        foreach (var chunk in shards.Shards.Chunk(options.WalletWriteConcurrency))
        {
            await RunBoundedAsync(chunk, options.WalletWriteConcurrency,
                (shard, cancellation) => shard.Catalog.InitializeAsync(cancellation), token).ConfigureAwait(false);
            await report("preparing", 0, "", false).ConfigureAwait(false);
        }
        var states = new List<State>(shards.Shards.Count);
        foreach (var shard in shards.Shards)
        {
            token.ThrowIfCancellationRequested();
            var summary = await shard.Wallet.SummaryAsync(token).ConfigureAwait(false);
            states.Add(new(shard, summary.VaultId, (await shard.Catalog.SummaryAsync(token).ConfigureAwait(false)).CatalogId,
                summary.Count, await shard.Wallet.LatestEntryAsync(token).ConfigureAwait(false)));
            await ReportAsync("preparing", force: false).ConfigureAwait(false);
        }

        // Each shard owns its own local cursor. Recovery replays committed keys before generating new ones.
        foreach (var state in states)
        {
            var checkpoint = await state.Shard.Wallet.ReadCatalogSyncAsync(state.CatalogId, token).ConfigureAwait(false);
            if (checkpoint > 0)
            {
                var entry = (await state.Shard.Wallet.ReadPageAsync(checkpoint - 1, 1, token).ConfigureAwait(false)).Rows.FirstOrDefault();
                var projected = entry == null ? null : await state.Shard.Catalog.FindAsync(Chain.Tron, entry.Address, token).ConfigureAwait(false);
                if (entry?.Id != checkpoint || projected?.WalletId != state.VaultId || projected?.KeyReference != Reference(state, entry!))
                {
                    checkpoint = 0;
                    await state.Shard.Wallet.SaveCatalogSyncAsync(state.CatalogId, 0, token, reset: true).ConfigureAwait(false);
                }
            }
            while (true)
            {
                token.ThrowIfCancellationRequested(); checkDisk();
                var page = await state.Shard.Wallet.ReadPageAsync(checkpoint, 100, token).ConfigureAwait(false);
                if (page.Rows.Count == 0) break;
                var registered = await RegisterAsync(state, page.Rows, token).ConfigureAwait(false);
                await TryIndexAsync(state.Shard.SuffixIndex, registered, token).ConfigureAwait(false);
                checkpoint = page.Rows[^1].Id;
                await state.Shard.Wallet.SaveCatalogSyncAsync(state.CatalogId, checkpoint, token).ConfigureAwait(false);
                await ReportAsync("preparing", force: false).ConfigureAwait(false);
            }
        }
        await ReportAsync("ready", force: true).ConfigureAwait(false);

        while (true)
        {
            token.ThrowIfCancellationRequested(); checkDisk(); failure("VaultUnavailable");
            var generated = new List<GeneratedTronWallet>(options.WalletGenerationBatchSize);
            IReadOnlyList<PlainWalletEntry>[] saved = new IReadOnlyList<PlainWalletEntry>[states.Count];
            foreach (var state in states) saved[state.Shard.Index] = [];
            try
            {
                for (var index = 0; index < options.WalletGenerationBatchSize; index++)
                {
                    token.ThrowIfCancellationRequested();
                    generated.Add(TronWalletGenerator.Generate());
                }
                var groups = generated.GroupBy(wallet => MySqlWalletShardSet.RouteAddress(wallet.Address, states.Count)).OrderBy(group => group.Key).ToArray();
                await RunBoundedAsync(groups, options.WalletWriteConcurrency, async (group, cancellation) =>
                {
                    var state = states[group.Key];
                    saved[group.Key] = await state.Shard.Wallet.SaveBatchAsync(group.Select(wallet =>
                        new WalletVaultKey(wallet.Address, wallet.PrivateKey)).ToArray(), cancellation).ConfigureAwait(false);
                    state.Count = (await state.Shard.Wallet.SummaryAsync(cancellation).ConfigureAwait(false)).Count;
                    state.Latest = await state.Shard.Wallet.LatestEntryAsync(cancellation).ConfigureAwait(false);
                }, token).ConfigureAwait(false);
            }
            finally { foreach (var wallet in generated) wallet.Dispose(); }

            failure("CatalogUnavailable");
            await RunBoundedAsync(states.Where(state => saved[state.Shard.Index].Count > 0), options.WalletWriteConcurrency,
                async (state, cancellation) =>
                {
                    var entries = saved[state.Shard.Index];
                    var registered = await RegisterAsync(state, entries, cancellation).ConfigureAwait(false);
                    await TryIndexAsync(state.Shard.SuffixIndex, registered, cancellation).ConfigureAwait(false);
                    await state.Shard.Wallet.SaveCatalogSyncAsync(state.CatalogId, entries.Max(entry => entry.Id), cancellation).ConfigureAwait(false);
                }, token).ConfigureAwait(false);
            await ReportAsync("progress", force: false).ConfigureAwait(false);
            await Task.Delay(options.WalletBatchDelayMilliseconds, token).ConfigureAwait(false);
        }

        Task ReportAsync(string kind, bool force)
        {
            var latest = states.Select(state => state.Latest).Where(entry => entry != null)
                .OrderByDescending(entry => entry!.CreatedUtc).FirstOrDefault();
            return report(kind, states.Sum(state => state.Count), latest?.Address ?? "", force);
        }
    }

    private static string Reference(State state, PlainWalletEntry entry) => state.Shard.Index == 0
        ? $"plain:{state.VaultId}/key/{entry.KeyId}"
        : $"plain:{state.VaultId}/shard/{state.Shard.Index}/key/{entry.KeyId}";

    private static Task<IReadOnlyList<OwnWalletCatalogEntry>> RegisterAsync(State state, IReadOnlyList<PlainWalletEntry> entries, CancellationToken token) =>
        state.Shard.Catalog.RegisterBatchAsync(entries.Select(entry => new OwnWalletRegistration(
            Chain.Tron, entry.Address, state.VaultId, Reference(state, entry))).ToArray(), token);

    /// <summary>后缀索引是派生数据：索引失败绝不阻断钱包生成与目录登记，查询侧的回填会补上缺口。</summary>
    private static async Task TryIndexAsync(OwnWalletSuffixIndexStore index, IReadOnlyList<OwnWalletCatalogEntry> entries, CancellationToken token)
    {
        try { await index.RegisterBatchAsync(entries, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    /// <summary>On any fault, cancel queued/sibling work and join every in-flight transaction before returning.</summary>
    private static async Task RunBoundedAsync<T>(IEnumerable<T> items, int concurrency,
        Func<T, CancellationToken, Task> action, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var slots = new SemaphoreSlim(concurrency, concurrency);
        Exception? failure = null;
        var tasks = items.Select(async item =>
        {
            await slots.WaitAsync(stop.Token).ConfigureAwait(false);
            try { await action(item, stop.Token).ConfigureAwait(false); }
            catch (Exception error)
            {
                if (error is not OperationCanceledException || !stop.IsCancellationRequested)
                    Interlocked.CompareExchange(ref failure, error, null);
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally { slots.Release(); }
        }).ToArray();
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch
        {
            token.ThrowIfCancellationRequested();
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
            throw;
        }
    }
}
