using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class WalletVaultTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverWalletVaultTests", Guid.NewGuid().ToString("N"));
    private string MainPath => Path.Combine(_root, "observer.db");
    private string CatalogPath => Path.Combine(_root, "Wallets", "catalog.db");
    private string VaultPath => Path.Combine(_root, "Wallets", "vault.db");
    private static byte[] Password() => Encoding.UTF8.GetBytes("offline-fixture-only-password-2026");
    private WalletVaultStore Store(string? path = null) => new(path ?? VaultPath, MainPath, CatalogPath);
    private static WalletVaultKey Key(int number)
    {
        var bytes = SHA256.HashData(BitConverter.GetBytes(number)); return new(TronWalletGenerator.DeriveAddress(bytes), bytes);
    }

    [Fact]
    public async Task RestartAndEncryptedBackupRecoverExactKeysAndUseFreshSessions()
    {
        var store = Store(); var password = Password(); var key = Key(1); long id; string firstSession;
        try
        {
            await store.CreateAsync(password);
            await using (var session = await store.UnlockAsync(password))
            {
                firstSession = session.SessionId; id = Assert.Single(await session.SaveBatchAsync([key])).Id;
                var decoded = await session.DecryptKeyAsync(id);
                try { Assert.Equal(key.PrivateKey, decoded); } finally { CryptographicOperations.ZeroMemory(decoded); }
                Assert.Equal(1, (await session.SummaryAsync()).Count);
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.UnlockAsync(password));
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.BackupAsync(Path.Combine(_root, "blocked.db")));
                Assert.False(File.Exists(Path.Combine(_root, "blocked.db")));
            }
            var backup = Path.Combine(_root, "backup.db"); await store.BackupAsync(backup);
            await Assert.ThrowsAsync<IOException>(() => store.BackupAsync(backup));
            await using var reopened = await Store().UnlockAsync(password);
            Assert.NotEqual(firstSession, reopened.SessionId);
            var restored = Store(backup); await using var restoredSession = await restored.UnlockAsync(password);
            Assert.NotEqual(reopened.SessionId, restoredSession.SessionId);
            foreach (var session in new[] { reopened, restoredSession })
            {
                var decoded = await session.DecryptKeyAsync(id);
                try { Assert.Equal(key.PrivateKey, decoded); } finally { CryptographicOperations.ZeroMemory(decoded); }
                Assert.Equal(key.Address, Assert.Single((await session.ReadPageAsync()).Rows).Address);
            }
        }
        finally { CryptographicOperations.ZeroMemory(password); CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [Fact]
    public async Task WrongPasswordAndHeaderTamperingFailClosedWithoutNewSessions()
    {
        var password = Password(); var wrong = Encoding.UTF8.GetBytes("wrong-offline-password-2026"); var store = Store();
        try
        {
            await store.CreateAsync(password);
            await Assert.ThrowsAsync<CryptographicException>(() => store.UnlockAsync(wrong));
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM VaultSessions"));
            Execute("UPDATE VaultHeader SET CheckTag=randomblob(16)");
            await Assert.ThrowsAsync<CryptographicException>(() => store.UnlockAsync(password));
            Assert.Equal(0, Scalar("SELECT COUNT(*) FROM VaultSessions"));
        }
        finally { CryptographicOperations.ZeroMemory(password); CryptographicOperations.ZeroMemory(wrong); }
    }

    [Fact]
    public async Task RestoringOlderBackupCannotAliasAnExistingKeyReferenceToANewKey()
    {
        var password = Password(); var keys = new[] { Key(31), Key(32), Key(33) }; var store = Store();
        try
        {
            await store.CreateAsync(password);
            await using (var initial = await store.UnlockAsync(password)) await initial.SaveBatchAsync([keys[0]]);
            var backup = Path.Combine(_root, "older-backup.db"); await store.BackupAsync(backup);
            WalletVaultEntry originalBranch;
            await using (var original = await store.UnlockAsync(password)) originalBranch = Assert.Single(await original.SaveBatchAsync([keys[1]]));
            var restoredStore = Store(backup); await using var restored = await restoredStore.UnlockAsync(password);
            var restoredBranch = Assert.Single(await restored.SaveBatchAsync([keys[2]]));
            Assert.Equal(originalBranch.Id, restoredBranch.Id); Assert.NotEqual(originalBranch.SessionId, restoredBranch.SessionId);
            Assert.Equal((await store.SummaryAsync()).VaultId, restored.VaultId);
            await Assert.ThrowsAsync<CryptographicException>(() => restored.DecryptKeyAsync(originalBranch.Id, originalBranch.SessionId));
            var recovered = await restored.DecryptKeyAsync(restoredBranch.Id, restoredBranch.SessionId);
            try { Assert.Equal(keys[2].PrivateKey, recovered); } finally { CryptographicOperations.ZeroMemory(recovered); }
        }
        finally { CryptographicOperations.ZeroMemory(password); foreach (var key in keys) CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [Theory]
    [InlineData("Address")]
    [InlineData("CreatedUtc")]
    [InlineData("Ciphertext")]
    [InlineData("Tag")]
    [InlineData("SessionTag")]
    public async Task TamperedWalletMetadataOrCiphertextCannotBeRecovered(string field)
    {
        var password = Password(); var key = Key(2); var store = Store();
        try
        {
            await store.CreateAsync(password); await using var session = await store.UnlockAsync(password);
            var saved = Assert.Single(await session.SaveBatchAsync([key]));
            Execute(field switch
            {
                "Address" => "UPDATE VaultWallets SET Address='TInvalidTamperedPublicMetadata'",
                "CreatedUtc" => "UPDATE VaultWallets SET CreatedUtc=CreatedUtc+1",
                "Ciphertext" => "UPDATE VaultWallets SET Ciphertext=randomblob(32)",
                "Tag" => "UPDATE VaultWallets SET Tag=randomblob(16)",
                _ => "UPDATE VaultSessions SET Tag=randomblob(16)"
            });
            await Assert.ThrowsAnyAsync<CryptographicException>(() => session.DecryptKeyAsync(saved.Id));
            await Assert.ThrowsAnyAsync<CryptographicException>(() => session.ReadPageAsync());
        }
        finally { CryptographicOperations.ZeroMemory(password); CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [Fact]
    public async Task PlaintextKeyAndPasswordDoNotAppearInDatabaseOrLiveWal()
    {
        var password = Password(); var key = Key(3); var store = Store();
        try
        {
            await store.CreateAsync(password); await using var session = await store.UnlockAsync(password);
            using var reader = OpenVault(); using var snapshot = reader.BeginTransaction(deferred: true);
            using (var cmd = reader.CreateCommand()) { cmd.Transaction = snapshot; cmd.CommandText = "SELECT WalletCount FROM VaultHeader"; _ = cmd.ExecuteScalar(); }
            await session.SaveBatchAsync([key]);
            Assert.True(File.Exists(VaultPath + "-wal"));
            foreach (var file in new[] { VaultPath, VaultPath + "-wal" })
            {
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var copy = new MemoryStream(); input.CopyTo(copy); var bytes = copy.ToArray();
                Assert.True(bytes.AsSpan().IndexOf(key.PrivateKey) < 0);
                Assert.True(bytes.AsSpan().IndexOf(password) < 0);
            }
        }
        finally { CryptographicOperations.ZeroMemory(password); CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [Fact]
    public async Task FailedBatchRollsBackCountAndConsumedNoncesAreNeverReused()
    {
        var password = Password(); var keys = new[] { Key(4), Key(5), Key(6) }; var store = Store();
        try
        {
            await store.CreateAsync(password); await using var session = await store.UnlockAsync(password);
            await session.SaveBatchAsync([keys[0]]);
            await Assert.ThrowsAsync<SqliteException>(() => session.SaveBatchAsync([keys[1], keys[0]]));
            Assert.Equal(1, (await session.SummaryAsync()).Count);
            var second = Assert.Single(await session.SaveBatchAsync([keys[2]])); Assert.Equal(2, second.Id);
            using var c = OpenVault(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT hex(Nonce) FROM VaultWallets ORDER BY Id";
            using var r = cmd.ExecuteReader(); Assert.True(r.Read()); var firstNonce = r.GetString(0); Assert.True(r.Read()); var nextNonce = r.GetString(0);
            Assert.Equal("000000000000000000000001", firstNonce); Assert.Equal("000000000000000000000004", nextNonce);
        }
        finally { CryptographicOperations.ZeroMemory(password); foreach (var key in keys) CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [Fact]
    public async Task CancelledContendedSaveDoesNotCommitAndMonitoringCanStillWrite()
    {
        var password = Password(); var key = Key(7); var store = Store();
        try
        {
            var monitor = new ObserverStore(MainPath); monitor.Initialize();
            var config = new MonitorConfig("vault-isolation", "fixture", Chain.Ethereum, "https://example.org", "0x" + new string('a', 40), "0x" + new string('b', 40), 6, 100);
            await monitor.AddAsync(config); await monitor.SetAutoStartAsync(true);
            await store.CreateAsync(password); await using var session = await store.UnlockAsync(password);
            using (var blocker = OpenVault())
            using (var tx = blocker.BeginTransaction())
            {
                using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                var pending = session.SaveBatchAsync([key], cancellation.Token);
                await monitor.CommitAsync(config, new(100, "h100", "h99", 1000, []), default).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(100, monitor.Position(config.Id).Height); Assert.True(monitor.AutoStart);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            }
            Assert.Equal(0, (await session.SummaryAsync()).Count);
            await session.SaveBatchAsync([key]); Assert.Equal(1, (await session.SummaryAsync()).Count);
            monitor.ValidateIntegrity();
        }
        finally { CryptographicOperations.ZeroMemory(password); CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [Fact]
    public async Task PublicPagingAndDurableCatalogCheckpointCanResumeOrExplicitlyReset()
    {
        var password = Password(); var keys = Enumerable.Range(10, 7).Select(Key).ToArray(); var store = Store(); var catalogId = Guid.NewGuid().ToString("N");
        try
        {
            await store.CreateAsync(password); await using (var session = await store.UnlockAsync(password))
            {
                var entries = await session.SaveBatchAsync(keys); Assert.Equal(7, entries.Count);
                var page1 = await session.ReadPageAsync(pageSize: 3); var page2 = await session.ReadPageAsync(page1.NextCursor, 3); var page3 = await session.ReadPageAsync(page2.NextCursor, 3);
                Assert.Equal(3, page1.Rows.Count); Assert.Equal(3, page2.Rows.Count); Assert.Single(page3.Rows); Assert.Null(page3.NextCursor);
                Assert.Equal(7, page1.Rows.Concat(page2.Rows).Concat(page3.Rows).Select(row => row.Id).Distinct().Count());
                Assert.Equal(0, await session.ReadCatalogSyncAsync(catalogId)); await session.SaveCatalogSyncAsync(catalogId, 5);
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.SaveCatalogSyncAsync(catalogId, 4));
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => session.SaveCatalogSyncAsync(catalogId, 8));
                await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => session.ReadPageAsync(pageSize: 101));
            }
            await using var resumed = await store.UnlockAsync(password); Assert.Equal(5, await resumed.ReadCatalogSyncAsync(catalogId));
            Assert.Equal(0, await resumed.ReadCatalogSyncAsync(Guid.NewGuid().ToString("N")));
            await resumed.SaveCatalogSyncAsync(catalogId, 0, reset: true); Assert.Equal(0, await resumed.ReadCatalogSyncAsync(catalogId));
        }
        finally { CryptographicOperations.ZeroMemory(password); foreach (var key in keys) CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    [Fact]
    public async Task PrecancelledCreateAndBackupLeaveNoTargetsAndCanRetry()
    {
        var password = Password(); var store = Store(); using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CreateAsync(password, cancellation.Token)); Assert.False(File.Exists(VaultPath));
            await store.CreateAsync(password); var backup = Path.Combine(_root, "cancelled.db");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.BackupAsync(backup, cancellation.Token)); Assert.False(File.Exists(backup));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(VaultPath)!, "*.creating-*"));
            await store.BackupAsync(backup); Assert.True(File.Exists(backup));
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    [Fact]
    public async Task PasswordBoundsAndMaliciousKdfParametersFailBeforeDerivation()
    {
        var password = Password(); var store = Store();
        try
        {
            await Assert.ThrowsAsync<ArgumentException>(() => store.CreateAsync(new byte[11]));
            await Assert.ThrowsAsync<ArgumentException>(() => store.CreateAsync(new byte[1025]));
            await store.CreateAsync(password); Execute("UPDATE VaultHeader SET Iterations=2147483647");
            await Assert.ThrowsAsync<InvalidDataException>(() => store.UnlockAsync(password)); Assert.Equal(0, Scalar("SELECT COUNT(*) FROM VaultSessions"));
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    [Fact]
    public async Task InvalidKeyPairsAndDisposedSessionsCannotSave()
    {
        var password = Password(); var key = Key(20); var other = Key(21); var store = Store();
        try
        {
            await store.CreateAsync(password); var session = await store.UnlockAsync(password);
            await Assert.ThrowsAsync<CryptographicException>(() => session.SaveBatchAsync([key with { Address = other.Address }]));
            await Assert.ThrowsAsync<ArgumentException>(() => session.SaveBatchAsync([new(key.Address, new byte[31])]));
            Assert.Equal(0, (await session.SummaryAsync()).Count); await session.DisposeAsync();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => session.SaveBatchAsync([key]));
        }
        finally { CryptographicOperations.ZeroMemory(password); CryptographicOperations.ZeroMemory(key.PrivateKey); CryptographicOperations.ZeroMemory(other.PrivateKey); }
    }

    [Fact]
    public async Task ExistingForeignDatabaseAndProtectedPathsCannotBeAdoptedOrOverwritten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(VaultPath)!);
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = VaultPath, Pooling = false }.ToString()))
        { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "CREATE TABLE Monitors(Id TEXT); INSERT INTO Monitors VALUES('preserve')"; cmd.ExecuteNonQuery(); }
        var before = File.ReadAllBytes(VaultPath); var password = Password(); var store = Store();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateAsync(password));
            await Assert.ThrowsAsync<InvalidDataException>(() => store.UnlockAsync(password)); Assert.Equal(before, File.ReadAllBytes(VaultPath));
            foreach (var path in new[] { MainPath, MainPath + "-wal", CatalogPath, CatalogPath + "-shm", MainPath + ".lease" })
                Assert.Throws<ArgumentException>(() => new WalletVaultStore(path, MainPath, CatalogPath));
            await Assert.ThrowsAsync<ArgumentException>(() => store.BackupAsync(MainPath));
            await Assert.ThrowsAsync<ArgumentException>(() => store.BackupAsync(CatalogPath));
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private SqliteConnection OpenVault()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = VaultPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()); c.Open(); return c;
    }
    private void Execute(string sql) { using var c = OpenVault(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    private long Scalar(string sql) { using var c = OpenVault(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; return (long)cmd.ExecuteScalar()!; }
    public void Dispose()
    {
        SqliteConnection.ClearAllPools(); var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ObserverWalletVaultTests")) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(_root); if (!path.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid fixture path");
        if (Directory.Exists(path)) Directory.Delete(path, true);
    }
}
