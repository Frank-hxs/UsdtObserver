using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlShardedGenerationTests
{
    [MySqlFact]
    public async Task WorkerUsesEveryShardPreservesLegacyWalletAndStopsBeforeCompleteBackup()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync();
        var set = fixture.Set;
        using var legacy = TronWalletGenerator.Generate();
        var legacyEntry = Assert.Single(await set.Shards[0].Wallet.SaveBatchAsync([new(legacy.Address, legacy.PrivateKey)]));
        // Deliberately leave the old wallet unprojected: startup must recover the per-shard checkpoint.
        var watch = Watch(); await fixture.Monitor.AddAsync(watch); await fixture.Monitor.SetAutoStartAsync(true);
        var configs = fixture.Monitor.Configs().ToArray();
        await using var process = new WalletGenerationProcess(WorkerDirectory(), fixture.VaultPath, fixture.CatalogPath,
            fixture.MonitorPath, fixture.ProfilePath);
        await process.StartWithoutPasswordAsync().WaitAsync(TimeSpan.FromSeconds(90));
        Assert.Equal(WalletGenerationState.Running, process.Snapshot.State);
        await WaitAsync(async () => (await set.SummaryAsync()).Count >= 100, process);
        await CommitAsync(fixture.Monitor, watch, 100);
        Assert.True(fixture.Monitor.AutoStart); Assert.Equal(configs, fixture.Monitor.Configs());
        var recovered = await set.Shards[0].Catalog.FindAsync(Chain.Tron, legacy.Address);
        Assert.NotNull(recovered);
        Assert.Equal(legacyEntry.KeyId, recovered.KeyReference.Split('/')[^1]);
        await process.StopAsync().WaitAsync(TimeSpan.FromSeconds(25));
        Assert.Equal(WalletGenerationState.Stopped, process.Snapshot.State);
        Assert.True(process.Snapshot.CountVerified);
        var summary = await set.SummaryAsync();
        Assert.Equal(summary.Count, process.Snapshot.SavedTotal);
        foreach (var shard in set.Shards) Assert.True((await shard.Wallet.SummaryAsync()).Count > 0);
        var backup = Path.Combine(fixture.Root, "all-wallets.wallet.zip");
        await set.BackupAsync(backup);
        using (var archive = ZipFile.OpenRead(backup))
        {
            using var manifestStream = archive.GetEntry("manifest.json")!.Open();
            using var manifest = await JsonDocument.ParseAsync(manifestStream);
            Assert.Equal("UsdtObserver.WalletShards", manifest.RootElement.GetProperty("Format").GetString());
            Assert.Equal(fixture.Options.WalletShardCount, manifest.RootElement.GetProperty("ShardCount").GetInt32());
            Assert.Equal(summary.Count, manifest.RootElement.GetProperty("SavedCount").GetInt64());
            long snapshotCount = 0;
            foreach (var shard in set.Shards)
            {
                var entry = archive.GetEntry($"shard-{shard.Index:D2}/wallet.db"); Assert.NotNull(entry);
                Assert.NotNull(archive.GetEntry($"shard-{shard.Index:D2}/catalog.db"));
                var path = Path.Combine(fixture.Root, $"verify-{shard.Index:D2}.db"); entry.ExtractToFile(path);
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                db.Open(); using var command = db.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM PlainWallets";
                snapshotCount += Convert.ToInt64(command.ExecuteScalar());
                command.CommandText = "SELECT Address,PrivateKeyHex FROM PlainWallets ORDER BY Id LIMIT 1";
                using var row = command.ExecuteReader(); Assert.True(row.Read());
                var key = Convert.FromHexString(row.GetString(1));
                try { Assert.Equal(row.GetString(0), TronWalletGenerator.DeriveAddress(key)); }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            Assert.Equal(summary.Count, snapshotCount);
        }
        Assert.Equal(summary.Count, (await set.SummaryAsync()).Count);
        await process.StartWithoutPasswordAsync().WaitAsync(TimeSpan.FromSeconds(90));
        await WaitAsync(async () => (await set.SummaryAsync()).Count > summary.Count, process);
        await process.StopAsync().WaitAsync(TimeSpan.FromSeconds(25));
        await CommitAsync(fixture.Monitor, watch, 101);
        Assert.Equal(configs, fixture.Monitor.Configs()); Assert.True(fixture.Monitor.AutoStart);
        Assert.Equal(101, fixture.Monitor.Position(watch.Id).Height);
        Assert.Empty(Directory.GetFiles(Path.Combine(fixture.Root, "data"), "*.db", SearchOption.AllDirectories));
    }

    [MySqlFact]
    public async Task BrokenWalletShardStopsOnlyWalletWorkerAndLeavesMonitoringUsable()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(shardCount: 2);
        var watch = Watch(); await fixture.Monitor.AddAsync(watch); await fixture.Monitor.SetAutoStartAsync(true);
        using (var connection = fixture.OpenNative(RelationalStoreRole.Catalog, 1))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "RENAME TABLE OwnWalletCatalogMetadata TO TestUnavailableMetadata"; command.ExecuteNonQuery();
        }
        await using var process = new WalletGenerationProcess(WorkerDirectory(), fixture.VaultPath, fixture.CatalogPath,
            fixture.MonitorPath, fixture.ProfilePath);
        try { await process.StartWithoutPasswordAsync().WaitAsync(TimeSpan.FromSeconds(90)); }
        catch (InvalidOperationException) { }
        await process.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(WalletGenerationState.Faulted, process.Snapshot.State);
        await CommitAsync(fixture.Monitor, watch, 100);
        Assert.True(fixture.Monitor.AutoStart); Assert.True(Assert.Single(fixture.Monitor.Configs()).Enabled);
        Assert.Equal(100, fixture.Monitor.Position(watch.Id).Height);
        foreach (var shard in fixture.Set.Shards) Assert.Equal(0, (await shard.Wallet.SummaryAsync()).Count);
    }

    [MySqlFact]
    public async Task BlockedShardDoesNotBlockOtherShardCommitsAndStopPreservesRecoverableKeys()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(shardCount: 4);
        var watch = Watch(); await fixture.Monitor.AddAsync(watch); await fixture.Monitor.SetAutoStartAsync(true);
        var set = fixture.Set;
        using var blocker = fixture.OpenNative(RelationalStoreRole.PlainVault);
        using var transaction = blocker.BeginTransaction();
        using (var command = blocker.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT Singleton FROM PlainWalletState WHERE Singleton=1 FOR UPDATE";
            Assert.Equal(1, Convert.ToInt32(command.ExecuteScalar()));
        }
        await using var process = new WalletGenerationProcess(WorkerDirectory(), fixture.VaultPath, fixture.CatalogPath,
            fixture.MonitorPath, fixture.ProfilePath);
        try
        {
            await process.StartWithoutPasswordAsync().WaitAsync(TimeSpan.FromSeconds(90));
            await WaitAsync(async () =>
            {
                using var probe = fixture.OpenNative(RelationalStoreRole.Monitor);
                using var command = probe.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM performance_schema.data_lock_waits w JOIN performance_schema.threads t ON t.THREAD_ID=w.BLOCKING_THREAD_ID WHERE t.PROCESSLIST_ID=@id";
                command.Parameters.AddWithValue("@id", blocker.ServerThread);
                return Convert.ToInt64(await command.ExecuteScalarAsync()) > 0 && (await set.SummaryAsync()).Count > 0;
            }, process);
            await CommitAsync(fixture.Monitor, watch, 100);
            // Cancel while the row lock is still held: shutdown must join rollback instead of waiting for its release.
            await process.StopAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Assert.Equal(WalletGenerationState.Stopped, process.Snapshot.State);
            Assert.True(process.Snapshot.CountVerified);
            Assert.Equal(0, (await set.Shards[0].Wallet.SummaryAsync()).Count);
            Assert.Equal((await set.SummaryAsync()).Count, process.Snapshot.SavedTotal);
            Assert.True(process.Snapshot.SavedTotal > 0);
        }
        finally { transaction.Rollback(); await process.StopAsync().WaitAsync(TimeSpan.FromSeconds(25)); }
        var retained = new List<(MySqlWalletShard Shard, PlainWalletEntry Entry)>();
        foreach (var shard in set.Shards)
            retained.AddRange((await shard.Wallet.ReadPageAsync(pageSize: 100)).Rows.Select(entry => (shard, entry)));
        Assert.NotEmpty(retained);
        await process.StartWithoutPasswordAsync().WaitAsync(TimeSpan.FromSeconds(90));
        foreach (var (shard, entry) in retained)
            Assert.NotNull(await shard.Catalog.FindAsync(Chain.Tron, entry.Address));
        await process.StopAsync().WaitAsync(TimeSpan.FromSeconds(25));
        await CommitAsync(fixture.Monitor, watch, 101);
        Assert.True(fixture.Monitor.AutoStart); Assert.Equal(101, fixture.Monitor.Position(watch.Id).Height);
    }

    private static string WorkerDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("USDTOBSERVER_WALLET_WORKER_DIRECTORY");
        var path = configured ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "src", "Observer.WalletWorker", "bin", "Debug", "net9.0-windows"));
        if (!File.Exists(Path.Combine(path, "Observer.WalletWorker.exe")))
            throw new InvalidOperationException("Build Observer.Desktop before running the isolated worker integration tests.");
        return path;
    }

    private static async Task WaitAsync(Func<Task<bool>> predicate, WalletGenerationProcess process)
    {
        var timer = Stopwatch.StartNew();
        while (!await predicate())
        {
            Assert.Equal(WalletGenerationState.Running, process.Snapshot.State);
            if (timer.Elapsed > TimeSpan.FromSeconds(90)) throw new TimeoutException("The isolated wallet worker made no expected progress.");
            await Task.Delay(100);
        }
    }

    private static MonitorConfig Watch() => new("shard-watch", "分库隔离测试", Chain.Ethereum,
        "https://example.invalid", "0x" + new string('a', 40), "0x" + new string('b', 40), 6, 100);

    private static async Task CommitAsync(ObserverStore monitor, MonitorConfig config, long height)
    {
        var transfer = new Transfer($"{config.Id}:{height}", config.Id, height, "h" + height,
            "tx" + height, 0, config.Address, "0x" + new string('c', 40), "1000000", height * 1000);
        await monitor.CommitAsync(config, new(height, "h" + height, "h" + (height - 1), height * 1000, [transfer]), default)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(monitor.Recent(), row => row.Hash == "tx" + height);
    }
}
