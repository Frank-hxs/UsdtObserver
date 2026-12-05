using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlMainWalletStoreTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task EncryptedConfigurationRejectsPlaintextImportBeforeOpeningAnyConnection()
    {
        var root = Path.Combine(Path.GetTempPath(), "MainWalletOfflineTests", Guid.NewGuid().ToString("N"));
        var vault = Path.Combine(root, "vault.db");
        var options = new MySqlStorageOptions("127.0.0.1", 1, "offline", "monitor", "catalog", "wallet", false);
        WalletShardRegistry.Register(options, Path.Combine(root, "monitor.db"), Path.Combine(root, "catalog.db"), vault);
        StorageRegistry.Register(vault, new MySqlTarget(RelationalStoreRole.Vault, "wallet", "Server=127.0.0.1;Port=1;User ID=offline;Connection Timeout=1"));
        try
        {
            using var wallet = TronWalletGenerator.Generate();
            var store = new MySqlMainWalletStore(vault);
            await ErrorAsync("PlaintextRequired", () => store.ImportPrivateKeyAsync("offline", wallet.PrivateKey));
            Assert.False(Directory.Exists(root));
        }
        finally { WalletShardRegistry.Remove(vault); StorageRegistry.Remove(vault); }
    }

    [Fact]
    public async Task DerivedNameCollisionDisablesOnlyMainWalletFeatureAndKeepsOriginalLayoutValid()
    {
        var root = Path.Combine(Path.GetTempPath(), "MainWalletOfflineTests", Guid.NewGuid().ToString("N"));
        var vault = Path.Combine(root, "vault.db");
        var options = new MySqlStorageOptions("127.0.0.1", 1, "offline", "wallet_main", "catalog", "wallet", true);
        MySqlWalletLayout.Validate(options); Assert.Equal(3, MySqlWalletLayout.EnumerateTargets(options).Count);
        WalletShardRegistry.Register(options, Path.Combine(root, "monitor.db"), Path.Combine(root, "catalog.db"), vault);
        StorageRegistry.Register(vault, new MySqlTarget(RelationalStoreRole.PlainVault, "wallet", "Server=127.0.0.1;Port=1;User ID=offline;Connection Timeout=1"));
        try
        {
            using var wallet = TronWalletGenerator.Generate();
            var store = new MySqlMainWalletStore(vault);
            await ErrorAsync("DatabaseNameConflict", () => store.ImportPrivateKeyAsync("offline", wallet.PrivateKey));
            await ErrorAsync("DatabaseNameConflict", () => store.ReadPageAsync());
            Assert.True(StorageRegistry.TryGet(vault, out var target)); Assert.Equal(RelationalStoreRole.PlainVault, target!.Role);
            Assert.False(Directory.Exists(root));
        }
        finally { WalletShardRegistry.Remove(vault); StorageRegistry.Remove(vault); }
    }

    [MySqlFact]
    public async Task ReadingAbsentOptionalStoreIsReadOnlyAndDoesNotChangeMandatorySchemas()
    {
        await using var fixture = await CreateAsync();
        var before = await CountsAsync(fixture);
        var store = new MySqlMainWalletStore(fixture.VaultPath);
        var page = await store.ReadPageAsync();
        Assert.False(page.IsInitialized); Assert.Empty(page.Rows); Assert.Null(page.NextCursor);
        Assert.Contains(fixture.MainWalletDatabase, store.DatabaseLocation);
        Assert.False(await MainDatabaseExistsAsync(fixture));
        Assert.Equal(before, await CountsAsync(fixture));
        fixture.Monitor.ValidateIntegrity();
    }

    [MySqlFact]
    public async Task PrivateImportsPersistWithPublicMetadataWithoutChangingGeneratedWallets()
    {
        await using var fixture = await CreateAsync();
        var before = await CountsAsync(fixture);
        using var owned = TronWalletGenerator.Generate(); using var second = TronWalletGenerator.Generate();
        var inputCopy = owned.PrivateKey.ToArray();
        try
        {
            var store = new MySqlMainWalletStore(fixture.VaultPath);
            var privateEntry = await store.ImportPrivateKeyAsync("经营主钱包", owned.PrivateKey);
            var secondEntry = await store.ImportPrivateKeyAsync("备用主钱包", second.PrivateKey);
            Assert.True(CryptographicOperations.FixedTimeEquals(inputCopy, owned.PrivateKey));
            Assert.Equal(owned.Address, privateEntry.Address); Assert.Equal(Chain.Tron, privateEntry.Chain);
            Assert.Equal("经营主钱包", privateEntry.Label); Assert.True(privateEntry.HasPrivateKey); Assert.True(privateEntry.ImportedUtc > 0);
            Assert.Equal(second.Address, secondEntry.Address); Assert.True(secondEntry.HasPrivateKey);
            Assert.NotEqual(privateEntry.Id, secondEntry.Id);
            var reloaded = new MySqlMainWalletStore(fixture.VaultPath);
            var first = await reloaded.ReadPageAsync(pageSize: 1);
            Assert.True(first.IsInitialized); Assert.Equal(privateEntry, Assert.Single(first.Rows)); Assert.Equal(privateEntry.Id, first.NextCursor);
            var last = await reloaded.ReadPageAsync(first.NextCursor, 1);
            Assert.Equal(secondEntry, Assert.Single(last.Rows)); Assert.Null(last.NextCursor);
            Assert.Equal(before, await CountsAsync(fixture));
            Assert.False(File.Exists(fixture.VaultPath)); Assert.False(File.Exists(fixture.CatalogPath));
            using var native = fixture.OpenMainWalletNative();
            MySqlSchema.VerifyManagedStructure(native, RelationalStoreRole.MainWallet);
            using var query = native.CreateCommand();
            query.CommandText = "SELECT PrivateKeyHex FROM MainWallets WHERE Address=@address";
            query.Parameters.AddWithValue("@address", owned.Address);
            AssertStoredKey(owned.PrivateKey, query.ExecuteScalar());
            query.Parameters["@address"].Value = second.Address;
            AssertStoredKey(second.PrivateKey, query.ExecuteScalar());
            // A failed assertion must never format a key value into the test runner's output.
            Assert.False(JsonSerializer.Serialize(first).Contains(Convert.ToHexString(owned.PrivateKey), StringComparison.OrdinalIgnoreCase));
            foreach (var shard in fixture.Set.Shards)
            {
                Assert.Null(await shard.Catalog.FindAsync(Chain.Tron, owned.Address));
                Assert.Null(await shard.Catalog.FindAsync(Chain.Tron, second.Address));
            }
        }
        finally { CryptographicOperations.ZeroMemory(inputCopy); }
    }

    [MySqlFact]
    public async Task InvalidInputAndCancellationDoNotCreateOptionalDatabase()
    {
        await using var fixture = await CreateAsync();
        var store = new MySqlMainWalletStore(fixture.VaultPath);
        using var valid = TronWalletGenerator.Generate();
        await ErrorAsync("InvalidLabel", () => store.ImportPrivateKeyAsync(new string('x', 129), valid.PrivateKey));
        await ErrorAsync("InvalidPrivateKey", () => store.ImportPrivateKeyAsync("short", new byte[31]));
        await ErrorAsync("InvalidPrivateKey", () => store.ImportPrivateKeyAsync("zero", new byte[32]));
        var outOfRange = Enumerable.Repeat((byte)255, 32).ToArray();
        try { await ErrorAsync("InvalidPrivateKey", () => store.ImportPrivateKeyAsync("outside range", outOfRange)); }
        finally { CryptographicOperations.ZeroMemory(outOfRange); }
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ImportPrivateKeyAsync("cancelled", valid.PrivateKey, cancellation.Token));
        Assert.False(await MainDatabaseExistsAsync(fixture));
        Assert.All(await CountsAsync(fixture), count => Assert.Equal(0, count));
    }

    [MySqlFact]
    public async Task DuplicatePrivateImportCannotReplaceExistingMetadata()
    {
        await using var fixture = await CreateAsync();
        using var wallet = TronWalletGenerator.Generate();
        var store = new MySqlMainWalletStore(fixture.VaultPath);
        var original = await store.ImportPrivateKeyAsync("original", wallet.PrivateKey);
        await ErrorAsync("AlreadyImported", () => store.ImportPrivateKeyAsync("replacement key", wallet.PrivateKey));
        Assert.Equal(original, Assert.Single((await store.ReadPageAsync()).Rows));
        using var native = fixture.OpenMainWalletNative(); using var query = native.CreateCommand();
        query.CommandText = "SELECT PrivateKeyHex FROM MainWallets WHERE Id=@id"; query.Parameters.AddWithValue("@id", original.Id);
        AssertStoredKey(wallet.PrivateKey, query.ExecuteScalar());
    }

    [MySqlFact]
    public async Task GeneratedWalletInLegacyShardAndCatalogOnlyAddressInOtherShardBothPreventImport()
    {
        await using var fixture = await CreateAsync();
        var shards = fixture.Set.Shards;
        using var generated = GenerateOutsideShardZero(shards.Count); using var catalogOnly = TronWalletGenerator.Generate();
        var existing = Assert.Single(await shards[0].Wallet.SaveBatchAsync([new(generated.Address, generated.PrivateKey)]));
        var vaultId = (await shards[0].Wallet.SummaryAsync()).VaultId;
        await shards[0].Catalog.RegisterBatchAsync([new(Chain.Tron, generated.Address, vaultId, $"plain:{vaultId}/key/{existing.KeyId}")]);
        await shards[^1].Catalog.RegisterBatchAsync([new(Chain.Tron, catalogOnly.Address, "fixture", "fixture:catalog-only")]);
        var before = await CountsAsync(fixture);
        var store = new MySqlMainWalletStore(fixture.VaultPath);
        await ErrorAsync("GeneratedWalletConflict", () => store.ImportPrivateKeyAsync("existing generated", generated.PrivateKey));
        await ErrorAsync("GeneratedWalletConflict", () => store.ImportPrivateKeyAsync("catalog only", catalogOnly.PrivateKey));
        Assert.Empty((await store.ReadPageAsync()).Rows);
        Assert.Equal(before, await CountsAsync(fixture));
        Assert.Equal(existing, Assert.Single((await shards[0].Wallet.ReadPageAsync()).Rows));
    }

    [MySqlFact]
    public async Task ImportedAddressRejectsEntireGeneratedBatchInEveryShard()
    {
        await using var fixture = await CreateAsync();
        using var main = TronWalletGenerator.Generate(); using var other = TronWalletGenerator.Generate();
        var store = new MySqlMainWalletStore(fixture.VaultPath);
        var imported = await store.ImportPrivateKeyAsync("main", main.PrivateKey);
        foreach (var shard in fixture.Set.Shards)
            await ErrorAsync("MainWalletConflict", () => shard.Wallet.SaveBatchAsync([new(other.Address, other.PrivateKey), new(main.Address, main.PrivateKey)]));
        Assert.All(await CountsAsync(fixture), count => Assert.Equal(0, count));
        Assert.Equal(imported, Assert.Single((await store.ReadPageAsync()).Rows));
        var destination = fixture.Set.Shards[MySqlWalletShardSet.RouteAddress(other.Address, fixture.Options.WalletShardCount)].Wallet;
        Assert.Single(await destination.SaveBatchAsync([new(other.Address, other.PrivateKey)]));
        Assert.Equal(1, (await destination.SummaryAsync()).Count);
    }

    [MySqlFact]
    public async Task ActiveGenerationLeaseRejectsImportAndReleasesPartialLeaseAcquisitionsForRetry()
    {
        await using var fixture = await CreateAsync();
        using var main = TronWalletGenerator.Generate();
        var store = new MySqlMainWalletStore(fixture.VaultPath);
        // Hold only a later shard: the importer must release any earlier leases when it fails.
        await using (await fixture.Set.Shards[^1].Wallet.AcquireGenerationLeaseAsync())
            await ErrorAsync("GenerationBusy", () => store.ImportPrivateKeyAsync("busy", main.PrivateKey));
        Assert.All(await CountsAsync(fixture), count => Assert.Equal(0, count));
        Assert.Equal(main.Address, (await store.ImportPrivateKeyAsync("retry", main.PrivateKey)).Address);
        await using var generation = await fixture.Set.AcquireGenerationLeasesAsync();
    }

    [MySqlFact]
    public async Task ForeignMainSchemaIsNotAdoptedAndMonitorContinuesCommitting()
    {
        await using var fixture = await CreateAsync();
        await CreateEmptyMainDatabaseAsync(fixture);
        using (var native = fixture.OpenMainWalletNative())
        using (var command = native.CreateCommand())
        {
            command.CommandText = "CREATE TABLE PreserveMe (Id BIGINT PRIMARY KEY) ENGINE=InnoDB; INSERT INTO PreserveMe VALUES(7)";
            command.ExecuteNonQuery();
        }
        using var wallet = TronWalletGenerator.Generate();
        var store = new MySqlMainWalletStore(fixture.VaultPath);
        await ErrorAsync("SchemaRejected", () => store.ImportPrivateKeyAsync("foreign", wallet.PrivateKey));
        await ErrorAsync("SchemaRejected", () => store.ReadPageAsync());
        var watch = Watch(); await fixture.Monitor.AddAsync(watch); await fixture.Monitor.SetAutoStartAsync(true);
        await CommitAndReadAsync(fixture.Monitor, watch, 100);
        Assert.True(fixture.Monitor.AutoStart); Assert.True(Assert.Single(fixture.Monitor.Configs()).Enabled);
        fixture.Monitor.ValidateIntegrity();
        using var nativeAfter = fixture.OpenMainWalletNative(); using var check = nativeAfter.CreateCommand();
        check.CommandText = "SELECT Id FROM PreserveMe"; Assert.Equal(7L, Convert.ToInt64(check.ExecuteScalar()));
        check.CommandText = "SELECT COUNT(*) FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE()";
        Assert.Equal(1L, Convert.ToInt64(check.ExecuteScalar()));
    }

    [MySqlFact]
    public async Task CancelledBlockedMainImportRollsBackWhileMonitoringCommitsAndThenAllowsRetry()
    {
        await using var fixture = await CreateAsync();
        using var first = TronWalletGenerator.Generate(); using var second = TronWalletGenerator.Generate();
        var store = new MySqlMainWalletStore(fixture.VaultPath);
        var saved = await store.ImportPrivateKeyAsync("first", first.PrivateKey);
        var watch = Watch(); await fixture.Monitor.AddAsync(watch); await fixture.Monitor.SetAutoStartAsync(true);
        await CommitAndReadAsync(fixture.Monitor, watch, 100);
        using var blocker = fixture.OpenMainWalletNative(); using var transaction = blocker.BeginTransaction();
        using (var command = blocker.CreateCommand())
        {
            command.Transaction = transaction; command.CommandText = "SELECT Id FROM MainWallets ORDER BY Id FOR UPDATE";
            using var rows = command.ExecuteReader(); while (rows.Read()) { }
        }
        using var cancellation = new CancellationTokenSource();
        var pending = store.ImportPrivateKeyAsync("blocked", second.PrivateKey, cancellation.Token);
        try
        {
            await WaitForRowWaitAsync(fixture, blocker, pending);
            await CommitAndReadAsync(fixture.Monitor, watch, 101);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Deadline));
        }
        finally
        {
            cancellation.Cancel(); transaction.Rollback();
            try { await pending.WaitAsync(Deadline); } catch (OperationCanceledException) { }
        }
        Assert.Equal(saved, Assert.Single((await store.ReadPageAsync()).Rows));
        Assert.Equal(second.Address, (await store.ImportPrivateKeyAsync("retry", second.PrivateKey)).Address);
        Assert.Equal(101, fixture.Monitor.Position(watch.Id).Height);
        Assert.True(fixture.Monitor.AutoStart); fixture.Monitor.ValidateIntegrity();
    }

    [MySqlFact]
    public async Task MissingMainPrivilegesFailClosedWhileMonitorWorksAndManagedMainNeedsNoDdlGrants()
    {
        await using var fixture = await CreateAsync();
        using var initial = TronWalletGenerator.Generate(); using var next = TronWalletGenerator.Generate();
        using var generated = TronWalletGenerator.Generate();
        await new MySqlMainWalletStore(fixture.VaultPath).ImportPrivateKeyAsync("existing", initial.PrivateKey);
        var originalProfile = await File.ReadAllBytesAsync(fixture.ProfilePath);
        var user = "obs_main_" + Guid.NewGuid().ToString("N")[..16];
        var password = Encoding.UTF8.GetBytes("Fixture!Aa1-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));
        var created = false;
        try
        {
            using (var native = fixture.OpenNative(RelationalStoreRole.Monitor))
            using (var command = native.CreateCommand())
            {
                command.CommandText = "CREATE USER '" + user + "'@'localhost' IDENTIFIED BY @password";
                command.Parameters.AddWithValue("@password", Encoding.UTF8.GetString(password));
                command.ExecuteNonQuery(); created = true; command.Parameters.Clear();
                foreach (var target in MySqlWalletLayout.EnumerateTargets(fixture.Options))
                {
                    command.CommandText = "GRANT SELECT,INSERT,UPDATE,DELETE ON " + MySqlSchema.Quote(target.Database) + ".* TO '" + user + "'@'localhost'";
                    command.ExecuteNonQuery();
                }
            }
            MySqlStorageConfiguration.Save(fixture.ProfilePath, fixture.Options with { UserId = user }, password);
            MySqlStorageConfiguration.Load(fixture.ProfilePath, fixture.MonitorPath, fixture.CatalogPath, fixture.VaultPath);
            var store = new MySqlMainWalletStore(fixture.VaultPath);
            await ErrorAsync("PermissionDenied", () => store.ReadPageAsync());
            await ErrorAsync("PermissionDenied", () => store.ImportPrivateKeyAsync("denied", next.PrivateKey));
            await ErrorAsync("PermissionDenied", () => fixture.Set.Shards[^1].Wallet.SaveBatchAsync([new(generated.Address, generated.PrivateKey)]));
            Assert.All(await CountsAsync(fixture), count => Assert.Equal(0, count));
            var watch = Watch(); await fixture.Monitor.AddAsync(watch); await fixture.Monitor.SetAutoStartAsync(true);
            await CommitAndReadAsync(fixture.Monitor, watch, 100);
            Assert.True(fixture.Monitor.AutoStart);
            using (var native = fixture.OpenNative(RelationalStoreRole.Monitor))
            using (var command = native.CreateCommand())
            {
                command.CommandText = "GRANT SELECT,INSERT,UPDATE,DELETE ON " + MySqlSchema.Quote(fixture.MainWalletDatabase) + ".* TO '" + user + "'@'localhost'";
                command.ExecuteNonQuery();
            }
            var imported = await store.ImportPrivateKeyAsync("crud only", next.PrivateKey);
            Assert.Equal(next.Address, imported.Address); Assert.Equal(2, (await store.ReadPageAsync()).Rows.Count);
            Assert.Single(await fixture.Set.Shards[^1].Wallet.SaveBatchAsync([new(generated.Address, generated.PrivateKey)]));
            await ErrorAsync("MainWalletConflict", () => fixture.Set.Shards[0].Wallet.SaveBatchAsync([new(next.Address, next.PrivateKey)]));
            using var restricted = new MySqlConnection(new MySqlConnectionStringBuilder
            {
                Server = fixture.Options.Server, Port = fixture.Options.Port, UserID = user,
                Password = Encoding.UTF8.GetString(password), Database = fixture.MainWalletDatabase,
                SslMode = MySqlSslMode.Required, Pooling = false
            }.ConnectionString);
            restricted.Open(); using var ddl = restricted.CreateCommand();
            ddl.CommandText = "CREATE TABLE MustRemainForbidden(Id BIGINT PRIMARY KEY) ENGINE=InnoDB";
            Assert.Equal(1142, Assert.Throws<MySqlException>(() => ddl.ExecuteNonQuery()).Number);
            await CommitAndReadAsync(fixture.Monitor, watch, 101);
            fixture.Monitor.ValidateIntegrity();
        }
        finally
        {
            try
            {
                await File.WriteAllBytesAsync(fixture.ProfilePath, originalProfile);
                MySqlStorageConfiguration.Load(fixture.ProfilePath, fixture.MonitorPath, fixture.CatalogPath, fixture.VaultPath);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(password);
                if (created)
                {
                    using var native = fixture.OpenNative(RelationalStoreRole.Monitor); using var command = native.CreateCommand();
                    command.CommandText = "DROP USER '" + user + "'@'localhost'"; command.ExecuteNonQuery();
                }
            }
        }
    }

    [MySqlFact]
    public async Task IndependentBackupPreservesPrivateKeysAndLongIdsWithoutReplacingExistingFile()
    {
        await using var fixture = await CreateAsync();
        var store = new MySqlMainWalletStore(fixture.VaultPath);
        await ErrorAsync("NotInitialized", () => store.BackupAsync(Path.Combine(fixture.Root, "absent.db")));
        using var first = TronWalletGenerator.Generate(); using var second = TronWalletGenerator.Generate();
        var firstEntry = await store.ImportPrivateKeyAsync("first", first.PrivateKey);
        using (var native = fixture.OpenMainWalletNative())
        using (var command = native.CreateCommand())
        {
            command.CommandText = "ALTER TABLE MainWallets AUTO_INCREMENT=3000000000"; command.ExecuteNonQuery();
        }
        var keyEntry = await store.ImportPrivateKeyAsync("key", second.PrivateKey);
        Assert.True(keyEntry.Id > int.MaxValue);
        var target = Path.Combine(fixture.Root, "main-wallet-backup.db");
        await store.BackupAsync(target);
        var before = SHA256.HashData(await File.ReadAllBytesAsync(target));
        await Assert.ThrowsAnyAsync<Exception>(() => store.BackupAsync(target));
        var after = SHA256.HashData(await File.ReadAllBytesAsync(target));
        Assert.True(CryptographicOperations.FixedTimeEquals(before, after));
        using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        backup.Open(); using var query = backup.CreateCommand();
        query.CommandText = "SELECT Id,Address,PrivateKeyHex FROM MainWallets ORDER BY Id";
        using var rows = query.ExecuteReader();
        Assert.True(rows.Read()); Assert.Equal(firstEntry.Id, rows.GetInt64(0)); Assert.Equal(first.Address, rows.GetString(1)); AssertStoredKey(first.PrivateKey, rows.GetValue(2));
        Assert.True(rows.Read()); Assert.Equal(keyEntry.Id, rows.GetInt64(0)); Assert.Equal(second.Address, rows.GetString(1)); AssertStoredKey(second.PrivateKey, rows.GetValue(2));
        Assert.False(rows.Read());
        Assert.All(await CountsAsync(fixture), count => Assert.Equal(0, count));
    }

    private static async Task<MySqlShardFixture> CreateAsync()
    {
        var fixture = await MySqlShardFixture.CreateAsync();
        try { await fixture.ReserveMainWalletDatabaseAsync(); return fixture; }
        catch { await fixture.DisposeAsync(); throw; }
    }

    private static async Task ErrorAsync(string code, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<MainWalletException>(action);
        Assert.Equal(code, error.Code);
    }

    private static async Task<long[]> CountsAsync(MySqlShardFixture fixture)
    {
        List<long> result = [];
        foreach (var shard in fixture.Set.Shards)
        {
            result.Add((await shard.Wallet.SummaryAsync()).Count);
            result.Add((await shard.Catalog.SummaryAsync()).Count);
        }
        return result.ToArray();
    }

    private static async Task<bool> MainDatabaseExistsAsync(MySqlShardFixture fixture)
    {
        await using var server = fixture.CreateConnection(""); await server.OpenAsync();
        await using var query = server.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM information_schema.schemata WHERE SCHEMA_NAME=@name";
        query.Parameters.AddWithValue("@name", fixture.MainWalletDatabase);
        return Convert.ToInt64(await query.ExecuteScalarAsync()) != 0;
    }

    private static async Task CreateEmptyMainDatabaseAsync(MySqlShardFixture fixture)
    {
        await using var server = fixture.CreateConnection(""); await server.OpenAsync();
        await using var create = server.CreateCommand();
        create.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(fixture.MainWalletDatabase) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
        await create.ExecuteNonQueryAsync();
    }

    private static GeneratedTronWallet GenerateOutsideShardZero(int shardCount)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var wallet = TronWalletGenerator.Generate();
            if (MySqlWalletShardSet.RouteAddress(wallet.Address, shardCount) != 0) return wallet;
            wallet.Dispose();
        }
        throw new InvalidOperationException("Could not generate an isolated routing sample.");
    }

    private static void AssertStoredKey(byte[] expected, object? stored)
    {
        Assert.True(stored is string { Length: 64 });
        var decoded = Convert.FromHexString((string)stored!);
        try { Assert.True(CryptographicOperations.FixedTimeEquals(expected, decoded)); }
        finally { CryptographicOperations.ZeroMemory(decoded); }
    }

    private static MonitorConfig Watch() => new("main-wallet-isolation", "主钱包隔离", Chain.Ethereum,
        "https://example.invalid", "0x" + new string('a', 40), "0x" + new string('b', 40), 6, 100);

    private static async Task CommitAndReadAsync(ObserverStore monitor, MonitorConfig watch, long height)
    {
        var hash = "main-isolation-" + height.ToString(CultureInfo.InvariantCulture);
        var timestamp = height * 1000;
        var transfer = new Transfer($"{watch.Id}:{hash}:0", watch.Id, height, $"h{height}", hash, 0,
            watch.Address, "0x" + new string('c', 40), "1000000", timestamp);
        await monitor.CommitAsync(watch, new(height, $"h{height}", $"h{height - 1}", timestamp, [transfer]), default).WaitAsync(Deadline);
        Assert.Contains(await Task.Run(() => monitor.Recent()).WaitAsync(Deadline), row => row.Hash == hash);
        Assert.Equal(height, monitor.Position(watch.Id).Height);
    }

    private static async Task WaitForRowWaitAsync(MySqlShardFixture fixture, MySqlConnection blocker, Task pending)
    {
        using var probe = fixture.OpenNative(RelationalStoreRole.Monitor); using var command = probe.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM performance_schema.data_lock_waits AS waits
            JOIN performance_schema.threads AS blocker ON blocker.THREAD_ID=waits.BLOCKING_THREAD_ID
            WHERE blocker.PROCESSLIST_ID=@blocker
            """;
        command.Parameters.AddWithValue("@blocker", blocker.ServerThread);
        using var timeout = new CancellationTokenSource(Deadline); var elapsed = Stopwatch.StartNew();
        while (Convert.ToInt64(await command.ExecuteScalarAsync(timeout.Token), CultureInfo.InvariantCulture) == 0)
        {
            if (pending.IsCompleted) { await pending; throw new InvalidOperationException("The isolated import completed before its expected row lock."); }
            if (elapsed.Elapsed >= Deadline) throw new TimeoutException("The isolated import did not reach its expected row lock.");
            await Task.Delay(20, timeout.Token);
        }
        Assert.False(pending.IsCompleted);
    }
}
