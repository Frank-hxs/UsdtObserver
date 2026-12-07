using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

/// <summary>Owns only freshly created, randomly named test databases; never loads a production profile.</summary>
public sealed class MySqlShardFixture : IAsyncDisposable
{
    private readonly string _identity = Guid.NewGuid().ToString("N");
    private readonly HashSet<string> _owned = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);
    private readonly string _connectionString;
    public MySqlStorageOptions Options { get; }
    public string Root { get; }
    public string ProfilePath => Path.Combine(Root, "config", "mysql-storage.json");
    public string MonitorPath => Path.Combine(Root, "data", "observer.db");
    public string CatalogPath => Path.Combine(Root, "data", "catalog.db");
    public string VaultPath => Path.Combine(Root, "data", "wallet.db");
    public MySqlWalletShardSet Set => new(VaultPath);
    public ObserverStore Monitor => new(MonitorPath);
    public string MainWalletDatabase => MySqlWalletLayout.GetMainWalletDatabase(Options);

    private MySqlShardFixture(string connectionString, int shardCount)
    {
        _connectionString = connectionString;
        var prefix = "obs_shard_" + _identity[..12];
        var port = new MySqlConnectionStringBuilder(connectionString).Port;
        Options = new("127.0.0.1", port, "root", prefix + "_monitor", prefix + "_catalog", prefix + "_wallet",
            WalletPrivateKeysPlaintext: true, WalletShardCount: shardCount, WalletGenerationBatchSize: 32,
            WalletWriteConcurrency: 2, WalletBatchDelayMilliseconds: 500);
        Root = Path.Combine(Path.GetTempPath(), "ObserverMySqlShardFixtures", _identity);
    }

    public static async Task<MySqlShardFixture> CreateAsync(int shardCount = 4, bool prepareTopology = true)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The local fixture uses Windows protected credentials.");
        var credential = Environment.GetEnvironmentVariable("USDTOBSERVER_MYSQL_ADMIN_FILE")
            ?? throw new InvalidOperationException("Protected test credential is required.");
        var requestedPort = Environment.GetEnvironmentVariable("USDTOBSERVER_MYSQL_SHARD_TEST_PORT");
        var port = requestedPort == null ? 3306U : uint.Parse(requestedPort, System.Globalization.CultureInfo.InvariantCulture);
        if (port is 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var password = ProtectedData.Unprotect(await File.ReadAllBytesAsync(credential), null, DataProtectionScope.CurrentUser);
        MySqlShardFixture? fixture = null;
        try
        {
            var connection = new MySqlConnectionStringBuilder
            {
                Server = "127.0.0.1", Port = port, UserID = "root", Password = new UTF8Encoding(false, true).GetString(password),
                SslMode = MySqlSslMode.Required, Pooling = false, AllowUserVariables = true, UseAffectedRows = true,
                ConnectionTimeout = 5, DefaultCommandTimeout = 30, CancellationTimeout = 2
            };
            fixture = new(connection.ConnectionString, shardCount);
            Directory.CreateDirectory(fixture.Root);
            // CREATE succeeds before a name is tracked as owned. This also bounds cleanup after partial preparation.
            await using var server = fixture.CreateConnection(""); await server.OpenAsync();
            var names = MySqlWalletLayout.EnumerateTargets(fixture.Options).Select(target => target.Database).ToList();
            foreach (var name in names)
            {
                await using var create = server.CreateCommand();
                create.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(name) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
                await create.ExecuteNonQueryAsync(); fixture._owned.Add(name);
            }
            if (prepareTopology)
            {
                var prepared = await new MySqlConnectionSetupService(fixture.ProfilePath)
                    .PrepareEmptyTargetsAsync(new(fixture.Options, password));
                if (!prepared.CanUse) throw new InvalidDataException("Isolated shard preparation failed: " + prepared.ErrorCode);
            }
            else
            {
                foreach (var target in MySqlWalletLayout.EnumerateTargets(fixture.Options))
                {
                    if (target.Role == RelationalStoreRole.WalletTopology) continue;
                    await using var native = fixture.CreateConnection(target.Database); await native.OpenAsync();
                    MySqlSchema.Initialize(native, target.Role);
                }
            }
            MySqlStorageConfiguration.Save(fixture.ProfilePath, fixture.Options, password);
            MySqlStorageConfiguration.Load(fixture.ProfilePath, fixture.MonitorPath, fixture.CatalogPath, fixture.VaultPath);
            fixture.Monitor.Initialize();
            foreach (var shard in fixture.Set.Shards)
            {
                await shard.Wallet.InitializeAsync();
                await shard.Catalog.InitializeAsync();
            }
            return fixture;
        }
        catch { if (fixture != null) await fixture.DisposeAsync(); throw; }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    public MySqlConnection CreateConnection(string database) => new(new MySqlConnectionStringBuilder(_connectionString) { Database = database }.ConnectionString);

    /// <summary>Reserves only this fixture's absent, randomly named optional schema before testing first-use creation.</summary>
    public Task ReserveMainWalletDatabaseAsync() => ReserveOptionalDatabaseAsync(MainWalletDatabase);
    public Task ReserveHistoryDatabaseAsync() => ReserveOptionalDatabaseAsync(MySqlWalletLayout.GetWalletHistoryDatabase(Options));
    public Task ReserveDirectDatabaseAsync() => ReserveOptionalDatabaseAsync(MySqlWalletLayout.GetDirectPaymentsDatabase(Options));

    private async Task ReserveOptionalDatabaseAsync(string database)
    {
        if (!database.StartsWith("obs_shard_" + _identity[..12] + "_", StringComparison.Ordinal) || _owned.Contains(database))
            throw new InvalidOperationException("Unowned optional test database.");
        await using var server = CreateConnection(""); await server.OpenAsync();
        await using var query = server.CreateCommand();
        query.CommandText = "SELECT COUNT(*) FROM information_schema.schemata WHERE SCHEMA_NAME=@name";
        query.Parameters.AddWithValue("@name", database);
        if (Convert.ToInt64(await query.ExecuteScalarAsync()) != 0)
            throw new InvalidOperationException("The optional test database must not already exist.");
        _reserved.Add(database);
    }

    public MySqlConnection OpenMainWalletNative()
    {
        if (!_reserved.Contains(MainWalletDatabase)) throw new InvalidOperationException("Unreserved optional test database.");
        var connection = CreateConnection(MainWalletDatabase);
        try { connection.Open(); return connection; } catch { connection.Dispose(); throw; }
    }

    public MySqlConnection OpenNative(RelationalStoreRole role, int index = 0)
    {
        var database = role switch
        {
            RelationalStoreRole.Monitor => Options.MonitorDatabase,
            RelationalStoreRole.Catalog => MySqlWalletLayout.GetCatalogDatabase(Options, index),
            RelationalStoreRole.PlainVault => MySqlWalletLayout.GetVaultDatabase(Options, index),
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
        if (!_owned.Contains(database)) throw new InvalidOperationException("Unowned test database.");
        var connection = CreateConnection(database);
        try { connection.Open(); return connection; } catch { connection.Dispose(); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        WalletShardRegistry.Remove(VaultPath);
        StorageRegistry.Remove(MonitorPath);
        for (var index = 0; index < Options.WalletShardCount; index++)
        {
            StorageRegistry.Remove(MySqlWalletLayout.GetLogicalPath(CatalogPath, index));
            StorageRegistry.Remove(MySqlWalletLayout.GetLogicalPath(VaultPath, index));
        }
        if (_owned.Count > 0 || _reserved.Count > 0)
        {
            await using var server = CreateConnection(""); await server.OpenAsync();
            foreach (var database in _owned.Concat(_reserved).Distinct(StringComparer.Ordinal).ToArray())
            {
                if (!database.StartsWith("obs_shard_" + _identity[..12] + "_", StringComparison.Ordinal))
                    throw new InvalidOperationException("Unowned database cleanup target.");
                await using var drop = server.CreateCommand();
                drop.CommandText = "DROP DATABASE " + (_reserved.Contains(database) ? "IF EXISTS " : "") + MySqlSchema.Quote(database);
                await drop.ExecuteNonQueryAsync(); _owned.Remove(database); _reserved.Remove(database);
            }
        }
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ObserverMySqlShardFixtures")) + Path.DirectorySeparatorChar;
        var resolved = Path.GetFullPath(Root);
        if (!resolved.StartsWith(parent, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(resolved) != _identity)
            throw new InvalidOperationException("Unowned directory cleanup target.");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(resolved)) Directory.Delete(resolved, true);
    }
}
