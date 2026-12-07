using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record PlainWalletEntry(long Id, string KeyId, Chain Chain, string Address, long CreatedUtc);
public sealed record PlainWalletPage(IReadOnlyList<PlainWalletEntry> Rows, long? NextCursor);
public sealed record PlainWalletSummary(string VaultId, long Count, long LastCreatedUtc);

/// <summary>Explicit plaintext private-key storage for the user's ordinary receiving wallets. MySQL only.</summary>
public sealed class MySqlPlainWalletStore
{
    private readonly object _leaseGate = new();
    private GenerationLease? _generationLease;
    public string DatabasePath { get; }

    public MySqlPlainWalletStore(string logicalVaultPath)
    {
        DatabasePath = Path.GetFullPath(logicalVaultPath);
        if (!StorageRegistry.TryGet(DatabasePath, out var target) || target.Role != RelationalStoreRole.PlainVault)
            throw new InvalidOperationException("The wallet database is not configured for plaintext storage.");
    }

    public Task InitializeAsync(CancellationToken token = default) => RunAsync(() =>
    {
        using var lease = OperationLease();
        using var connection = Open(allowUninitialized: true);
        MySqlSchema.Initialize((MySqlConnection)RelationalConnection.Unwrap(connection), RelationalStoreRole.PlainVault, token);
        using var budget = new QueryBudget(connection, token, enforceReadLimit: false);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM PlainWalletState WHERE Singleton=1";
        if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            command.CommandText = "INSERT INTO PlainWalletState(Singleton,VaultId,SavedCount,LastCreatedUtc,CatalogId,LastSyncedId) VALUES(1,$id,0,0,'',0)";
            command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N")); command.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested(); lease.VerifyHeld(); transaction.Commit();
    }, token);

    public Task<bool> HasDataAsync(CancellationToken token = default) => RunAsync(() =>
    {
        using var connection = Open(allowUninitialized: true);
        if (!MySqlSchema.IsManaged((MySqlConnection)RelationalConnection.Unwrap(connection), RelationalStoreRole.PlainVault)) return false;
        using var budget = new QueryBudget(connection, token);
        using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM PlainWalletState WHERE Singleton=1";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }, token);

    public Task<PlainWalletSummary> SummaryAsync(CancellationToken token = default) => ReadAsync(connection =>
    {
        using var command = connection.CreateCommand(); command.CommandText = "SELECT VaultId,SavedCount,LastCreatedUtc FROM PlainWalletState WHERE Singleton=1";
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("The wallet state is missing.");
        return new PlainWalletSummary(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2));
    }, token);

    public Task<PlainWalletPage> ReadPageAsync(long? afterId = null, int pageSize = 50, CancellationToken token = default)
    {
        if (afterId < 0 || pageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(pageSize));
        return ReadAsync(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id,KeyId,Chain,Address,CreatedUtc FROM PlainWallets WHERE Id>$after ORDER BY Id LIMIT $limit";
            command.Parameters.AddWithValue("$after", afterId ?? 0); command.Parameters.AddWithValue("$limit", pageSize + 1);
            using var reader = command.ExecuteReader(); List<PlainWalletEntry> entries = [];
            while (reader.Read()) { token.ThrowIfCancellationRequested(); entries.Add(ReadEntry(reader)); }
            var more = entries.Count > pageSize;
            if (more) entries.RemoveAt(entries.Count - 1);
            return new PlainWalletPage(entries, more ? entries[^1].Id : null);
        }, token);
    }

    public Task<PlainWalletEntry?> LatestEntryAsync(CancellationToken token = default) => ReadAsync(connection =>
    {
        using var command = connection.CreateCommand(); command.CommandText = "SELECT Id,KeyId,Chain,Address,CreatedUtc FROM PlainWallets ORDER BY Id DESC LIMIT 1";
        using var reader = command.ExecuteReader(); return reader.Read() ? ReadEntry(reader) : null;
    }, token);

