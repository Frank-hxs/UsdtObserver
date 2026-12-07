using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.MySqlAdmin;

internal static class Program
{
    private static bool _cutoverPublished;
    private sealed record Prepared(MySqlStorageOptions Options, string ProfilePath, string Prefix);
    private sealed record ShardReadback(int Index, string CatalogDatabase, string WalletDatabase, long CatalogEntries,
        long ActualCatalogRows, long GeneratedWallets, long ActualWalletRows, bool PlaintextKeyFieldsValid, bool? SampleKeyMatchesAddress);
    public static async Task<int> Main(string[] args)
    {
        if (args.Length < 2) return 2;
        try
        {
            if (args is ["relocate-profile", var legacyDirectory, var programDirectory])
            {
                var paths = new ApplicationPaths(programDirectory);
                var imported = paths.MigrateLegacyConfiguration(legacyDirectory);
                Emit(new { Imported = imported, Configuration = paths.MySqlConfigurationPath,
                    Files = Directory.Exists(paths.ConfigurationDirectory)
                        ? Directory.GetFiles(paths.ConfigurationDirectory).Select(path => new
                        { Name = Path.GetFileName(path), Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) }).ToArray()
                        : [] });
                return 0;
            }
            if (args is ["status", var configuration])
            {
                await StatusAsync(configuration);
                return 0;
            }
            if (args is ["import-local", var appDirectory, var sqliteDirectory, var mode])
                return await LocalSqliteImport.RunAsync(appDirectory, sqliteDirectory, mode);
            await using var admin = await OpenAdminAsync(args[1]);
            switch (args[0])
            {
                case "inspect":
                    await using (var command = admin.CreateCommand())
                    {
                        command.CommandText = "SELECT VERSION(),@@port";
                        await using var reader = await command.ExecuteReaderAsync(); await reader.ReadAsync();
                        Emit(new { Connected = true, Version = reader.GetString(0), Port = reader.GetInt32(1) });
                    }
                    return 0;
                case "prepare" when args.Length is 3 or 4:
                    var shardCount = 1;
                    if (args.Length == 4 && !int.TryParse(args[3], out shardCount)) return 2;
                    var prepared = await PrepareAsync(admin, args[2], live: false, shardCount);
                    Emit(new { Prepared = true, Profile = prepared.ProfilePath, prepared.Options.MonitorDatabase, prepared.Options.CatalogDatabase, prepared.Options.VaultDatabase, prepared.Options.WalletShardCount });
                    return 0;
                case "cleanup" when args.Length == 3:
                    await CleanupTestAsync(admin, args[2]); Emit(new { Cleaned = true }); return 0;
                case "migrate" when args.Length == 5:
                    await MigrateAsync(admin, args[2], args[3], args[4]); return 0;
                default: return 2;
            }
        }
        catch (MySqlException exception)
        {
            Emit(new { Success = _cutoverPublished, CutoverPublished = _cutoverPublished, Error = "MySqlOperationFailed", Number = exception.Number }); return _cutoverPublished ? 0 : 1;
        }
        catch (Exception exception)
        {
            Emit(new { Success = _cutoverPublished, CutoverPublished = _cutoverPublished, Error = exception.GetType().Name }); return _cutoverPublished ? 0 : 1;
        }
    }

    private static async Task StatusAsync(string configuration)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(configuration))!;
        var applicationPaths = string.Equals(Path.GetFileName(root), "config", StringComparison.OrdinalIgnoreCase)
            ? new ApplicationPaths(Directory.GetParent(root)!.FullName) : null;
        var monitorPath = applicationPaths?.MonitoringDatabasePath ?? Path.Combine(root, "observer.db");
        var catalogPath = applicationPaths?.CatalogDatabasePath ?? Path.Combine(root, "Wallets", "catalog.db");
        var walletPath = applicationPaths?.WalletDatabasePath ?? Path.Combine(root, "Wallets", "wallet-vault.db");
        var options = MySqlStorageConfiguration.Load(configuration, monitorPath, catalogPath, walletPath);
        var monitor = new ObserverStore(monitorPath);
        monitor.ValidateIntegrity();
        var configs = monitor.Configs();
        foreach (var config in configs) _ = monitor.Position(config.Id);
        foreach (var chain in Enum.GetValues<Chain>()) _ = monitor.Connection(chain);
        await MySqlWalletTopology.VerifyRuntimeAsync(walletPath);
        long catalogCount = 0;
        long? walletCount = null;
        long? actualWalletRows = null;
        bool? plaintextKeyFieldsValid = null, sampleKeyMatchesAddress = null;
        var shards = new List<ShardReadback>();
        if (options.WalletPrivateKeysPlaintext)
        {
            foreach (var shard in new MySqlWalletShardSet(walletPath).Shards)
            {
                var catalogEntries = StorageBackend.HasData(shard.Catalog.DatabasePath) ? (await shard.Catalog.SummaryAsync()).Count : 0;
                long catalogRows;
                using (var catalogConnection = RelationalConnection.Open(shard.Catalog.DatabasePath, ""))
                using (var catalogCommand = RelationalConnection.Unwrap(catalogConnection).CreateCommand())
                { catalogCommand.CommandText = "SELECT COUNT(*) FROM OwnWallets"; catalogRows = Convert.ToInt64(catalogCommand.ExecuteScalar()); }
                var saved = await shard.Wallet.HasDataAsync() ? (await shard.Wallet.SummaryAsync()).Count : 0;
                using var connection = RelationalConnection.Open(shard.Wallet.DatabasePath, "");
                using var command = RelationalConnection.Unwrap(connection).CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM PlainWallets";
                var rows = Convert.ToInt64(command.ExecuteScalar());
                command.CommandText = "SELECT COUNT(*) FROM PlainWallets WHERE PrivateKeyHex NOT REGEXP '^[0-9a-fA-F]{64}$'";
                var fieldsValid = Convert.ToInt64(command.ExecuteScalar()) == 0;
                bool? sampleMatches = null;
                if (rows > 0)
                {
                    var sample = (await shard.Wallet.ReadPageAsync(pageSize: 1)).Rows.Single();
                    var key = Convert.FromHexString(await shard.Wallet.ReadPrivateKeyHexAsync(sample.KeyId));
                    try { sampleMatches = TronWalletGenerator.DeriveAddress(key) == sample.Address; }
                    finally { CryptographicOperations.ZeroMemory(key); }
                }
                if (rows != saved || catalogRows != catalogEntries || !fieldsValid || sampleMatches == false)
                    throw new InvalidDataException("WalletReadbackVerificationFailed");
                shards.Add(new(shard.Index, MySqlWalletLayout.GetCatalogDatabase(options, shard.Index), MySqlWalletLayout.GetVaultDatabase(options, shard.Index),
                    catalogEntries, catalogRows, saved, rows, fieldsValid, sampleMatches));
            }
            catalogCount = shards.Sum(shard => shard.CatalogEntries); walletCount = shards.Sum(shard => shard.GeneratedWallets);
            actualWalletRows = shards.Sum(shard => shard.ActualWalletRows); plaintextKeyFieldsValid = shards.All(shard => shard.PlaintextKeyFieldsValid);
            sampleKeyMatchesAddress = actualWalletRows > 0 ? shards.All(shard => shard.SampleKeyMatchesAddress != false) : null;
        }
        else catalogCount = (await new OwnWalletCatalogStore(catalogPath, monitorPath).SummaryAsync()).Count;
        Emit(new { Connected = true, MonitoringStateReadable = true, MonitorCount = configs.Count,
            EnabledMonitorCount = configs.Count(config => config.Enabled), monitor.AutoStart,
            ShardCount = options.WalletShardCount, Shards = shards,
            CatalogEntries = catalogCount, GeneratedWallets = walletCount,
            ActualWalletRows = actualWalletRows, PlaintextKeyFieldsValid = plaintextKeyFieldsValid,
            SampleKeyMatchesAddress = sampleKeyMatchesAddress,
            options.MonitorDatabase, options.CatalogDatabase, options.VaultDatabase,
            options.WalletPrivateKeysPlaintext });
    }

    private static async Task<MySqlConnection> OpenAdminAsync(string credentialPath)
    {
        var bytes = ProtectedData.Unprotect(await File.ReadAllBytesAsync(credentialPath), null, DataProtectionScope.CurrentUser);
        try
        {
            var builder = new MySqlConnectionStringBuilder
            {
                Server = "127.0.0.1", Port = 3306, UserID = "root", Password = new UTF8Encoding(false, true).GetString(bytes),
                Pooling = false, SslMode = MySqlSslMode.Required, ConnectionTimeout = 10, DefaultCommandTimeout = 60,
                AllowUserVariables = true, UseAffectedRows = true, PersistSecurityInfo = true
            };
            var connection = new MySqlConnection(builder.ConnectionString);
            try { await connection.OpenAsync(); return connection; } catch { await connection.DisposeAsync(); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<Prepared> PrepareAsync(MySqlConnection admin, string profilePath, bool live, int shardCount = 1)
    {
        if (File.Exists(profilePath)) throw new InvalidOperationException("ProfileAlreadyExists");
        if (live && shardCount != 1) throw new InvalidOperationException("LiveMigrationRequiresSingleShard");
        var identity = Guid.NewGuid().ToString("N")[..8];
        var prefix = (live ? "obs_live_" : "obs_ui_") + identity;
        var user = prefix + "_app";
        var options = new MySqlStorageOptions("127.0.0.1", 3306, user, prefix + "_monitor", prefix + "_catalog", prefix + "_wallet", WalletPrivateKeysPlaintext: true, WalletShardCount: shardCount);
        MySqlWalletLayout.Validate(options);
        var password = Encoding.UTF8.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        List<string> created = []; var userCreated = false;
        try
        {
            using (var command = admin.CreateCommand())
            {
                command.CommandText = "CREATE USER '" + user + "'@'localhost' IDENTIFIED BY @password";
                command.Parameters.AddWithValue("@password", Encoding.UTF8.GetString(password));
                await command.ExecuteNonQueryAsync(); userCreated = true;
            }
            foreach (var pair in Targets(options))
            {
                using var command = admin.CreateCommand();
                command.CommandText = "CREATE DATABASE " + MySqlSchema.Quote(pair.Name) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
                await command.ExecuteNonQueryAsync(); created.Add(pair.Name);
                command.CommandText = "GRANT " + (pair.Role == RelationalStoreRole.WalletTopology ? "SELECT" : "SELECT,INSERT,UPDATE,DELETE") + " ON " + MySqlSchema.Quote(pair.Name) + ".* TO '" + user + "'@'localhost'";
                await command.ExecuteNonQueryAsync();
                if (pair.Role == RelationalStoreRole.WalletTopology) continue;
                await using var target = await OpenDatabaseAsync(admin, pair.Name);
                MySqlSchema.Initialize(target, pair.Role);
            }
            await MySqlWalletTopology.PrepareAsync(options, database => CreateDatabaseConnection(admin, database));
            MySqlStorageConfiguration.Save(profilePath, options, password);
            return new(options, Path.GetFullPath(profilePath), prefix);
        }
        catch
        {
            foreach (var database in created)
            {
                ValidateOwned(database, prefix);
                using var cleanup = admin.CreateCommand(); cleanup.CommandText = "DROP DATABASE " + MySqlSchema.Quote(database); await cleanup.ExecuteNonQueryAsync();
            }
            if (userCreated)
            {
                using var cleanup = admin.CreateCommand(); cleanup.CommandText = "DROP USER '" + user + "'@'localhost'"; await cleanup.ExecuteNonQueryAsync();
            }
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    private static async Task MigrateAsync(MySqlConnection admin, string sourceRoot, string profilePath, string reportPath)
    {
        if (Process.GetProcessesByName("Observer.Desktop").Length != 0 || Process.GetProcessesByName("Observer.WalletWorker").Length != 0)
            throw new InvalidOperationException("SourceApplicationRunning");
        sourceRoot = Path.GetFullPath(sourceRoot);
        var source = Path.Combine(sourceRoot, "observer.db");
        if (!File.Exists(source)) throw new FileNotFoundException("SourceMonitorMissing");
        if (File.Exists(profilePath)) throw new InvalidOperationException("ExistingProfileRequiresExplicitReview");
        var sourceWallet = Path.Combine(sourceRoot, "Wallets", "wallet-vault.db");
        if (File.Exists(sourceWallet)) throw new InvalidOperationException("ExistingWalletFormatRequiresLocalConversion");
        var backupRoot = Path.Combine(sourceRoot, "mysql-migration-backups", DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(backupRoot);
        using var sourceLease = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var snapshot = Path.Combine(backupRoot, "observer.db"); Snapshot(source, snapshot);
        var legacy = new ObserverStore(snapshot); legacy.ValidateIntegrity(); legacy.Initialize();
        // Decode with the same Windows identity the desktop uses, without emitting node credentials.
        var sourceConfigs = legacy.Configs().OrderBy(config => config.Id, StringComparer.Ordinal).ToArray();
        var sourceNodes = Enum.GetValues<Chain>().Select(legacy.Connection).ToArray();
        var sourcePositions = sourceConfigs.ToDictionary(config => config.Id, config => legacy.Position(config.Id));
        var sourceBindings = sourceConfigs.ToDictionary(config => config.Id, config => legacy.DataId(config.Id));
        var sourceAutoStart = legacy.AutoStart;
        var stagingProfile = Path.Combine(backupRoot, "mysql-storage.staging.json");
        var prepared = await PrepareAsync(admin, stagingProfile, live: true);
        List<MySqlMigrationReport> reports = [];
        await using (var target = await OpenDatabaseAsync(admin, prepared.Options.MonitorDatabase))
        {
            reports.Add(await MySqlMigrationService.ImportSqliteAsync(snapshot, target, RelationalStoreRole.Monitor));
            await MySqlMigrationService.VerifyAsync(snapshot, target, RelationalStoreRole.Monitor);
        }
        var catalog = Path.Combine(sourceRoot, "Wallets", "catalog.db");
        if (File.Exists(catalog))
        {
            var catalogSnapshot = Path.Combine(backupRoot, "catalog.db"); Snapshot(catalog, catalogSnapshot);
            await new OwnWalletCatalogStore(catalogSnapshot, snapshot).InitializeAsync();
            await using var target = await OpenDatabaseAsync(admin, prepared.Options.CatalogDatabase);
            reports.Add(await MySqlMigrationService.ImportSqliteAsync(catalogSnapshot, target, RelationalStoreRole.Catalog));
            await MySqlMigrationService.VerifyAsync(catalogSnapshot, target, RelationalStoreRole.Catalog);
        }
        MySqlStorageConfiguration.Load(stagingProfile, source, catalog, sourceWallet);
        var liveMonitor = new ObserverStore(source); liveMonitor.ValidateIntegrity(); liveMonitor.Initialize();
        var targetConfigs = liveMonitor.Configs().OrderBy(config => config.Id, StringComparer.Ordinal).ToArray();
        if (!sourceConfigs.SequenceEqual(targetConfigs) ||
            !sourceNodes.SequenceEqual(Enum.GetValues<Chain>().Select(liveMonitor.Connection)) ||
            sourceAutoStart != liveMonitor.AutoStart || sourceConfigs.Any(config =>
                sourcePositions[config.Id] != liveMonitor.Position(config.Id) ||
                sourceBindings[config.Id] != liveMonitor.DataId(config.Id)))
            throw new InvalidDataException("MonitoringRuntimeStateVerificationFailed");
        await new OwnWalletCatalogStore(catalog, source).InitializeAsync();
        await new MySqlPlainWalletStore(sourceWallet).InitializeAsync();
        await File.WriteAllTextAsync(Path.Combine(backupRoot, "恢复说明.txt"), "旧 SQLite 快照保留在此目录。MySQL 切换配置位于应用数据目录 mysql-storage.json。回退前必须停止程序并核对切换后的新增数据，不能直接启动旧版。数据库密码由当前 Windows 用户保护。", new UTF8Encoding(true));
        var profileBytes = await File.ReadAllBytesAsync(stagingProfile);
        var result = new { Verified = true, Stage = "VerifiedReadyForCutover", MonitoringRuntimeStateVerified = true, MonitorCount = sourceConfigs.Length, EnabledMonitorCount = sourceConfigs.Count(config => config.Enabled), BackupDirectory = backupRoot, Configuration = Path.GetFullPath(profilePath), ProfileSha256 = Convert.ToHexString(SHA256.HashData(profileBytes)), prepared.Options.MonitorDatabase, prepared.Options.CatalogDatabase, prepared.Options.VaultDatabase, PrivateKeysPlaintext = true, Tables = reports.SelectMany(report => report.Tables).ToArray() };
        WriteDurableNew(reportPath, JsonSerializer.SerializeToUtf8Bytes(result, new JsonSerializerOptions { WriteIndented = true }));
        // The report above proves data verification; the matching configuration hash proves publication.
        WriteDurableNew(profilePath, profileBytes);
        _cutoverPublished = true;
        Emit(new { Success = true, BackupDirectory = backupRoot, Configuration = Path.GetFullPath(profilePath), MonitorRows = reports.SelectMany(report => report.Tables).Sum(table => table.Rows) });
    }

    private static void Snapshot(string source, string target)
    {
        using var input = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); input.Open();
        using var output = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()); output.Open();
        input.BackupDatabase(output);
    }

    private static async Task CleanupTestAsync(MySqlConnection admin, string profilePath)
    {
        var identityRoot = Path.Combine(Path.GetTempPath(), "ObserverMySqlCleanup", Guid.NewGuid().ToString("N"));
        var options = MySqlStorageConfiguration.Load(profilePath, Path.Combine(identityRoot, "monitor.db"), Path.Combine(identityRoot, "catalog.db"), Path.Combine(identityRoot, "wallet.db"));
        var prefix = options.UserId.EndsWith("_app", StringComparison.Ordinal) ? options.UserId[..^4] : "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(prefix, "^obs_ui_[0-9a-f]{8}$") ||
            options.Server is not ("127.0.0.1" or "localhost") || options.Port != 3306 ||
            options.MonitorDatabase != prefix + "_monitor" || options.CatalogDatabase != prefix + "_catalog" || options.VaultDatabase != prefix + "_wallet")
            throw new InvalidOperationException("NotAnOwnedTestProfile");
        foreach (var pair in Targets(options)) ValidateOwned(pair.Name, prefix);
        await MySqlWalletTopology.VerifyAsync(options, database => CreateDatabaseConnection(admin, database));
        foreach (var pair in Targets(options))
        {
            if (pair.Role == RelationalStoreRole.WalletTopology) continue;
            await using var target = await OpenDatabaseAsync(admin, pair.Name);
            MySqlSchema.VerifyManagedStructure(target, pair.Role);
        }
        foreach (var pair in Targets(options))
        {
            using var command = admin.CreateCommand(); command.CommandText = "DROP DATABASE " + MySqlSchema.Quote(pair.Name); await command.ExecuteNonQueryAsync();
        }
        using (var command = admin.CreateCommand()) { command.CommandText = "DROP USER '" + options.UserId + "'@'localhost'"; await command.ExecuteNonQueryAsync(); }
        StorageRegistry.Clear();
        WalletShardRegistry.Clear();
    }

    private static IEnumerable<(RelationalStoreRole Role, string Name)> Targets(MySqlStorageOptions options)
    {
        foreach (var target in MySqlWalletLayout.EnumerateTargets(options)) yield return (target.Role, target.Database);
        // Isolated UI fixtures receive their own main-wallet schema and CRUD grant.
        // Live migration continues to use only its original explicitly requested targets.
        if (System.Text.RegularExpressions.Regex.IsMatch(options.VaultDatabase, "^obs_ui_[0-9a-f]{8}_wallet$"))
            yield return (RelationalStoreRole.MainWallet, options.VaultDatabase + "_main");
    }
    private static MySqlConnection CreateDatabaseConnection(MySqlConnection admin, string database) =>
        new(new MySqlConnectionStringBuilder(admin.ConnectionString) { Database = database, Pooling = false }.ConnectionString);
    private static async Task<MySqlConnection> OpenDatabaseAsync(MySqlConnection admin, string database)
    {
        var connection = CreateDatabaseConnection(admin, database);
        try { await connection.OpenAsync(); return connection; } catch { await connection.DisposeAsync(); throw; }
    }
    private static void ValidateOwned(string database, string prefix)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { prefix + "_monitor", prefix + "_catalog", prefix + "_wallet" };
        if (prefix.StartsWith("obs_ui_", StringComparison.Ordinal))
        {
            allowed.Add(prefix + "_wallet_topology");
            allowed.Add(prefix + "_wallet_main");
            for (var index = 1; index < 64; index++)
            {
                allowed.Add(prefix + "_catalog_s" + index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture));
                allowed.Add(prefix + "_wallet_s" + index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(prefix, "^obs_(ui|live)_[0-9a-f]{8}$") || !allowed.Contains(database))
            throw new InvalidOperationException("DatabaseOwnershipCheckFailed");
    }
    private static void WriteDurableNew(string path, byte[] bytes)
    {
        path = Path.GetFullPath(path); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pending = path + ".pending-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { stream.Write(bytes); stream.Flush(flushToDisk: true); }
            File.Move(pending, path, overwrite: false);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }
    private static void Emit(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
}
