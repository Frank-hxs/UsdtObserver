using System.Security.Cryptography;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>Imported main wallets have their own managed schema and never enter generated-wallet catalogs.</summary>
public sealed partial class MySqlMainWalletStore
{
    private readonly string _baseVaultPath;

    // Construction is deliberately offline: an optional wallet feature must never prevent monitoring startup.
    public MySqlMainWalletStore(string baseVaultPath) => _baseVaultPath = Path.GetFullPath(baseVaultPath);

    public string DatabaseLocation => WalletShardRegistry.TryGetByVault(_baseVaultPath, out var registration)
        ? "MySQL / " + MySqlWalletLayout.GetMainWalletDatabase(registration.Options) : "MySQL / 主钱包库尚未配置";

    public Task<MainWalletPage> ReadPageAsync(long? afterId = null, int pageSize = 100, CancellationToken token = default)
    {
        if (afterId < 0 || pageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(pageSize));
        return RunAsync(async () =>
        {
            var context = Resolve(_baseVaultPath);
            await using var connection = context.CreateConnection(context.Database);
            if (!await OpenExistingAsync(connection, token).ConfigureAwait(false)) return new MainWalletPage([], null, false);
            if (!await VerifyExistingAsync(connection, token).ConfigureAwait(false)) return new MainWalletPage([], null, false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT Id,Chain,Address,Label,PrivateKeyHex IS NOT NULL,ImportedUtc FROM MainWallets WHERE Id>@after ORDER BY Id LIMIT @limit";
            command.Parameters.AddWithValue("@after", afterId ?? 0); command.Parameters.AddWithValue("@limit", pageSize + 1);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            List<MainWalletEntry> rows = [];
            while (await reader.ReadAsync(token).ConfigureAwait(false)) rows.Add(ReadEntry(reader));
            var more = rows.Count > pageSize;
            if (more) rows.RemoveAt(rows.Count - 1);
            return new MainWalletPage(rows, more ? rows[^1].Id : null, true);
        }, token);
    }

    /// <summary>Copies the caller-owned key and clears its own copy on every completion path.</summary>
    public async Task<MainWalletEntry> ImportPrivateKeyAsync(string label, byte[] privateKey, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var normalizedLabel = NormalizeLabel(label);
        if (privateKey is not { Length: 32 }) throw new MainWalletException("InvalidPrivateKey");
        var copy = privateKey.ToArray();
        try
        {
            string address;
            try { address = TronWalletGenerator.DeriveAddress(copy); }
            catch (ArgumentException) { throw new MainWalletException("InvalidPrivateKey"); }
            return await RunAsync(async () =>
            {
                var context = Resolve(_baseVaultPath);
                if (!context.Registration.Options.WalletPrivateKeysPlaintext) throw new MainWalletException("PlaintextRequired");
                await MySqlWalletTopology.VerifyRuntimeAsync(_baseVaultPath, token).ConfigureAwait(false);
                using var leases = AcquireAllWalletLeases(context, token);
                await MySqlWalletTopology.VerifyRuntimeAsync(_baseVaultPath, token).ConfigureAwait(false);
                // Shard zero retains wallets created before sharding. Search every shard, not only the current hash route.
                await RejectGeneratedAddressAsync(context, address, token).ConfigureAwait(false);
                await PrepareAsync(context, token).ConfigureAwait(false);
                await using var connection = context.CreateConnection(context.Database);
                await connection.OpenAsync(token).ConfigureAwait(false);
                MySqlSchema.VerifyManagedStructure(connection, RelationalStoreRole.MainWallet, token);
                await using var transaction = await connection.BeginTransactionAsync(token).ConfigureAwait(false);
                await using var command = connection.CreateCommand(); command.Transaction = transaction;
                command.CommandText = "SELECT Id FROM MainWallets WHERE Chain=2 AND Address=@address";
                command.Parameters.AddWithValue("@address", address);
                if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) != null) throw new MainWalletException("AlreadyImported");
                var imported = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                command.CommandText = "INSERT INTO MainWallets(Chain,Address,Label,PrivateKeyHex,ImportedUtc) VALUES(2,@address,@label,@key,@created)";
                command.Parameters.AddWithValue("@label", normalizedLabel);
                command.Parameters.AddWithValue("@key", Convert.ToHexString(copy).ToLowerInvariant());
                command.Parameters.AddWithValue("@created", imported);
                try
                {
                    if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw new MainWalletException("DatabaseUnavailable");
                }
                catch (MySqlException exception) when (exception.Number == 1062) { throw new MainWalletException("AlreadyImported"); }
                finally { command.Parameters.Clear(); }
                var id = command.LastInsertedId;
                token.ThrowIfCancellationRequested(); leases.VerifyHeld();
                await transaction.CommitAsync(token).ConfigureAwait(false);
                return new MainWalletEntry(id, Chain.Tron, address, normalizedLabel, true, imported);
            }, token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }

    /// <summary>按地址读取主钱包私钥（32 字节，调用方负责清零）。仅用于代付签名，失败映射为稳定错误码。</summary>
    public Task<byte[]?> ReadPrivateKeyAsync(string address, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(address)) throw new ArgumentException("地址不能为空", nameof(address));
        return RunAsync(async () =>
        {
            var context = Resolve(_baseVaultPath);
            await using var connection = context.CreateConnection(context.Database);
            if (!await OpenExistingAsync(connection, token).ConfigureAwait(false)) return null;
            if (!await VerifyExistingAsync(connection, token).ConfigureAwait(false)) return null;
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT PrivateKeyHex FROM MainWallets WHERE Chain=2 AND Address=@address";
            command.Parameters.AddWithValue("@address", address);
            var hex = (string?)await command.ExecuteScalarAsync(token).ConfigureAwait(false);
            if (hex == null) return null;
            if (hex.Length != 64) throw new MainWalletException("InvalidPrivateKey");
            byte[] key;
            try { key = Convert.FromHexString(hex); }
            catch (FormatException) { throw new MainWalletException("InvalidPrivateKey"); }
            if (TronWalletGenerator.DeriveAddress(key) != address) throw new MainWalletException("InvalidPrivateKey");
            return key;
        }, token);
    }

