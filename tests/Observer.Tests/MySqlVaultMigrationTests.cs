using System.Security.Cryptography;
using System.Text;
using Observer.Core;
using Observer.Infrastructure;
using NativeSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlVaultMigrationTests
{
    private static byte[] Password() => Encoding.UTF8.GetBytes("mysql-fixture-only-wallet-password");
    private static WalletVaultKey Key(int number)
    { var bytes = SHA256.HashData(BitConverter.GetBytes(number)); return new(TronWalletGenerator.DeriveAddress(bytes), bytes); }
    private static string Reference(string vaultId, WalletVaultEntry entry) => $"vault:{vaultId}/session/{entry.SessionId}/key/{entry.Id}";

    [MySqlFact]
    public async Task ExplicitPlainWalletSnapshotIsDistinctAndPreservesKeysIdsAndHighWater()
    {
        await using var original = await MySqlFixture.CreateAsync(plaintext: true);
        await using var restored = await MySqlFixture.CreateAsync(plaintext: true);
        var key = Key(105); var keyId = Guid.NewGuid().ToString("N"); var vaultId = Guid.NewGuid().ToString("N");
        try
        {
            using var source = original.OpenNative(RelationalStoreRole.PlainVault);
            using (var cmd = source.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO PlainWalletState VALUES(1,@vault,1,1,'',0)"; cmd.Parameters.AddWithValue("@vault", vaultId); cmd.ExecuteNonQuery();
                cmd.Parameters.Clear(); cmd.CommandText = "INSERT INTO PlainWallets(KeyId,Chain,Address,PrivateKeyHex,CreatedUtc) VALUES(@key,2,@address,@hex,1)";
                cmd.Parameters.AddWithValue("@key", keyId); cmd.Parameters.AddWithValue("@address", key.Address); cmd.Parameters.AddWithValue("@hex", Convert.ToHexString(key.PrivateKey)); cmd.ExecuteNonQuery();
                cmd.CommandText = "ALTER TABLE PlainWallets AUTO_INCREMENT=20"; cmd.Parameters.Clear(); cmd.ExecuteNonQuery();
            }
            var backup = Path.Combine(original.Root, "plaintext-wallet-backup.db");
            await MySqlSnapshot.ExportAsync(source, RelationalStoreRole.PlainVault, backup);
            using (var sqlite = new NativeSqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = backup, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                sqlite.Open(); using var cmd = sqlite.CreateCommand(); cmd.CommandText = "PRAGMA application_id"; Assert.Equal(0x57504C4E, Convert.ToInt32(cmd.ExecuteScalar()));
                cmd.CommandText = "SELECT PrivateKeyHex FROM PlainWallets WHERE KeyId=@key"; cmd.Parameters.AddWithValue("@key", keyId);
                Assert.True(CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Convert.ToString(cmd.ExecuteScalar()) ?? ""), Encoding.ASCII.GetBytes(Convert.ToHexString(key.PrivateKey))));
            }
            using var destination = restored.OpenNative(RelationalStoreRole.PlainVault);
            await MySqlMigrationService.ImportSqliteAsync(backup, destination, RelationalStoreRole.PlainVault);
            await MySqlMigrationService.VerifyAsync(backup, destination, RelationalStoreRole.PlainVault);
            using (var read = destination.CreateCommand())
            {
                read.CommandText = "SELECT Id,KeyId,Address,PrivateKeyHex FROM PlainWallets"; using var row = read.ExecuteReader(); Assert.True(row.Read());
                Assert.Equal(1, row.GetInt64(0)); Assert.Equal(keyId, row.GetString(1)); Assert.Equal(key.Address, row.GetString(2));
                Assert.True(CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(row.GetString(3)), Encoding.ASCII.GetBytes(Convert.ToHexString(key.PrivateKey)))); Assert.False(row.Read());
            }
            using var next = destination.CreateCommand(); next.CommandText = "INSERT INTO PlainWallets(KeyId,Chain,Address,PrivateKeyHex,CreatedUtc) SELECT @key,Chain,@address,PrivateKeyHex,CreatedUtc FROM PlainWallets WHERE Id=1; SELECT LAST_INSERT_ID()";
            next.Parameters.AddWithValue("@key", Guid.NewGuid().ToString("N")); next.Parameters.AddWithValue("@address", "fixture-next-address"); Assert.True(Convert.ToInt64(next.ExecuteScalar()) >= 20);
        }
        finally { CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [MySqlFact]
    public async Task EncryptedSqliteMigrationPreservesEveryRowReferenceAndRecoverableKeyWithoutPasswordDuringCopy()
    {
        await using var fixture = await MySqlFixture.CreateAsync(); var password = Password(); var keys = new[] { Key(101), Key(102) };
        var directory = Path.Combine(fixture.Root, "legacy"); Directory.CreateDirectory(directory);
        var monitor = Path.Combine(directory, "observer.db"); var catalogPath = Path.Combine(directory, "catalog.db"); var vaultPath = Path.Combine(directory, "vault.db");
        var catalog = new OwnWalletCatalogStore(catalogPath, monitor); var vault = new WalletVaultStore(vaultPath, monitor, catalogPath);
        try
        {
            await catalog.InitializeAsync(); await vault.CreateAsync(password); IReadOnlyList<WalletVaultEntry> entries; string vaultId; string catalogId;
            await using (var session = await vault.UnlockAsync(password))
            {
                vaultId = session.VaultId; entries = await session.SaveBatchAsync(keys); catalogId = (await catalog.SummaryAsync()).CatalogId;
                foreach (var entry in entries) await catalog.RegisterAsync(new(Chain.Tron, entry.Address, vaultId, Reference(vaultId, entry)));
                await session.SaveCatalogSyncAsync(catalogId, entries[^1].Id);
            }
            using var mysqlVault = fixture.OpenNative(RelationalStoreRole.Vault); using var mysqlCatalog = fixture.OpenNative(RelationalStoreRole.Catalog);
            var encryptedCopy = await MySqlMigrationService.ImportSqliteAsync(vaultPath, mysqlVault, RelationalStoreRole.Vault);
            var publicCopy = await MySqlMigrationService.ImportSqliteAsync(catalogPath, mysqlCatalog, RelationalStoreRole.Catalog);
            Assert.Equal(4, encryptedCopy.Tables.Count); Assert.Equal(2, publicCopy.Tables.Count);
            Assert.Equal(encryptedCopy.Tables.OrderBy(table => table.Table), (await MySqlMigrationService.VerifyAsync(vaultPath, mysqlVault, RelationalStoreRole.Vault)).Tables.OrderBy(table => table.Table));
            Assert.Equal(catalogId, (await fixture.Catalog.SummaryAsync()).CatalogId);
            await using var recovered = await fixture.Vault.UnlockAsync(password);
            Assert.Equal(vaultId, recovered.VaultId); Assert.Equal(entries[^1].Id, await recovered.ReadCatalogSyncAsync(catalogId));
            await recovered.SaveCatalogSyncAsync(catalogId, 0, reset: true);
            Assert.Equal(0, await recovered.ReadCatalogSyncAsync(catalogId));
            await recovered.SaveCatalogSyncAsync(catalogId, entries[^1].Id);
            Assert.Equal(entries[^1].Id, await recovered.ReadCatalogSyncAsync(catalogId));
            var page = await recovered.ReadPageAsync(); Assert.Equal(entries, page.Rows);
            for (var i = 0; i < entries.Count; i++)
            {
                var decoded = await recovered.DecryptKeyAsync(entries[i].Id, entries[i].SessionId);
                try { Assert.Equal(keys[i].PrivateKey, decoded); } finally { CryptographicOperations.ZeroMemory(decoded); }
                var projection = await fixture.Catalog.FindAsync(Chain.Tron, entries[i].Address);
                Assert.NotNull(projection); Assert.Equal(vaultId, projection.WalletId); Assert.Equal(Reference(vaultId, entries[i]), projection.KeyReference);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Vault.UnlockAsync(password));
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Vault.BackupAsync(Path.Combine(fixture.Root, "blocked-backup.db")));
        }
        finally { CryptographicOperations.ZeroMemory(password); foreach (var key in keys) CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [MySqlFact]
    public async Task MysqlEncryptedBackupRestoresOfflineAndKeepsExactSessionQualifiedKeyIdentity()
    {
        await using var fixture = await MySqlFixture.CreateAsync(); var password = Password(); var key = Key(103); WalletVaultEntry entry; string vaultId;
        try
        {
            await fixture.Vault.CreateAsync(password);
            await using (var session = await fixture.Vault.UnlockAsync(password))
            { vaultId = session.VaultId; entry = Assert.Single(await session.SaveBatchAsync([key])); }
            var backup = Path.Combine(fixture.Root, "encrypted-offline-backup.db"); await fixture.Vault.BackupAsync(backup);
            var restored = new WalletVaultStore(backup, Path.Combine(fixture.Root, "offline-monitor.db"), Path.Combine(fixture.Root, "offline-catalog.db"));
            await using var recovered = await restored.UnlockAsync(password); Assert.Equal(vaultId, recovered.VaultId);
            Assert.Equal(entry, Assert.Single((await recovered.ReadPageAsync()).Rows));
            var decoded = await recovered.DecryptKeyAsync(entry.Id, entry.SessionId);
            try { Assert.Equal(key.PrivateKey, decoded); } finally { CryptographicOperations.ZeroMemory(decoded); }
            await Assert.ThrowsAsync<IOException>(() => fixture.Vault.BackupAsync(backup));
            var bytes = File.ReadAllBytes(backup); Assert.True(bytes.AsSpan().IndexOf(key.PrivateKey) < 0); Assert.True(bytes.AsSpan().IndexOf(password) < 0);
        }
        finally { CryptographicOperations.ZeroMemory(password); CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [MySqlFact]
    public async Task CancelledMysqlBatchRollsBackAndTwoCatalogConnectionsPreserveIdempotence()
    {
        await using var fixture = await MySqlFixture.CreateAsync(); var password = Password(); var key = Key(104);
        try
        {
            fixture.Monitor.Initialize(); await fixture.Monitor.SetAutoStartAsync(true); await fixture.Vault.CreateAsync(password); await fixture.Catalog.InitializeAsync();
            await using var session = await fixture.Vault.UnlockAsync(password);
            using (var blocker = fixture.OpenNative(RelationalStoreRole.Vault))
            using (var tx = blocker.BeginTransaction())
            {
                using var lockRow = blocker.CreateCommand(); lockRow.Transaction = tx; lockRow.CommandText = "SELECT WalletCount FROM VaultHeader WHERE Singleton=1 FOR UPDATE"; _ = lockRow.ExecuteScalar();
                using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                var save = session.SaveBatchAsync([key], cancellation.Token);
                await fixture.Monitor.SetAutoStartAsync(false).WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(fixture.Monitor.AutoStart);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            Assert.Equal(0, (await session.SummaryAsync()).Count); var entry = Assert.Single(await session.SaveBatchAsync([key]));
            var registration = new OwnWalletRegistration(Chain.Tron, entry.Address, session.VaultId, Reference(session.VaultId, entry));
            var duplicate = await Task.WhenAll(fixture.Catalog.RegisterAsync(registration), fixture.Catalog.RegisterAsync(registration));
            Assert.Equal(duplicate[0], duplicate[1]); Assert.Equal(1, (await fixture.Catalog.SummaryAsync()).Count);
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Catalog.RegisterAsync(registration with { KeyReference = "another-ref" }));
            using var native = fixture.OpenNative(RelationalStoreRole.Vault); using var nonce = native.CreateCommand(); nonce.CommandText = "SELECT HEX(Nonce) FROM VaultWallets WHERE Id=1";
            Assert.NotEqual("000000000000000000000001", nonce.ExecuteScalar());
        }
        finally { CryptographicOperations.ZeroMemory(password); CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [MySqlFact]
    public async Task InvalidLongLegacyRowsNeverTruncateAndPartiallyCopiedSchemaStaysUnusable()
    {
        await using var fixture = await MySqlFixture.CreateAsync(); var sourcePath = Path.Combine(fixture.Root, "invalid-legacy-catalog.db");
        var legacy = new OwnWalletCatalogStore(sourcePath, Path.Combine(fixture.Root, "legacy-monitor.db")); await legacy.InitializeAsync();
        using (var sqlite = new NativeSqliteConnection("Data Source=" + sourcePath))
        {
            sqlite.Open(); using var tx = sqlite.BeginTransaction(); using var cmd = sqlite.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO OwnWallets(Chain,Address,WalletId,KeyReference,RegisteredUtc) VALUES(2,@address,'fixture','ref',1)"; var address = cmd.Parameters.AddWithValue("@address", "");
            for (var i = 0; i < 300; i++) { address.Value = "fixture-" + i; cmd.ExecuteNonQuery(); }
            address.Value = new string('x', 129); cmd.ExecuteNonQuery(); cmd.CommandText = "UPDATE OwnWalletCatalogMetadata SET RegisteredCount=301"; cmd.ExecuteNonQuery(); tx.Commit();
        }
        using var target = fixture.OpenNative(RelationalStoreRole.Catalog);
        await Assert.ThrowsAsync<InvalidDataException>(() => MySqlMigrationService.ImportSqliteAsync(sourcePath, target, RelationalStoreRole.Catalog));
        Assert.Throws<InvalidDataException>(() => MySqlSchema.VerifyManagedStructure(target, RelationalStoreRole.Catalog));
        using var count = target.CreateCommand(); count.CommandText = "SELECT COUNT(*) FROM OwnWallets"; Assert.Equal(256L, Convert.ToInt64(count.ExecuteScalar()));
    }
}
