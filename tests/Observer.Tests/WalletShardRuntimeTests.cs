using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class WalletShardRuntimeTests
{
    [Theory]
    [InlineData("T9yD14Nj9j7xAB4dbGeiX9h8unkKHxuWwb", 31)]
    [InlineData("TJRabPrwbZy45sbavfcjinPJC18kjpRTv8", 5)]
    public void CompleteAddressDistributionHasStableVersionedVectors(string address, int expected)
    {
        Assert.Equal(MySqlWalletLayout.RoutingVersion, MySqlWalletShardSet.RouteVersion);
        Assert.Equal(expected, MySqlWalletShardSet.RouteAddress(address, 64));
        Assert.Equal(0, MySqlWalletShardSet.RouteAddress(address, 1));
        Assert.Equal(expected % 4, MySqlWalletShardSet.RouteAddress(address, 4));
    }

    [Fact]
    public void InvalidShardCountsAndNonAsciiAddressesAreRejected()
    {
        foreach (var count in new[] { 0, 3, 65, 128 })
            Assert.Throws<ArgumentOutOfRangeException>(() => MySqlWalletShardSet.RouteAddress("wallet", count));
        Assert.Throws<ArgumentException>(() => MySqlWalletShardSet.RouteAddress("钱包", 4));
        Assert.Throws<ArgumentException>(() => MySqlWalletShardSet.RouteAddress(" ", 4));
    }

    [Fact]
    public void PublicRegistryReplacesBothLookupsAndCanRemoveWithoutLeavingStaleCatalog()
    {
        var directory = Path.Combine(Path.GetTempPath(), "WalletShardRegistryTests", Guid.NewGuid().ToString("N"));
        var wallet = Path.Combine(directory, "wallet.db");
        var catalog = Path.Combine(directory, "catalog.db");
        var nextCatalog = Path.Combine(directory, "next-catalog.db");
        var monitor = Path.Combine(directory, "observer.db");
        var options = new MySqlStorageOptions("localhost", 3306, "test", "monitor", "catalog", "wallet", true, 4);
        try
        {
            WalletShardRegistry.Register(options, monitor, catalog, wallet);
            Assert.True(WalletShardRegistry.TryGetByVault(wallet, out var registration));
            Assert.Equal(options, registration.Options);
            Assert.Equal(Path.GetFullPath(monitor), registration.MonitoringDatabasePath);
            Assert.True(WalletShardRegistry.TryGetByCatalog(catalog, out var byCatalog));
            Assert.Same(registration, byCatalog);
            WalletShardRegistry.Register(options, monitor, nextCatalog, wallet);
            Assert.False(WalletShardRegistry.TryGetByCatalog(catalog, out _));
            Assert.True(WalletShardRegistry.TryGetByCatalog(nextCatalog, out _));
            Assert.True(WalletShardRegistry.Remove(wallet));
            Assert.False(WalletShardRegistry.TryGetByVault(wallet, out _));
            Assert.False(WalletShardRegistry.TryGetByCatalog(nextCatalog, out _));
        }
        finally { WalletShardRegistry.Remove(wallet); }
        Assert.False(Directory.Exists(directory));
    }

    [MySqlFact]
    public async Task BusyLaterShardRejectsWholeBackupAndReleasesEarlierLeasesWithoutPublishingFiles()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(shardCount: 2);
        var set = fixture.Set;
        var other = new MySqlPlainWalletStore(set.Shards[1].Wallet.DatabasePath);
        await using var busy = await other.AcquireGenerationLeaseAsync();
        var target = Path.Combine(fixture.Root, "blocked-backup.zip");
        await Assert.ThrowsAsync<InvalidOperationException>(() => set.BackupAsync(target));
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Root, ".wallet-backup-*"));
        // The coordinator may have acquired shard zero before discovering the busy shard; it must release it.
        var zero = new MySqlPlainWalletStore(set.Shards[0].Wallet.DatabasePath);
        await using var recovered = await zero.AcquireGenerationLeaseAsync();
    }

    [MySqlFact]
    public async Task AggregationKeepsLegacyShardZeroVisibleAndCannotReadOnlyTheFirstShard()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(shardCount: 2);
        var set = fixture.Set;
        using var legacy = TronWalletGenerator.Generate();
        using var second = TronWalletGenerator.Generate();
        await set.Shards[0].Wallet.SaveBatchAsync([new(legacy.Address, legacy.PrivateKey)]);
        await set.Shards[1].Wallet.SaveBatchAsync([new(second.Address, second.PrivateKey)]);
        var summary = await set.SummaryAsync();
        Assert.Equal(2, summary.Count);
        Assert.Equal((await set.Shards[0].Wallet.SummaryAsync()).VaultId, summary.VaultId);
        Assert.Contains((await set.LatestEntryAsync())!.Address, new[] { legacy.Address, second.Address });
        Assert.True(await set.HasDataAsync());
    }
}