    /// <summary>主钱包地址列表（含是否有私钥），供代付确认窗选择。</summary>
    public Task<IReadOnlyList<MainWalletEntry>> ReadAllEntriesAsync(CancellationToken token = default) =>
        ReadPageAllAsync(token);

    private async Task<IReadOnlyList<MainWalletEntry>> ReadPageAllAsync(CancellationToken token)
    {
        List<MainWalletEntry> rows = [];
        long? cursor = null;
        while (true)
        {
            var page = await ReadPageAsync(cursor, 100, token).ConfigureAwait(false);
            if (!page.IsInitialized) break;
            rows.AddRange(page.Rows);
            if (page.NextCursor == null) break;
            cursor = page.NextCursor;
        }
        return rows;
    }

    public Task BackupAsync(string targetPath, CancellationToken token = default) => RunAsync(async () =>
    {
        var context = Resolve(_baseVaultPath);
        var target = Path.GetFullPath(targetPath);
        if (StorageRegistry.IsMySql(target) || string.Equals(target, _baseVaultPath, StringComparison.OrdinalIgnoreCase))
            throw new MainWalletException("BackupFailed");
        await using var connection = context.CreateConnection(context.Database);
        if (!await OpenExistingAsync(connection, token).ConfigureAwait(false) ||
            !await VerifyExistingAsync(connection, token).ConfigureAwait(false)) throw new MainWalletException("NotInitialized");
        // A repeatable-read snapshot covers this independent schema, so generation and monitoring keep running.
        await MySqlSnapshot.ExportAsync(connection, RelationalStoreRole.MainWallet, target, token).ConfigureAwait(false);
        return true;
    }, token, "BackupFailed");

