using Observer.Core;
using Observer.Infrastructure;

namespace Observer.WalletWorker;

internal static class PlainWalletGeneration
{
    public static async Task RunAsync(WalletGenerationConfiguration configuration, MySqlPlainWalletStore store,
        Func<string, long, string, bool, Task> report, Action checkDisk, Action<string> failure, CancellationToken token)
    {
        failure("VaultUnavailable");
        await using var lease = await store.AcquireGenerationLeaseAsync(token).ConfigureAwait(false);
        await store.InitializeAsync(token).ConfigureAwait(false);
        var summary = await store.SummaryAsync(token).ConfigureAwait(false);
        var total = summary.Count; var vaultId = summary.VaultId;
        var lastAddress = (await store.LatestEntryAsync(token).ConfigureAwait(false))?.Address ?? "";
        failure("CatalogUnavailable");
        var catalog = new OwnWalletCatalogStore(configuration.CatalogPath, configuration.MonitoringDatabasePath);
        await catalog.InitializeAsync(token).ConfigureAwait(false);
        var catalogId = (await catalog.SummaryAsync(token).ConfigureAwait(false)).CatalogId;
        var checkpoint = await store.ReadCatalogSyncAsync(catalogId, token).ConfigureAwait(false);
        if (checkpoint > 0)
        {
            var entry = (await store.ReadPageAsync(checkpoint - 1, 1, token).ConfigureAwait(false)).Rows.FirstOrDefault();
            var projected = entry == null ? null : await catalog.FindAsync(Chain.Tron, entry.Address, token).ConfigureAwait(false);
            if (entry?.Id != checkpoint || projected?.WalletId != vaultId || projected?.KeyReference != Reference(vaultId, entry!))
            {
                checkpoint = 0;
                await store.SaveCatalogSyncAsync(catalogId, 0, token, reset: true).ConfigureAwait(false);
            }
        }
        while (true)
        {
            token.ThrowIfCancellationRequested(); checkDisk();
            var page = await store.ReadPageAsync(checkpoint, 100, token).ConfigureAwait(false);
            if (page.Rows.Count == 0) break;
            await catalog.RegisterBatchAsync(page.Rows.Select(entry =>
                new OwnWalletRegistration(Chain.Tron, entry.Address, vaultId, Reference(vaultId, entry))).ToArray(), token).ConfigureAwait(false);
            checkpoint = page.Rows[^1].Id;
            await store.SaveCatalogSyncAsync(catalogId, checkpoint, token).ConfigureAwait(false);
            await report("preparing", total, lastAddress, false).ConfigureAwait(false);
        }
        await report("ready", total, lastAddress, true).ConfigureAwait(false);
        while (true)
        {
            token.ThrowIfCancellationRequested(); checkDisk(); failure("VaultUnavailable");
            var generated = new List<GeneratedTronWallet>(WalletGenerationProtocol.BatchSize);
            IReadOnlyList<PlainWalletEntry> saved;
            try
            {
                for (var index = 0; index < WalletGenerationProtocol.BatchSize; index++)
                { token.ThrowIfCancellationRequested(); generated.Add(TronWalletGenerator.Generate()); }
                saved = await store.SaveBatchAsync(generated.Select(wallet => new WalletVaultKey(wallet.Address, wallet.PrivateKey)).ToArray(), token).ConfigureAwait(false);
            }
            finally { foreach (var wallet in generated) wallet.Dispose(); }
            total = (await store.SummaryAsync(token).ConfigureAwait(false)).Count;
            lastAddress = (await store.LatestEntryAsync(token).ConfigureAwait(false))?.Address ?? "";
            failure("CatalogUnavailable");
            if (saved.Count > 0)
                await catalog.RegisterBatchAsync(saved.Select(entry =>
                    new OwnWalletRegistration(Chain.Tron, entry.Address, vaultId, Reference(vaultId, entry))).ToArray(), token).ConfigureAwait(false);
            if (saved.Count > 0) await store.SaveCatalogSyncAsync(catalogId, saved.Max(entry => entry.Id), token).ConfigureAwait(false);
            await report("progress", total, lastAddress, false).ConfigureAwait(false);
            await Task.Delay(WalletGenerationProtocol.BatchDelayMilliseconds, token).ConfigureAwait(false);
        }
    }

    private static string Reference(string vaultId, PlainWalletEntry entry) => $"plain:{vaultId}/key/{entry.KeyId}";
}