    public async Task<IReadOnlyList<PlainWalletEntry>> SaveBatchAsync(IReadOnlyList<WalletVaultKey> keys, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(keys));
        token.ThrowIfCancellationRequested();
        var copies = new List<WalletVaultKey>(keys.Count);
        try
        {
            foreach (var key in keys)
            {
                if (key?.PrivateKey is not { Length: 32 }) throw new ArgumentException("A wallet key has an invalid length.", nameof(keys));
                copies.Add(new(key.Address, key.PrivateKey.ToArray()));
            }
            return await RunAsync<IReadOnlyList<PlainWalletEntry>>(() =>
            {
                var addresses = new HashSet<string>(StringComparer.Ordinal);
                foreach (var key in copies)
                {
                    token.ThrowIfCancellationRequested();
                    if (!addresses.Add(key.Address) || TronWalletGenerator.DeriveAddress(key.PrivateKey) != key.Address)
                        throw new ArgumentException("A wallet address does not match its key or occurs twice.", nameof(keys));
                }
                using var lease = OperationLease();
                MySqlMainWalletStore.RejectMainWallets(DatabasePath, addresses, token);
                using var connection = Open(); using var budget = new QueryBudget(connection, token, enforceReadLimit: false);
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand(); command.Transaction = transaction;
                command.CommandText = "SELECT VaultId FROM PlainWalletState WHERE Singleton=1 FOR UPDATE";
                if (command.ExecuteScalar() is not string) throw new InvalidDataException("The wallet state is missing.");
                var savedByAddress = new Dictionary<string, PlainWalletEntry>(StringComparer.Ordinal);
                var keysByAddress = copies.ToDictionary(key => key.Address, StringComparer.Ordinal);
                command.Parameters.Clear();
                var addressParameters = AddAddressParameters(command, copies.Select(key => key.Address));
                command.CommandText = "SELECT Id,KeyId,Chain,Address,CreatedUtc,PrivateKeyHex FROM PlainWallets WHERE Address IN (" + addressParameters + ")";
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        var entry = ReadEntry(reader);
                        var expectedHex = Convert.ToHexString(keysByAddress[entry.Address].PrivateKey);
                        if (!string.Equals(reader.GetString(5), expectedHex, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The wallet address already has a different private key.");
                        savedByAddress.Add(entry.Address, entry);
                    }
                }
                var newKeys = copies.Where(key => !savedByAddress.ContainsKey(key.Address)).ToArray();
                var created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (newKeys.Length > 0)
                {
                    command.Parameters.Clear();
                    command.Parameters.AddWithValue("$created", created);
                    var expectedKeyIds = new Dictionary<string, string>(StringComparer.Ordinal);
                    var values = new string[newKeys.Length];
                    for (var index = 0; index < newKeys.Length; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        var key = newKeys[index];
                        var keyId = Guid.NewGuid().ToString("N");
                        expectedKeyIds.Add(key.Address, keyId);
                        values[index] = $"($keyId{index},2,$address{index},$key{index},$created)";
                        command.Parameters.AddWithValue("$keyId" + index, keyId);
                        command.Parameters.AddWithValue("$address" + index, key.Address);
                        command.Parameters.AddWithValue("$key" + index, Convert.ToHexString(key.PrivateKey).ToLowerInvariant());
                    }
                    command.CommandText = "INSERT INTO PlainWallets(KeyId,Chain,Address,PrivateKeyHex,CreatedUtc) VALUES " + string.Join(',', values);
                    if (command.ExecuteNonQuery() != newKeys.Length)
                        throw new InvalidDataException("The wallet batch was not saved completely.");

                    // Read the assigned identities instead of assuming contiguous AUTO_INCREMENT values.
                    command.Parameters.Clear();
                    addressParameters = AddAddressParameters(command, newKeys.Select(key => key.Address));
                    command.CommandText = "SELECT Id,KeyId,Chain,Address,CreatedUtc FROM PlainWallets WHERE Address IN (" + addressParameters + ")";
                    using (var reader = command.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            token.ThrowIfCancellationRequested();
                            var entry = ReadEntry(reader);
                            if (entry.KeyId != expectedKeyIds[entry.Address] || entry.Chain != Chain.Tron || entry.CreatedUtc != created)
                                throw new InvalidDataException("The saved wallet identity does not match the batch.");
                            savedByAddress.Add(entry.Address, entry);
                        }
                    }
                    if (savedByAddress.Count != copies.Count)
                        throw new InvalidDataException("The saved wallet batch is incomplete.");
                    command.Parameters.Clear(); command.CommandText = "UPDATE PlainWalletState SET SavedCount=SavedCount+$count,LastCreatedUtc=MAX(LastCreatedUtc,$created) WHERE Singleton=1";
                    command.Parameters.AddWithValue("$count", newKeys.Length); command.Parameters.AddWithValue("$created", created);
                    if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("The wallet state is missing.");
                }
                token.ThrowIfCancellationRequested(); lease.VerifyHeld(); transaction.Commit();
                return copies.Select(key => savedByAddress[key.Address]).ToArray();
            }, token).ConfigureAwait(false);
        }
        finally { foreach (var key in copies) CryptographicOperations.ZeroMemory(key.PrivateKey); }
    }

    public Task<string> ReadPrivateKeyHexAsync(string keyId, CancellationToken token = default)
    {
        ValidateIdentity(keyId);
        return ReadAsync(connection =>
        {
            using var command = connection.CreateCommand(); command.CommandText = "SELECT Address,PrivateKeyHex FROM PlainWallets WHERE KeyId=$key";
            command.Parameters.AddWithValue("$key", keyId); using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new KeyNotFoundException("The wallet key was not found.");
            var address = reader.GetString(0); var hex = reader.GetString(1); var key = Convert.FromHexString(hex);
            try
            {
                if (key.Length != 32 || TronWalletGenerator.DeriveAddress(key) != address) throw new InvalidDataException("The wallet address and key do not agree.");
                return hex;
            }
            finally { CryptographicOperations.ZeroMemory(key); }
        }, token);
    }

    /// <summary>按地址读取一个明文 TRON 私钥（32 字节，调用方负责清零）；地址不存在或密钥不符返回 null。</summary>
    public Task<byte[]?> ReadPrivateKeyByAddressAsync(string address, CancellationToken token = default)
    {
        _ = TronAddress.ToHex(address);
        return ReadAsync<byte[]?>(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT PrivateKeyHex FROM PlainWallets WHERE Chain=2 AND Address=$address LIMIT 1";
            command.Parameters.AddWithValue("$address", address);
            var hex = (string?)command.ExecuteScalar();
            if (hex == null) return null;
            byte[] key;
            try { key = Convert.FromHexString(hex); }
            catch (FormatException) { return null; }
            var valid = key.Length == 32 && TronWalletGenerator.DeriveAddress(key) == address;
            if (!valid) CryptographicOperations.ZeroMemory(key);
            return valid ? key : null;
        }, token);
    }

    /// <summary>
    /// 跨分片读取明文 TRON 私钥（32 字节，调用方负责清零）：先按地址哈希路由到所在分片，
    /// 路由分片未命中时再扫描其余分片——分片零保留分片前的旧钱包，旧记录的地址可能与当前哈希路由不一致。
    /// 未配置分片或非明文模式时退化为单库读取。
    /// </summary>
    public static async Task<byte[]?> ReadPrivateKeyByAddressAcrossShardsAsync(string baseVaultPath, string address,
        CancellationToken token = default)
    {
        _ = TronAddress.ToHex(address);
        if (!WalletShardRegistry.TryGetByVault(baseVaultPath, out var registration) ||
            !registration.Options.WalletPrivateKeysPlaintext || registration.Options.WalletShardCount <= 1)
            return await new MySqlPlainWalletStore(baseVaultPath).ReadPrivateKeyByAddressAsync(address, token).ConfigureAwait(false);
        var count = registration.Options.WalletShardCount;
        var routed = MySqlWalletShardSet.RouteAddress(address, count);
        byte[]? key = await new MySqlPlainWalletStore(MySqlWalletLayout.GetLogicalPath(registration.VaultPath, routed))
            .ReadPrivateKeyByAddressAsync(address, token).ConfigureAwait(false);
        if (key != null) return key;
        for (var index = 0; index < count; index++)
        {
            if (index == routed) continue;
            key = await new MySqlPlainWalletStore(MySqlWalletLayout.GetLogicalPath(registration.VaultPath, index))
                .ReadPrivateKeyByAddressAsync(address, token).ConfigureAwait(false);
            if (key != null) return key;
        }
        // 分片零保留旧记录：分片启用前生成的钱包密钥保存在基础钱包库，最后再查一次。
        return await new MySqlPlainWalletStore(baseVaultPath).ReadPrivateKeyByAddressAsync(address, token).ConfigureAwait(false);
    }

    public Task<long> ReadCatalogSyncAsync(string catalogId, CancellationToken token = default)
    {
        ValidateIdentity(catalogId);
        return ReadAsync(connection =>
        {
            using var command = connection.CreateCommand(); command.CommandText = "SELECT CatalogId,LastSyncedId FROM PlainWalletState WHERE Singleton=1";
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new InvalidDataException("The wallet state is missing.");
            return reader.GetString(0) == catalogId ? reader.GetInt64(1) : 0;
        }, token);
    }

    public Task SaveCatalogSyncAsync(string catalogId, long id, CancellationToken token = default, bool reset = false)
    {
        ValidateIdentity(catalogId);
        if (id < 0 || (reset && id != 0)) throw new ArgumentOutOfRangeException(nameof(id));
        return RunAsync(() =>
        {
            using var lease = OperationLease(); using var connection = Open();
            using var budget = new QueryBudget(connection, token, enforceReadLimit: false); using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "SELECT CatalogId,LastSyncedId FROM PlainWalletState WHERE Singleton=1 FOR UPDATE";
            using (var reader = command.ExecuteReader())
            {
                if (!reader.Read()) throw new InvalidDataException("The wallet state is missing.");
                if (!reset && reader.GetString(0) == catalogId && id < reader.GetInt64(1)) throw new InvalidOperationException("The catalog checkpoint cannot move backwards.");
            }
            if (id > 0)
            {
                command.CommandText = "SELECT COUNT(*) FROM PlainWallets WHERE Id=$id"; command.Parameters.AddWithValue("$id", id);
                if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 1) throw new InvalidDataException("The catalog checkpoint has no saved wallet.");
            }
            command.Parameters.Clear(); command.CommandText = "UPDATE PlainWalletState SET CatalogId=$catalog,LastSyncedId=$id WHERE Singleton=1";
            command.Parameters.AddWithValue("$catalog", catalogId); command.Parameters.AddWithValue("$id", id); command.ExecuteNonQuery();
            token.ThrowIfCancellationRequested(); lease.VerifyHeld(); transaction.Commit();
        }, token);
    }

    public Task<IAsyncDisposable> AcquireGenerationLeaseAsync(CancellationToken token = default) => RunAsync<IAsyncDisposable>(() =>
    {
        lock (_leaseGate)
        {
            if (_generationLease != null) throw new InvalidOperationException("A generation lease is already active.");
            var lease = new GenerationLease(this, StorageBackend.AcquireVaultLease(DatabasePath));
            if (token.IsCancellationRequested) { lease.Dispose(); token.ThrowIfCancellationRequested(); }
            _generationLease = lease; return lease;
        }
    }, token);

    public async Task BackupAsync(string targetPath, CancellationToken token = default)
    {
        var target = Path.GetFullPath(targetPath);
        if (StorageRegistry.IsMySql(target) || new[] { DatabasePath, DatabasePath + ".lease", DatabasePath + "-wal", DatabasePath + "-shm" }.Contains(target, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("A backup must use a new independent file.", nameof(targetPath));
        lock (_leaseGate) if (_generationLease != null) throw new InvalidOperationException("Stop generation before backing up the wallet database.");
        using var lease = await Task.Run(() => StorageBackend.AcquireVaultLease(DatabasePath), token).ConfigureAwait(false);
        using var connection = Open();
        await MySqlSnapshot.ExportAsync((MySqlConnection)RelationalConnection.Unwrap(connection), RelationalStoreRole.PlainVault, target, token).ConfigureAwait(false);
    }

    /// <summary>Used only by the all-shard backup coordinator while its generation lease is held.</summary>
    internal async Task ExportWithHeldGenerationLeaseAsync(string targetPath, CancellationToken token)
    {
        GenerationLease lease;
        lock (_leaseGate) lease = _generationLease ?? throw new InvalidOperationException("The backup requires a held wallet lease.");
        lease.VerifyHeld();
        using var connection = Open();
        await MySqlSnapshot.ExportAsync((MySqlConnection)RelationalConnection.Unwrap(connection), RelationalStoreRole.PlainVault,
            Path.GetFullPath(targetPath), token).ConfigureAwait(false);
        lease.VerifyHeld();
    }

    internal void VerifyHeldGenerationLease()
    {
        GenerationLease lease;
        lock (_leaseGate) lease = _generationLease ?? throw new InvalidOperationException("The operation requires a held wallet lease.");
        lease.VerifyHeld();
    }

    private DbConnection Open(bool allowUninitialized = false)
    {
        var connection = RelationalConnection.Open(DatabasePath, new SqliteConnectionStringBuilder { DataSource = DatabasePath }.ToString());
        try
        {
            if (!allowUninitialized && !MySqlSchema.IsManaged((MySqlConnection)RelationalConnection.Unwrap(connection), RelationalStoreRole.PlainVault))
                throw new InvalidDataException("The wallet database is not ready.");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }
    private Task<T> ReadAsync<T>(Func<DbConnection, T> read, CancellationToken token) => RunAsync(() =>
    { using var connection = Open(); using var budget = new QueryBudget(connection, token); return read(connection); }, token);
    private static Task RunAsync(Action work, CancellationToken token) => RunAsync(() => { work(); return true; }, token);
    private static Task<T> RunAsync<T>(Func<T> work, CancellationToken token) => Task.Run(() => { token.ThrowIfCancellationRequested(); return work(); }, token);
    private static PlainWalletEntry ReadEntry(DbDataReader reader) => new(reader.GetInt64(0), reader.GetString(1), (Chain)reader.GetInt32(2), reader.GetString(3), reader.GetInt64(4));
    private static string AddAddressParameters(DbCommand command, IEnumerable<string> addresses)
    {
        List<string> names = [];
        foreach (var address in addresses)
        {
            var name = "$address" + names.Count;
            command.Parameters.AddWithValue(name, address); names.Add(name);
        }
        return string.Join(',', names);
    }
    private static void ValidateIdentity(string value)
    { if (!Guid.TryParseExact(value, "N", out var id) || id == Guid.Empty || value != id.ToString("N")) throw new ArgumentException("The wallet identity is invalid."); }
    private OperationLeaseUse OperationLease()
    {
        lock (_leaseGate) return _generationLease is { } lease ? new(lease, owns: false) : new(StorageBackend.AcquireVaultLease(DatabasePath), owns: true);
    }
    private sealed class OperationLeaseUse(IDisposable lease, bool owns) : IDisposable
    {
        public void VerifyHeld() { if (lease is StorageBackend.IVerifiedLease verified) verified.VerifyHeld(); else if (lease is GenerationLease generation) generation.VerifyHeld(); }
        public void Dispose() { if (owns) lease.Dispose(); }
    }
    private sealed class GenerationLease(MySqlPlainWalletStore owner, IDisposable inner) : IDisposable, IAsyncDisposable
    {
        private bool _disposed;
        public void VerifyHeld()
        { ObjectDisposedException.ThrowIf(_disposed, this); if (inner is StorageBackend.IVerifiedLease verified) verified.VerifyHeld(); }
        public void Dispose()
        {
            lock (owner._leaseGate)
            {
                if (_disposed) return; _disposed = true;
                try { inner.Dispose(); }
                finally { if (ReferenceEquals(owner._generationLease, this)) owner._generationLease = null; }
            }
        }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