    /// <summary>Called only while the generating store holds its vault lease; main imports require all those same leases.</summary>
    internal static void RejectMainWallets(string vaultMemberPath, IReadOnlyCollection<string> addresses, CancellationToken token)
    {
        if (!WalletShardRegistry.TryGetByWalletMember(vaultMemberPath, out var registration)) return;
        RunAsync(async () =>
        {
            Context context;
            try { context = Resolve(registration.VaultPath); }
            // A name colliding with an existing configured role cannot ever enable main-wallet imports.
            catch (MainWalletException exception) when (exception.Code == "DatabaseNameConflict") { return true; }
            await using var connection = context.CreateConnection(context.Database);
            if (!await OpenExistingAsync(connection, token).ConfigureAwait(false)) return true;
            if (!await VerifyExistingAsync(connection, token, fullStructure: false).ConfigureAwait(false)) return true;
            await using var command = connection.CreateCommand();
            var parameters = new List<string>(addresses.Count);
            foreach (var address in addresses)
            {
                var parameter = "@a" + parameters.Count;
                parameters.Add(parameter); command.Parameters.AddWithValue(parameter, address);
            }
            command.CommandText = "SELECT Id FROM MainWallets WHERE Chain=2 AND Address IN (" + string.Join(',', parameters) + ") LIMIT 1";
            if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) != null) throw new MainWalletException("MainWalletConflict");
            return true;
        }, token).GetAwaiter().GetResult();
    }

    private static Context Resolve(string baseVaultPath)
    {
        if (!WalletShardRegistry.TryGetByVault(baseVaultPath, out var registration) ||
            !StorageRegistry.TryGet(baseVaultPath, out var target) || target.Role is not (RelationalStoreRole.PlainVault or RelationalStoreRole.Vault))
            throw new MainWalletException("DatabaseUnavailable");
        var database = MySqlWalletLayout.GetMainWalletDatabase(registration.Options);
        if (MySqlWalletLayout.EnumerateTargets(registration.Options).Any(candidate => string.Equals(candidate.Database, database, StringComparison.OrdinalIgnoreCase)))
            throw new MainWalletException("DatabaseNameConflict");
        return new Context(registration, target, database);
    }

    private static string NormalizeLabel(string value)
    {
        if (value == null) throw new MainWalletException("InvalidLabel");
        var result = value.Trim();
        if (result.Length > 128 || result.Any(char.IsControl)) throw new MainWalletException("InvalidLabel");
        return result;
    }

    private static async Task<bool> OpenExistingAsync(MySqlConnection connection, CancellationToken token)
    {
        try { await connection.OpenAsync(token).ConfigureAwait(false); return true; }
        catch (MySqlException exception) when (exception.Number == 1049) { return false; }
    }

    private static async Task<bool> VerifyExistingAsync(MySqlConnection connection, CancellationToken token, bool fullStructure = true)
    {
        await using var tables = connection.CreateCommand();
        tables.CommandText = "SELECT TABLE_NAME FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE()";
        var count = 0; var hasMetadata = false;
        await using (var reader = await tables.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                count++;
                hasMetadata |= string.Equals(reader.GetString(0), MySqlSchema.MetadataTable, StringComparison.OrdinalIgnoreCase);
            }
        if (count == 0) return false;
        if (!hasMetadata) throw new MainWalletException("SchemaRejected");
        if (fullStructure) MySqlSchema.VerifyManagedStructure(connection, RelationalStoreRole.MainWallet, token);
        else if (!MySqlSchema.IsManaged(connection, RelationalStoreRole.MainWallet)) throw new MainWalletException("SchemaRejected");
        return true;
    }

    private static async Task PrepareAsync(Context context, CancellationToken token)
    {
        await using (var existing = context.CreateConnection(context.Database))
        {
            if (await OpenExistingAsync(existing, token).ConfigureAwait(false))
            {
                MySqlSchema.Initialize(existing, RelationalStoreRole.MainWallet, token); return;
            }
        }
        await using (var server = context.CreateConnection(""))
        {
            await server.OpenAsync(token).ConfigureAwait(false);
            await using var create = server.CreateCommand();
            create.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(context.Database) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
            try { await create.ExecuteNonQueryAsync(token).ConfigureAwait(false); }
            catch (MySqlException exception) when (exception.Number == 1007) { }
        }
        await using var connection = context.CreateConnection(context.Database);
        await connection.OpenAsync(token).ConfigureAwait(false);
        MySqlSchema.Initialize(connection, RelationalStoreRole.MainWallet, token);
    }

    private static WalletLeaseSet AcquireAllWalletLeases(Context context, CancellationToken token)
    {
        var leases = new WalletLeaseSet();
        try
        {
            for (var index = 0; index < context.Registration.Options.WalletShardCount; index++)
            {
                token.ThrowIfCancellationRequested();
                try { leases.Items.Add(StorageBackend.AcquireVaultLease(MySqlWalletLayout.GetLogicalPath(context.Registration.VaultPath, index))); }
                catch (InvalidOperationException) { throw new MainWalletException("GenerationBusy"); }
            }
            return leases;
        }
        catch { leases.Dispose(); throw; }
    }

    private static async Task RejectGeneratedAddressAsync(Context context, string address, CancellationToken token)
    {
        for (var index = 0; index < context.Registration.Options.WalletShardCount; index++)
        {
            var wallet = MySqlWalletLayout.GetVaultDatabase(context.Registration.Options, index);
            var catalog = MySqlWalletLayout.GetCatalogDatabase(context.Registration.Options, index);
            foreach (var source in new[] { (Database: wallet, Table: "PlainWallets"), (Database: catalog, Table: "OwnWallets") })
            {
                await using var connection = context.CreateConnection(source.Database);
                await connection.OpenAsync(token).ConfigureAwait(false);
                var role = source.Table == "PlainWallets" ? RelationalStoreRole.PlainVault : RelationalStoreRole.Catalog;
                if (!MySqlSchema.IsManaged(connection, role)) throw new MainWalletException("SchemaRejected");
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT Id FROM " + MySqlSchema.Quote(source.Table) + " WHERE " +
                    (role == RelationalStoreRole.Catalog ? "Chain=2 AND " : "") + "Address=@address LIMIT 1";
                command.Parameters.AddWithValue("@address", address);
                if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) != null) throw new MainWalletException("GeneratedWalletConflict");
            }
        }
    }

    private static MainWalletEntry ReadEntry(MySqlDataReader reader) =>
        new(reader.GetInt64(0), (Chain)reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.GetInt64(5));

    private static Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken token, string fallback = "DatabaseUnavailable") => Task.Run(async () =>
    {
        try { token.ThrowIfCancellationRequested(); return await operation().ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (MainWalletException) { throw; }
        catch (InvalidDataException) { throw new MainWalletException("SchemaRejected"); }
        catch (MySqlException exception) when (exception.Number is 1044 or 1142 or 1143 or 1227)
        { throw new MainWalletException("PermissionDenied"); }
        // Never retain an underlying provider exception: MySQL diagnostics can include submitted field values.
        catch (Exception) { throw new MainWalletException(fallback); }
    }, token);

    private sealed class Context(WalletShardRegistration registration, MySqlTarget vaultTarget, string database)
    {
        public WalletShardRegistration Registration { get; } = registration;
        public string Database { get; } = database;
        public MySqlConnection CreateConnection(string name) => new(new MySqlConnectionStringBuilder(vaultTarget.ConnectionString)
        { Database = name, Pooling = false, DefaultCommandTimeout = 15, ConnectionTimeout = 5 }.ConnectionString);
    }

    private sealed class WalletLeaseSet : IDisposable
    {
        public List<IDisposable> Items { get; } = [];
        public void VerifyHeld()
        {
            foreach (var lease in Items)
                if (lease is StorageBackend.IVerifiedLease verified) verified.VerifyHeld();
        }
        public void Dispose()
        {
            for (var index = Items.Count - 1; index >= 0; index--) Items[index].Dispose();
            Items.Clear();
        }
    }
}
