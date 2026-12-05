using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlPlainWalletStoreTests
{
    [MySqlFact]
    public async Task ServicePersistsExactPlainKeysAndDuplicateRegistrationKeepsIdentityAndCount()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var store = new MySqlPlainWalletStore(fixture.VaultPath);
        Assert.False(await store.HasDataAsync()); await store.InitializeAsync(); Assert.True(await store.HasDataAsync());
        using var first = TronWalletGenerator.Generate(); using var second = TronWalletGenerator.Generate();
        var rows = await store.SaveBatchAsync([new(first.Address, first.PrivateKey), new(second.Address, second.PrivateKey)]);
        Assert.Equal(2, rows.Count); Assert.Equal(2, (await store.SummaryAsync()).Count);
        Assert.All(rows, entry => Assert.True(Guid.TryParseExact(entry.KeyId, "N", out var id) && entry.KeyId == id.ToString("N")));
        using (var native = fixture.OpenNative(RelationalStoreRole.PlainVault))
        using (var command = native.CreateCommand())
        {
            command.CommandText = "SELECT PrivateKeyHex FROM PlainWallets WHERE KeyId=@id";
            command.Parameters.AddWithValue("@id", rows[0].KeyId);
            AssertStoredKey(first.Address, first.PrivateKey, Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture)!);
        }
        AssertStoredKey(second.Address, second.PrivateKey, await store.ReadPrivateKeyHexAsync(rows[1].KeyId));
        var repeated = Assert.Single(await store.SaveBatchAsync([new(first.Address, first.PrivateKey)]));
        Assert.Equal(rows[0], repeated); Assert.Equal(2, (await store.SummaryAsync()).Count);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveBatchAsync([new(first.Address, second.PrivateKey)]));
        Assert.Equal(2, (await store.SummaryAsync()).Count);
        Assert.False(File.Exists(fixture.VaultPath));
    }

    [MySqlFact]
    public async Task MaximumBatchAndMixedRetryPreserveInputOrderLongIdsAndCheckpoint()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var store = new MySqlPlainWalletStore(fixture.VaultPath); await store.InitializeAsync();
        using (var native = fixture.OpenNative(RelationalStoreRole.PlainVault))
        using (var command = native.CreateCommand())
        {
            command.CommandText = "ALTER TABLE PlainWallets AUTO_INCREMENT=3000000000";
            command.ExecuteNonQuery();
        }
        var wallets = Enumerable.Range(0, 102).Select(_ => TronWalletGenerator.Generate()).ToArray();
        try
        {
            var keys = wallets.Take(100).Select(wallet => new WalletVaultKey(wallet.Address, wallet.PrivateKey)).ToArray();
            var first = await store.SaveBatchAsync(keys);
            Assert.Equal(keys.Select(key => key.Address), first.Select(entry => entry.Address));
            Assert.All(first, entry => Assert.True(entry.Id > int.MaxValue));
            Assert.Equal(100, first.Select(entry => entry.Id).Distinct().Count());
            Assert.Equal(first.Select(entry => entry.Id).Order(), first.Select(entry => entry.Id));
            var catalogId = Guid.NewGuid().ToString("N");
            await store.SaveCatalogSyncAsync(catalogId, first[^1].Id);

            var mixed = new[] { wallets[99], wallets[100], wallets[0], wallets[101] };
            var repeated = await store.SaveBatchAsync(mixed.Select(wallet => new WalletVaultKey(wallet.Address, wallet.PrivateKey)).ToArray());
            Assert.Equal(mixed.Select(wallet => wallet.Address), repeated.Select(entry => entry.Address));
            Assert.Equal(first[99], repeated[0]); Assert.Equal(first[0], repeated[2]);
            Assert.True(repeated[1].Id > first[^1].Id); Assert.True(repeated[3].Id > repeated[1].Id);
            Assert.Equal(102, (await store.SummaryAsync()).Count);
            AssertStoredKey(wallets[100].Address, wallets[100].PrivateKey, await store.ReadPrivateKeyHexAsync(repeated[1].KeyId));
            await store.SaveCatalogSyncAsync(catalogId, repeated[^1].Id);
            Assert.Equal(repeated[^1].Id, await store.ReadCatalogSyncAsync(catalogId));

            var page = await store.ReadPageAsync(pageSize: 100);
            Assert.Equal(first, page.Rows); Assert.Equal(first[^1].Id, page.NextCursor);
            var last = await store.ReadPageAsync(page.NextCursor);
            Assert.Equal(new[] { repeated[1], repeated[3] }, last.Rows); Assert.Null(last.NextCursor);
            var retried = await store.SaveBatchAsync(keys);
            Assert.Equal(first, retried); Assert.Equal(102, (await store.SummaryAsync()).Count);
        }
        finally { foreach (var wallet in wallets) wallet.Dispose(); }
    }

    [MySqlFact]
    public async Task DatabaseRejectingSecondRowRollsBackWholeBatchAndRetryReadsActualIds()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var store = new MySqlPlainWalletStore(fixture.VaultPath); await store.InitializeAsync();
        using var first = TronWalletGenerator.Generate(); using var second = TronWalletGenerator.Generate();
        // A trigger scoped to this disposable fixture rejects only the second insert of each connection.
        using var native = fixture.OpenNative(RelationalStoreRole.PlainVault);
        using var command = native.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_second_fixture_wallet BEFORE INSERT ON PlainWallets FOR EACH ROW
            BEGIN
                SET @fixture_wallet_inserts = COALESCE(@fixture_wallet_inserts, 0) + 1;
                IF @fixture_wallet_inserts = 2 THEN
                    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Isolated fixture rejects the second wallet';
                END IF;
            END
            """;
        command.ExecuteNonQuery();
        var keys = new[] { new WalletVaultKey(first.Address, first.PrivateKey), new WalletVaultKey(second.Address, second.PrivateKey) };
        await Assert.ThrowsAsync<MySqlException>(() => store.SaveBatchAsync(keys));
        Assert.Equal(0, (await store.SummaryAsync()).Count); Assert.Empty((await store.ReadPageAsync()).Rows);
        command.CommandText = "DROP TRIGGER reject_second_fixture_wallet"; command.ExecuteNonQuery();

        var saved = await store.SaveBatchAsync(keys);
        Assert.Equal(2, saved.Count); Assert.Equal(2, (await store.SummaryAsync()).Count);
        Assert.Equal(saved, (await store.ReadPageAsync()).Rows);
        Assert.Equal(first.Address, saved[0].Address); Assert.Equal(second.Address, saved[1].Address);
        AssertStoredKey(first.Address, first.PrivateKey, await store.ReadPrivateKeyHexAsync(saved[0].KeyId));
        AssertStoredKey(second.Address, second.PrivateKey, await store.ReadPrivateKeyHexAsync(saved[1].KeyId));
    }

    [MySqlFact]
    public async Task ConflictingStoredPrivateKeyRejectsEntireMixedBatch()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var store = new MySqlPlainWalletStore(fixture.VaultPath); await store.InitializeAsync();
        using var first = TronWalletGenerator.Generate(); using var second = TronWalletGenerator.Generate();
        var existing = Assert.Single(await store.SaveBatchAsync([new(first.Address, first.PrivateKey)]));
        using var native = fixture.OpenNative(RelationalStoreRole.PlainVault);
        using var command = native.CreateCommand();
        command.CommandText = "UPDATE PlainWallets SET PrivateKeyHex=@key WHERE KeyId=@id";
        command.Parameters.AddWithValue("@id", existing.KeyId);
        command.Parameters.AddWithValue("@key", Convert.ToHexString(second.PrivateKey).ToLowerInvariant());
        Assert.Equal(1, command.ExecuteNonQuery());
        var keys = new[] { new WalletVaultKey(second.Address, second.PrivateKey), new WalletVaultKey(first.Address, first.PrivateKey) };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveBatchAsync(keys));
        Assert.Equal(1, (await store.SummaryAsync()).Count); Assert.Equal(existing, Assert.Single((await store.ReadPageAsync()).Rows));

        command.Parameters["@key"].Value = Convert.ToHexString(first.PrivateKey).ToLowerInvariant();
        Assert.Equal(1, command.ExecuteNonQuery());
        var saved = await store.SaveBatchAsync(keys);
        Assert.Equal(2, saved.Count); Assert.Equal(existing, saved[1]); Assert.Equal(2, (await store.SummaryAsync()).Count);
        AssertStoredKey(second.Address, second.PrivateKey, await store.ReadPrivateKeyHexAsync(saved[0].KeyId));
    }

    [MySqlFact]
    public async Task CancellationDuringServerRowLockRollsBackAndReleasesWriterForRetry()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var store = new MySqlPlainWalletStore(fixture.VaultPath); await store.InitializeAsync();
        using var wallet = TronWalletGenerator.Generate();
        using var blocker = fixture.OpenNative(RelationalStoreRole.PlainVault);
        using var transaction = blocker.BeginTransaction();
        using (var command = blocker.CreateCommand())
        {
            command.Transaction = transaction; command.CommandText = "SELECT VaultId FROM PlainWalletState WHERE Singleton=1 FOR UPDATE";
            Assert.NotNull(command.ExecuteScalar());
        }
        using var cancellation = new CancellationTokenSource();
        var pending = store.SaveBatchAsync([new(wallet.Address, wallet.PrivateKey)], cancellation.Token);
        try
        {
            using var probe = fixture.OpenNative(RelationalStoreRole.PlainVault); using var command = probe.CreateCommand();
            var lockName = "usdtobs:writer:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(probe.Database)))[..40];
            command.CommandText = "SELECT IS_USED_LOCK(@name)"; command.Parameters.AddWithValue("@name", lockName);
            var timer = Stopwatch.StartNew();
            while (true)
            {
                var owner = command.ExecuteScalar();
                if (owner is not null and not DBNull) break;
                if (pending.IsCompleted) await pending;
                if (timer.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("The isolated fixture writer did not start.");
                await Task.Delay(20);
            }
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            cancellation.Cancel(); transaction.Rollback();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
        }
        Assert.Equal(0, (await store.SummaryAsync()).Count); Assert.Empty((await store.ReadPageAsync()).Rows);
        Assert.Single(await store.SaveBatchAsync([new(wallet.Address, wallet.PrivateKey)]));
        Assert.Equal(1, (await store.SummaryAsync()).Count);
    }

    [MySqlFact]
    public async Task ServerGenerationLeaseBlocksOtherWritersWhilePublicReadsContinue()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var first = new MySqlPlainWalletStore(fixture.VaultPath); var other = new MySqlPlainWalletStore(fixture.VaultPath);
        await first.InitializeAsync(); using var wallet = TronWalletGenerator.Generate();
        await using var lease = await first.AcquireGenerationLeaseAsync();
        Assert.Equal(0, (await other.SummaryAsync()).Count); Assert.Empty((await other.ReadPageAsync()).Rows);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.SaveBatchAsync([new(wallet.Address, wallet.PrivateKey)]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.AcquireGenerationLeaseAsync());
        Assert.Equal(0, (await other.SummaryAsync()).Count);
        await lease.DisposeAsync();
        Assert.Single(await other.SaveBatchAsync([new(wallet.Address, wallet.PrivateKey)]));
        Assert.Equal(1, (await first.SummaryAsync()).Count);
    }

    [MySqlFact]
    public async Task BackupRequiresStoppedGenerationAndContainsPlainKeysWithoutAnyPassword()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var store = new MySqlPlainWalletStore(fixture.VaultPath); await store.InitializeAsync();
        using var wallet = TronWalletGenerator.Generate(); var entry = Assert.Single(await store.SaveBatchAsync([new(wallet.Address, wallet.PrivateKey)]));
        var identity = (await store.SummaryAsync()).VaultId;
        await using var lease = await store.AcquireGenerationLeaseAsync();
        var blocked = Path.Combine(fixture.Root, "blocked-plain.db");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new MySqlPlainWalletStore(fixture.VaultPath).BackupAsync(blocked));
        Assert.False(File.Exists(blocked)); await lease.DisposeAsync();
        var backup = Path.Combine(fixture.Root, "plain-wallet-backup.db"); await store.BackupAsync(backup);
        using var sqlite = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); sqlite.Open();
        using (var command = sqlite.CreateCommand())
        {
            command.CommandText = "PRAGMA application_id"; Assert.Equal(0x57504C4E, Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture));
            command.CommandText = "SELECT VaultId FROM PlainWalletState WHERE Singleton=1"; Assert.Equal(identity, command.ExecuteScalar());
            command.CommandText = "SELECT KeyId,Address,PrivateKeyHex FROM PlainWallets WHERE Id=@id"; command.Parameters.AddWithValue("@id", entry.Id);
            using var reader = command.ExecuteReader(); Assert.True(reader.Read());
            Assert.Equal(entry.KeyId, reader.GetString(0)); Assert.Equal(wallet.Address, reader.GetString(1));
            AssertStoredKey(wallet.Address, wallet.PrivateKey, reader.GetString(2)); Assert.False(reader.Read());
        }
        AssertStoredKey(wallet.Address, wallet.PrivateKey, await store.ReadPrivateKeyHexAsync(entry.KeyId));
    }

    private static void AssertStoredKey(string address, byte[] expected, string hex)
    {
        Assert.True(hex.Length == 64 && hex == hex.ToLowerInvariant());
        var recovered = Convert.FromHexString(hex);
        try
        {
            Assert.True(CryptographicOperations.FixedTimeEquals(expected, recovered));
            Assert.Equal(address, TronWalletGenerator.DeriveAddress(recovered));
        }
        finally { CryptographicOperations.ZeroMemory(recovered); }
    }
}
