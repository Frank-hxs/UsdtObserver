using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

public static partial class MySqlStorageConfiguration
{
    public static string? ActiveConfigurationPath { get; private set; }
    private sealed record Profile(int Version, MySqlStorageOptions Options, string ProtectedPassword);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void Save(string configurationPath, MySqlStorageOptions options, byte[] passwordUtf8)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Database credentials require Windows user protection.");
        Validate(options);
        ArgumentNullException.ThrowIfNull(passwordUtf8);
        if (passwordUtf8.Length > 4096) throw new ArgumentOutOfRangeException(nameof(passwordUtf8));
        _ = StrictUtf8.GetCharCount(passwordUtf8);
        var password = passwordUtf8.ToArray();
        string? pending = null;
        try
        {
            var path = Path.GetFullPath(configurationPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            pending = path + ".pending-" + Guid.NewGuid().ToString("N");
            var encrypted = ProtectedData.Protect(password, null, DataProtectionScope.CurrentUser);
            var profile = new Profile(1, options, Convert.ToBase64String(encrypted));
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(profile);
                file.Write(json); file.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
            if (pending != null && File.Exists(pending)) File.Delete(pending);
        }
    }

    public static MySqlStorageOptions Load(string configurationPath, string monitoringLogicalPath, string catalogLogicalPath, string vaultLogicalPath)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Database credentials require Windows user protection.");
        var file = new FileInfo(Path.GetFullPath(configurationPath));
        if (!file.Exists || file.Length is < 1 or > 65536) throw new InvalidDataException("Database configuration is missing or invalid.");
        var profile = JsonSerializer.Deserialize<Profile>(File.ReadAllBytes(file.FullName));
        if (profile is not { Version: 1 }) throw new InvalidDataException("Database configuration version is unsupported.");
        Validate(profile.Options);
        var password = ProtectedData.Unprotect(Convert.FromBase64String(profile.ProtectedPassword), null, DataProtectionScope.CurrentUser);
        try
        {
            if (password.Length > 4096) throw new InvalidDataException("Database credential is invalid.");
            // The provider authentication API requires a managed string. Never serialize or log it.
            var secret = StrictUtf8.GetString(password);
            var options = profile.Options;
            var targets = new List<(string Path, MySqlTarget Target)>
            { (monitoringLogicalPath, Target(options, RelationalStoreRole.Monitor, options.MonitorDatabase, secret)) };
            for (var index = 0; index < options.WalletShardCount; index++)
            {
                targets.Add((MySqlWalletLayout.GetLogicalPath(catalogLogicalPath, index),
                    Target(options, RelationalStoreRole.Catalog, MySqlWalletLayout.GetCatalogDatabase(options, index), secret)));
                targets.Add((MySqlWalletLayout.GetLogicalPath(vaultLogicalPath, index),
                    Target(options, options.WalletPrivateKeysPlaintext ? RelationalStoreRole.PlainVault : RelationalStoreRole.Vault,
                        MySqlWalletLayout.GetVaultDatabase(options, index), secret)));
            }
            foreach (var target in targets) StorageRegistry.Register(target.Path, target.Target);
            WalletShardRegistry.Register(options, monitoringLogicalPath, catalogLogicalPath, vaultLogicalPath);
            ActiveConfigurationPath = file.FullName;
            return options;
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private static MySqlTarget Target(MySqlStorageOptions options, RelationalStoreRole role, string database, string password)
    {
        var connection = new MySqlConnectionStringBuilder
        {
            Server = options.Server, Port = options.Port, UserID = options.UserId, Password = password, Database = database,
            // A separate idle pool per shard would reserve hundreds of connections on a 64-shard installation.
            // Wallet concurrency is bounded by its worker; monitoring keeps its independent reusable pool.
            Pooling = options.WalletShardCount == 1 || role == RelationalStoreRole.Monitor,
            MinimumPoolSize = 0, MaximumPoolSize = 8, ConnectionTimeout = 5,
            DefaultCommandTimeout = 30, CancellationTimeout = 2, AllowUserVariables = true,
            UseAffectedRows = true, ConnectionReset = true, PersistSecurityInfo = false, SslMode = MySqlSslMode.Required
        };
        return new(role, database, connection.ConnectionString);
    }

    private static void Validate(MySqlStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Server) || options.Server.Length > 253 ||
            options.Server.IndexOfAny([',', ';', '/', '\\', '\r', '\n']) >= 0 || Uri.CheckHostName(options.Server) == UriHostNameType.Unknown)
            throw new ArgumentException("The MySQL server name is invalid.", nameof(options));
        if (options.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(options.UserId) || options.UserId.Length > 32)
            throw new ArgumentException("Database endpoint is invalid.", nameof(options));
        MySqlWalletLayout.Validate(options);
    }

}
