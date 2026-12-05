using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class MySqlFactAttribute : FactAttribute
{
    public MySqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("USDTOBSERVER_MYSQL_ADMIN_FILE")))
            Skip = "需要显式提供本机 MySQL 集成测试凭据文件";
    }
}

/// <summary>Every connection and DROP is confined to schemas created successfully by this fixture.</summary>
public sealed class MySqlFixture : IAsyncDisposable
{
    private readonly string _identity = Guid.NewGuid().ToString("N");
    private readonly Dictionary<RelationalStoreRole, string> _databases = [];
    private readonly HashSet<string> _owned = new(StringComparer.Ordinal);
    private readonly string _adminConnection;
    public IReadOnlyList<RelationalStoreRole> Roles { get; }
    public string Root { get; }
    public string MonitorPath => Path.Combine(Root, "observer.db");
    public string CatalogPath => Path.Combine(Root, "Wallets", "catalog.db");
    public string VaultPath => Path.Combine(Root, "Wallets", "vault.db");
    public ObserverStore Monitor => new(MonitorPath);
    public OwnWalletCatalogStore Catalog => new(CatalogPath, MonitorPath);
    public WalletVaultStore Vault => new(VaultPath, MonitorPath, CatalogPath);

    private MySqlFixture(string adminConnection, bool plaintext)
    {
        _adminConnection = adminConnection;
        Roles = [RelationalStoreRole.Monitor, RelationalStoreRole.Catalog, plaintext ? RelationalStoreRole.PlainVault : RelationalStoreRole.Vault];
        Root = Path.Combine(Path.GetTempPath(), "ObserverMySqlIntegrationFixtures", _identity);
        foreach (var role in Roles) _databases.Add(role, "obs_it_" + _identity[..8] + "_" + role.ToString().ToLowerInvariant());
    }

    public static async Task<MySqlFixture> CreateAsync(bool initializeSchemas = true, bool plaintext = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("本机 MySQL 集成测试使用 Windows DPAPI 凭据");
        var path = Environment.GetEnvironmentVariable("USDTOBSERVER_MYSQL_ADMIN_FILE");
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("MySQL 集成测试凭据未提供");
        var secret = ProtectedData.Unprotect(await File.ReadAllBytesAsync(path), null, DataProtectionScope.CurrentUser);
        string connectionString;
        try
        {
            connectionString = new MySqlConnectionStringBuilder
            {
                Server = "127.0.0.1", Port = 3306, UserID = "root", Password = new UTF8Encoding(false, true).GetString(secret),
                SslMode = MySqlSslMode.Required, Pooling = false, AllowUserVariables = true, UseAffectedRows = true,
                ConnectionTimeout = 10, DefaultCommandTimeout = 30
            }.ToString();
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
        var fixture = new MySqlFixture(connectionString, plaintext);
        try
        {
            Directory.CreateDirectory(fixture.Root);
            await using var admin = new MySqlConnection(connectionString); await admin.OpenAsync();
            foreach (var role in fixture.Roles)
            {
                var name = fixture._databases[role];
                await using var create = admin.CreateCommand(); create.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(name) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
                await create.ExecuteNonQueryAsync(); fixture._owned.Add(name);
                using var connection = fixture.OpenNative(role);
                if (initializeSchemas) MySqlSchema.Initialize(connection, role);
                var logical = fixture.PathFor(role);
                StorageRegistry.Register(logical, new MySqlTarget(role, name, fixture._adminConnection));
            }
            return fixture;
        }
        catch { await fixture.DisposeAsync(); throw; }
    }

    public MySqlConnection OpenNative(RelationalStoreRole role)
    {
        if (!_owned.Contains(_databases[role])) throw new InvalidOperationException("测试数据库不属于此上下文");
        var builder = new MySqlConnectionStringBuilder(_adminConnection) { Database = _databases[role] };
        var connection = new MySqlConnection(builder.ToString());
        try { connection.Open(); return connection; } catch { connection.Dispose(); throw; }
    }

    private string PathFor(RelationalStoreRole role) => role switch { RelationalStoreRole.Monitor => MonitorPath, RelationalStoreRole.Catalog => CatalogPath, RelationalStoreRole.Vault or RelationalStoreRole.PlainVault => VaultPath, _ => throw new ArgumentOutOfRangeException(nameof(role)) };

    public async ValueTask DisposeAsync()
    {
        foreach (var role in Roles) StorageRegistry.Remove(PathFor(role));
        if (_owned.Count > 0)
        {
            await using var admin = new MySqlConnection(_adminConnection); await admin.OpenAsync();
            foreach (var database in _owned.ToArray())
            {
                if (!_databases.Values.Contains(database, StringComparer.Ordinal) || !database.StartsWith("obs_it_" + _identity[..8] + "_", StringComparison.Ordinal))
                    throw new InvalidOperationException("测试数据库清理目标未通过所有权检查");
                await using var drop = admin.CreateCommand(); drop.CommandText = "DROP DATABASE " + MySqlSchema.Quote(database);
                await drop.ExecuteNonQueryAsync(); _owned.Remove(database);
            }
        }
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ObserverMySqlIntegrationFixtures")) + Path.DirectorySeparatorChar;
        var resolved = Path.GetFullPath(Root);
        if (!resolved.StartsWith(parent, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(resolved) != _identity)
            throw new InvalidOperationException("测试文件清理目标未通过所有权检查");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(resolved)) Directory.Delete(resolved, true);
    }
}
