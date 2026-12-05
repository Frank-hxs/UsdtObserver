using System.Diagnostics;
using System.Globalization;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlWalletConcurrencyTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static MonitorConfig Watch() => new("wallet-isolation", "钱包并发隔离", Chain.Ethereum,
        "https://example.invalid", "0x" + new string('a', 40), "0x" + new string('b', 40), 6, 100);

    [MySqlFact]
    public async Task MonitorCommitsAndReadsWhileWalletAndCatalogBatchesWaitOnIndependentRowLocks()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var monitor = fixture.Monitor; monitor.Initialize();
        var watch = Watch(); await monitor.AddAsync(watch); await monitor.SetAutoStartAsync(true);
        var initialConfigs = monitor.Configs().ToArray();
        var walletStore = new MySqlPlainWalletStore(fixture.VaultPath); await walletStore.InitializeAsync();
        var catalog = fixture.Catalog; await catalog.InitializeAsync();
        var wallets = Enumerable.Range(0, 16).Select(_ => TronWalletGenerator.Generate()).ToArray();
        try
        {
            IReadOnlyList<PlainWalletEntry> saved;
            using (var blocker = fixture.OpenNative(RelationalStoreRole.PlainVault))
            using (var transaction = blocker.BeginTransaction())
            using (var cancellation = new CancellationTokenSource())
            {
                LockStateRow(blocker, transaction, "PlainWalletState");
                var pending = walletStore.SaveBatchAsync(Keys(wallets), cancellation.Token);
                try
                {
                    await WaitForRowWaitAsync(fixture, blocker, pending);
                    await CommitAndReadAsync(monitor, watch, 100);
                    Assert.Equal(0, (await walletStore.SummaryAsync()).Count);
                    Assert.Empty((await walletStore.ReadPageAsync()).Rows);
                    transaction.Rollback();
                    saved = await pending.WaitAsync(Deadline);
                }
                finally
                {
                    cancellation.Cancel();
                    if (transaction.Connection != null) transaction.Rollback();
                    await ObserveCompletionAsync(pending);
                }
            }

            var vaultId = (await walletStore.SummaryAsync()).VaultId;
            var registrations = Registrations(saved, vaultId);
            using (var blocker = fixture.OpenNative(RelationalStoreRole.Catalog))
            using (var transaction = blocker.BeginTransaction())
            using (var cancellation = new CancellationTokenSource())
            {
                LockStateRow(blocker, transaction, "OwnWalletCatalogMetadata");
                var pending = catalog.RegisterBatchAsync(registrations, cancellation.Token);
                try
                {
                    await WaitForRowWaitAsync(fixture, blocker, pending);
                    await CommitAndReadAsync(monitor, watch, 101);
                    Assert.Equal(0, (await catalog.SummaryAsync()).Count);
                    Assert.Equal(saved.Count, (await walletStore.SummaryAsync()).Count);
                    transaction.Rollback();
                    Assert.Equal(saved.Count, (await pending.WaitAsync(Deadline)).Count);
                }
                finally
                {
                    cancellation.Cancel();
                    if (transaction.Connection != null) transaction.Rollback();
                    await ObserveCompletionAsync(pending);
                }
            }

            Assert.Equal(16, (await walletStore.SummaryAsync()).Count);
            Assert.Equal(16, (await catalog.SummaryAsync()).Count);
            Assert.Equal(101, monitor.Position(watch.Id).Height);
            Assert.Equal(new[] { "tx-101", "tx-100" }, monitor.Recent().Select(row => row.Hash));
            Assert.True(monitor.AutoStart); Assert.Equal(initialConfigs, monitor.Configs());
            Assert.True(Assert.Single(monitor.Configs()).Enabled);
            monitor.ValidateIntegrity();
            Assert.False(File.Exists(fixture.MonitorPath));
            Assert.False(File.Exists(fixture.CatalogPath));
            Assert.False(File.Exists(fixture.VaultPath));
        }
        finally { foreach (var wallet in wallets) wallet.Dispose(); }
    }

    [MySqlFact]
    public async Task CancellingBlockedCatalogBatchRollsBackWholeProjectionAndRetryLeavesMonitorUnchanged()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var monitor = fixture.Monitor; monitor.Initialize();
        var watch = Watch(); await monitor.AddAsync(watch); await monitor.SetAutoStartAsync(true);
        await CommitAndReadAsync(monitor, watch, 100);
        var beforeConfigs = monitor.Configs().ToArray();
        var beforePosition = monitor.Position(watch.Id);
        var beforeRows = monitor.Recent().ToArray();
        var walletStore = new MySqlPlainWalletStore(fixture.VaultPath); await walletStore.InitializeAsync();
        var catalog = fixture.Catalog; await catalog.InitializeAsync();
        var catalogId = (await catalog.SummaryAsync()).CatalogId;
        var wallets = Enumerable.Range(0, 16).Select(_ => TronWalletGenerator.Generate()).ToArray();
        try
        {
            var saved = await walletStore.SaveBatchAsync(Keys(wallets));
            var vaultId = (await walletStore.SummaryAsync()).VaultId;
            var registrations = Registrations(saved, vaultId);
            using (var blocker = fixture.OpenNative(RelationalStoreRole.Catalog))
            using (var transaction = blocker.BeginTransaction())
            using (var cancellation = new CancellationTokenSource())
            {
                LockStateRow(blocker, transaction, "OwnWalletCatalogMetadata");
                var pending = catalog.RegisterBatchAsync(registrations, cancellation.Token);
                try
                {
                    await WaitForRowWaitAsync(fixture, blocker, pending);
                    Assert.Equal(beforeRows, await Task.Run(() => monitor.Recent().ToArray()).WaitAsync(Deadline));
                    cancellation.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Deadline));
                    // The blocked UPDATE follows the batch INSERT, so this verifies rollback of inserted rows too.
                    Assert.Equal(0, (await catalog.SummaryAsync()).Count);
                    foreach (var entry in saved)
                        Assert.Null(await catalog.FindAsync(entry.Chain, entry.Address));
                    Assert.Equal(0, await walletStore.ReadCatalogSyncAsync(catalogId));
                }
                finally
                {
                    cancellation.Cancel();
                    transaction.Rollback();
                    await ObserveCompletionAsync(pending);
                }
            }

            var registered = await catalog.RegisterBatchAsync(registrations).WaitAsync(Deadline);
            Assert.Equal(saved.Select(row => row.Address), registered.Select(row => row.Address));
            await walletStore.SaveCatalogSyncAsync(catalogId, saved.Max(row => row.Id));
            Assert.Equal(registered.ToArray(), (await catalog.RegisterBatchAsync(registrations)).ToArray());
            Assert.Equal(16, (await catalog.SummaryAsync()).Count);
            Assert.Equal(16, (await walletStore.SummaryAsync()).Count);
            Assert.Equal(saved.Max(row => row.Id), await walletStore.ReadCatalogSyncAsync(catalogId));
            Assert.Equal(beforePosition, monitor.Position(watch.Id));
            Assert.Equal(beforeRows, monitor.Recent());
            Assert.Equal(beforeConfigs, monitor.Configs());
            Assert.True(monitor.AutoStart); Assert.True(Assert.Single(monitor.Configs()).Enabled);
            monitor.ValidateIntegrity();
        }
        finally { foreach (var wallet in wallets) wallet.Dispose(); }
    }

    private static WalletVaultKey[] Keys(IEnumerable<GeneratedTronWallet> wallets) =>
        wallets.Select(wallet => new WalletVaultKey(wallet.Address, wallet.PrivateKey)).ToArray();

    private static OwnWalletRegistration[] Registrations(IEnumerable<PlainWalletEntry> saved, string vaultId) =>
        saved.Select(entry => new OwnWalletRegistration(entry.Chain, entry.Address, vaultId, $"plain:{vaultId}/key/{entry.KeyId}")).ToArray();

    private static async Task CommitAndReadAsync(ObserverStore monitor, MonitorConfig watch, long height)
    {
        var hash = "tx-" + height.ToString(CultureInfo.InvariantCulture);
        var timestamp = height * 1000;
        var transfer = new Transfer($"{watch.Id}:{hash}:0", watch.Id, height, $"h{height}", hash, 0,
            watch.Address, "0x" + new string('c', 40), "1000000", timestamp);
        await monitor.CommitAsync(watch, new(height, $"h{height}", $"h{height - 1}", timestamp, [transfer]), default).WaitAsync(Deadline);
        var rows = await Task.Run(() => monitor.Recent()).WaitAsync(Deadline);
        Assert.Contains(rows, row => row.Hash == hash);
        Assert.Equal(height, monitor.Position(watch.Id).Height);
    }

    private static void LockStateRow(MySqlConnection connection, MySqlTransaction transaction, string table)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT Singleton FROM " + MySqlSchema.Quote(table) + " WHERE Singleton=1 FOR UPDATE";
        Assert.Equal(1, Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture));
    }

    private static async Task WaitForRowWaitAsync(MySqlFixture fixture, MySqlConnection blocker, Task pending)
    {
        using var probe = fixture.OpenNative(RelationalStoreRole.Monitor);
        using var command = probe.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM performance_schema.data_lock_waits AS waits
            JOIN performance_schema.threads AS blocker ON blocker.THREAD_ID=waits.BLOCKING_THREAD_ID
            WHERE blocker.PROCESSLIST_ID=@blocker
            """;
        command.Parameters.AddWithValue("@blocker", blocker.ServerThread);
        using var timeout = new CancellationTokenSource(Deadline);
        var elapsed = Stopwatch.StartNew();
        while (Convert.ToInt64(await command.ExecuteScalarAsync(timeout.Token), CultureInfo.InvariantCulture) == 0)
        {
            if (pending.IsCompleted)
            {
                await pending;
                throw new InvalidOperationException("The isolated batch completed before reaching its expected row lock.");
            }
            if (elapsed.Elapsed >= Deadline) throw new TimeoutException("The isolated batch did not reach its expected row lock.");
            await Task.Delay(20, timeout.Token);
        }
        Assert.False(pending.IsCompleted);
    }

    private static async Task ObserveCompletionAsync(Task pending)
    {
        try { await pending.WaitAsync(Deadline); }
        catch (OperationCanceledException) { }
    }
}
