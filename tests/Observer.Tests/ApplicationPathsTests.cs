using System.Security.Cryptography;
using System.Text;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class ApplicationPathsTests
{
    [Fact]
    public void PathsUseConstructionBaseAfterWorkingDirectoryChangesAndMissingLegacyCreatesNoDatabases()
    {
        using var fixture = new PathFixture();
        var originalWorkingDirectory = Environment.CurrentDirectory;
        var application = Path.Combine(fixture.Root, "application");
        var elsewhere = Path.Combine(fixture.Root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        try
        {
            Directory.SetCurrentDirectory(fixture.Root);
            var paths = new ApplicationPaths("application");
            Directory.SetCurrentDirectory(elsewhere);

            Assert.Equal(application, paths.BaseDirectory);
            Assert.Equal(Path.Combine(application, "config"), paths.ConfigurationDirectory);
            Assert.Equal(Path.Combine(application, "config", "mysql-storage.json"), paths.MySqlConfigurationPath);
            Assert.Equal(Path.Combine(application, "data"), paths.DataDirectory);
            Assert.Equal(Path.Combine(application, "data", "observer.db"), paths.MonitoringDatabasePath);
            Assert.Equal(Path.Combine(application, "data", "Wallets", "catalog.db"), paths.CatalogDatabasePath);
            Assert.Equal(Path.Combine(application, "data", "Wallets", "wallet-vault.db"), paths.WalletDatabasePath);
            Assert.Equal(Path.Combine(application, "logs"), paths.LogsDirectory);
            Assert.Equal(Path.Combine(application, "logs", "diagnostics.log"), paths.DiagnosticLogPath);
            Assert.False(paths.MigrateLegacyConfiguration(Path.Combine(fixture.Root, "missing-legacy")));
            var emptyLegacy = Path.Combine(fixture.Root, "empty-legacy");
            Directory.CreateDirectory(emptyLegacy);
            Assert.False(paths.MigrateLegacyConfiguration(emptyLegacy));
            Assert.False(Directory.Exists(paths.DataDirectory));
            Assert.False(Directory.Exists(paths.LogsDirectory));
            Assert.False(File.Exists(Path.Combine(paths.ConfigurationDirectory, "legacy-import.json")));
            AssertNoSqliteFiles(paths);
        }
        finally { Directory.SetCurrentDirectory(originalWorkingDirectory); }
    }

    [Fact]
    public void LegacyProfilesAndActiveBackupsCopyByteForByteKeepSourcesAndImportOnlyOnce()
    {
        using var fixture = new PathFixture();
        var legacy = fixture.CreateDirectory("legacy");
        var paths = new ApplicationPaths(Path.Combine(fixture.Root, "application"));
        var files = new Dictionary<string, byte[]>
        {
            ["mysql-storage.json"] = Encoding.UTF8.GetBytes("{\"opaque\":\"active\"}\r\n"),
            ["mysql-storage.pending.json"] = Encoding.UTF8.GetBytes("{\"opaque\":\"pending\"}\n"),
            ["mysql-storage.json.before-20261107010203000-0123456789abcdef0123456789abcdef.backup"] = [0, 1, 127, 255, 13, 10]
        };
        foreach (var entry in files) File.WriteAllBytes(Path.Combine(legacy, entry.Key), entry.Value);

        Assert.True(paths.MigrateLegacyConfiguration(legacy));

        foreach (var entry in files)
        {
            AssertOpaqueBytes(entry.Value, File.ReadAllBytes(Path.Combine(paths.ConfigurationDirectory, entry.Key)));
            AssertOpaqueBytes(entry.Value, File.ReadAllBytes(Path.Combine(legacy, entry.Key)));
        }
        var marker = Path.Combine(paths.ConfigurationDirectory, "legacy-import.json");
        Assert.True(File.Exists(marker));
        var markerBytes = File.ReadAllBytes(marker);
        Assert.False(paths.MigrateLegacyConfiguration(legacy));
        AssertOpaqueBytes(markerBytes, File.ReadAllBytes(marker));
        AssertFileNames(paths.ConfigurationDirectory, files.Keys.Append("legacy-import.json").ToArray());
        AssertNoSqliteFiles(paths);
    }

    [Fact]
    public void ExistingActiveOrPendingSkipsEntireLegacyImportIncludingOtherProfileAndBackups()
    {
        using var fixture = new PathFixture();
        foreach (var existingName in new[] { "mysql-storage.json", "mysql-storage.pending.json" })
        {
            var scenario = fixture.CreateDirectory(existingName.Replace('.', '_'));
            var legacy = Path.Combine(scenario, "legacy"); Directory.CreateDirectory(legacy);
            var paths = new ApplicationPaths(Path.Combine(scenario, "application"));
            Directory.CreateDirectory(paths.ConfigurationDirectory);
            var current = Encoding.UTF8.GetBytes("existing configuration must remain untouched");
            File.WriteAllBytes(Path.Combine(paths.ConfigurationDirectory, existingName), current);
            File.WriteAllText(Path.Combine(legacy, "mysql-storage.json"), "old active");
            File.WriteAllText(Path.Combine(legacy, "mysql-storage.pending.json"), "old pending");
            File.WriteAllText(Path.Combine(legacy, "mysql-storage.json.before-old.backup"), "old backup");

            Assert.False(paths.MigrateLegacyConfiguration(legacy));

            AssertOpaqueBytes(current, File.ReadAllBytes(Path.Combine(paths.ConfigurationDirectory, existingName)));
            Assert.Equal(existingName, Path.GetFileName(Assert.Single(Directory.GetFiles(paths.ConfigurationDirectory))));
            AssertFileNames(legacy, "mysql-storage.json", "mysql-storage.pending.json", "mysql-storage.json.before-old.backup");
            AssertNoSqliteFiles(paths);
        }
    }

    [Fact]
    public void ImportMarkerPreventsDeletedNewConfigurationFromResurrectingOldLegacyProfile()
    {
        using var fixture = new PathFixture();
        var legacy = fixture.CreateDirectory("legacy");
        var paths = new ApplicationPaths(Path.Combine(fixture.Root, "application"));
        File.WriteAllText(Path.Combine(legacy, "mysql-storage.json"), "first imported profile");
        Assert.True(paths.MigrateLegacyConfiguration(legacy));
        var marker = Path.Combine(paths.ConfigurationDirectory, "legacy-import.json");
        var markerBytes = File.ReadAllBytes(marker);
        File.Delete(paths.MySqlConfigurationPath);
        File.WriteAllText(Path.Combine(legacy, "mysql-storage.json"), "stale legacy configuration");
        File.WriteAllText(Path.Combine(legacy, "mysql-storage.pending.json"), "stale pending configuration");

        Assert.False(paths.MigrateLegacyConfiguration(legacy));

        Assert.False(File.Exists(paths.MySqlConfigurationPath));
        Assert.False(File.Exists(MySqlStorageConfiguration.PendingPathFor(paths.MySqlConfigurationPath)));
        AssertOpaqueBytes(markerBytes, File.ReadAllBytes(marker));
        Assert.Equal("stale legacy configuration", File.ReadAllText(Path.Combine(legacy, "mysql-storage.json")));
        AssertNoSqliteFiles(paths);
    }

    [Fact]
    public void ImportPreservesExistingSameNamedBackupAndIgnoresDatabasesAndUnrelatedFiles()
    {
        using var fixture = new PathFixture();
        var legacy = fixture.CreateDirectory("legacy");
        var paths = new ApplicationPaths(Path.Combine(fixture.Root, "application"));
        Directory.CreateDirectory(paths.ConfigurationDirectory);
        const string backupName = "mysql-storage.json.before-existing.backup";
        var retainedBackup = Encoding.UTF8.GetBytes("destination backup is authoritative");
        File.WriteAllBytes(Path.Combine(paths.ConfigurationDirectory, backupName), retainedBackup);
        File.WriteAllText(Path.Combine(legacy, "mysql-storage.json"), "active profile");
        File.WriteAllText(Path.Combine(legacy, backupName), "different legacy backup");
        File.WriteAllText(Path.Combine(legacy, "observer.db"), "database content is never imported by profile migration");
        File.WriteAllText(Path.Combine(legacy, "unrelated.json"), "unrelated settings");
        File.WriteAllText(Path.Combine(legacy, "mysql-storage.pending.json.before-ignored.backup"), "not an active profile backup");

        Assert.True(paths.MigrateLegacyConfiguration(legacy));

        Assert.Equal("active profile", File.ReadAllText(paths.MySqlConfigurationPath));
        AssertOpaqueBytes(retainedBackup, File.ReadAllBytes(Path.Combine(paths.ConfigurationDirectory, backupName)));
        Assert.False(File.Exists(Path.Combine(paths.ConfigurationDirectory, "observer.db")));
        Assert.False(File.Exists(Path.Combine(paths.ConfigurationDirectory, "unrelated.json")));
        Assert.False(File.Exists(Path.Combine(paths.ConfigurationDirectory, "mysql-storage.pending.json.before-ignored.backup")));
        AssertFileNames(legacy, "mysql-storage.json", backupName, "observer.db", "unrelated.json", "mysql-storage.pending.json.before-ignored.backup");
        AssertNoSqliteFiles(paths);
    }

    [Fact]
    public void NativeProtectedProfilesRemainDecryptableByCurrentWindowsUserAfterMigration()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new PathFixture();
        var legacy = fixture.CreateDirectory("legacy");
        var paths = new ApplicationPaths(Path.Combine(fixture.Root, "application"));
        var options = new MySqlStorageOptions("127.0.0.1", 3306, "fixture", "fixture_monitor", "fixture_catalog", "fixture_wallet", true);
        var pendingOptions = options with { Server = "localhost" };
        var password = Encoding.UTF8.GetBytes("disposable-application-paths-fixture-password");
        var activeBefore = MySqlStorageConfiguration.ActiveConfigurationPath;
        try
        {
            var sourceActive = Path.Combine(legacy, "mysql-storage.json");
            var sourcePending = MySqlStorageConfiguration.PendingPathFor(sourceActive);
            MySqlStorageConfiguration.Save(sourceActive, options, password);
            MySqlStorageConfiguration.Save(sourcePending, pendingOptions, password);
            var sourceActiveBytes = File.ReadAllBytes(sourceActive);
            var sourcePendingBytes = File.ReadAllBytes(sourcePending);

            Assert.True(paths.MigrateLegacyConfiguration(legacy));

            var pendingPath = MySqlStorageConfiguration.PendingPathFor(paths.MySqlConfigurationPath);
            AssertOpaqueBytes(sourceActiveBytes, File.ReadAllBytes(paths.MySqlConfigurationPath));
            AssertOpaqueBytes(sourcePendingBytes, File.ReadAllBytes(pendingPath));
            using (var active = MySqlStorageConfiguration.DecodeCredentials(MySqlStorageConfiguration.ReadBytes(paths.MySqlConfigurationPath)))
            {
                Assert.Equal(options, active.Options);
                Assert.True(CryptographicOperations.FixedTimeEquals(password, active.Password));
            }
            using (var pending = MySqlStorageConfiguration.DecodeCredentials(MySqlStorageConfiguration.ReadBytes(pendingPath)))
            {
                Assert.Equal(pendingOptions, pending.Options);
                Assert.True(CryptographicOperations.FixedTimeEquals(password, pending.Password));
            }
            AssertOpaqueBytes(sourceActiveBytes, File.ReadAllBytes(sourceActive));
            AssertOpaqueBytes(sourcePendingBytes, File.ReadAllBytes(sourcePending));
            Assert.Equal(activeBefore, MySqlStorageConfiguration.ActiveConfigurationPath);
            Assert.False(StorageRegistry.IsMySql(paths.MonitoringDatabasePath));
            Assert.False(StorageRegistry.IsMySql(paths.CatalogDatabasePath));
            Assert.False(StorageRegistry.IsMySql(paths.WalletDatabasePath));
            AssertNoSqliteFiles(paths);
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    [Fact]
    public void FailedPublicationRemovesOnlyNewDestinationFilesAndCanBeRetried()
    {
        using var fixture = new PathFixture();
        var legacy = fixture.CreateDirectory("legacy");
        var paths = new ApplicationPaths(Path.Combine(fixture.Root, "application"));
        File.WriteAllText(Path.Combine(legacy, "mysql-storage.json"), "legacy-active");
        File.WriteAllText(Path.Combine(legacy, "mysql-storage.pending.json"), "legacy-pending");
        Directory.CreateDirectory(paths.ConfigurationDirectory);
        var existingBackup = Path.Combine(paths.ConfigurationDirectory, "mysql-storage.json.before-existing.backup");
        File.WriteAllText(existingBackup, "keep-existing");
        var blockingMarker = Path.Combine(paths.ConfigurationDirectory, "legacy-import.json");
        Directory.CreateDirectory(blockingMarker);

        Assert.ThrowsAny<IOException>(() => paths.MigrateLegacyConfiguration(legacy));
        Assert.False(File.Exists(paths.MySqlConfigurationPath));
        Assert.False(File.Exists(MySqlStorageConfiguration.PendingPathFor(paths.MySqlConfigurationPath)));
        Assert.Equal("keep-existing", File.ReadAllText(existingBackup));
        Assert.Equal("legacy-active", File.ReadAllText(Path.Combine(legacy, "mysql-storage.json")));
        Assert.Equal("legacy-pending", File.ReadAllText(Path.Combine(legacy, "mysql-storage.pending.json")));

        Directory.Delete(blockingMarker);
        Assert.True(paths.MigrateLegacyConfiguration(legacy));
        Assert.Equal("legacy-active", File.ReadAllText(paths.MySqlConfigurationPath));
        Assert.Equal("legacy-pending", File.ReadAllText(MySqlStorageConfiguration.PendingPathFor(paths.MySqlConfigurationPath)));
        Assert.Equal("keep-existing", File.ReadAllText(existingBackup));
    }

    private static void AssertOpaqueBytes(byte[] expected, byte[] actual) =>
        Assert.True(CryptographicOperations.FixedTimeEquals(expected, actual), "Configuration bytes changed during migration.");

    private static void AssertFileNames(string directory, params string[] expected) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal),
            Directory.GetFiles(directory).Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal));

    private static void AssertNoSqliteFiles(ApplicationPaths paths)
    {
        Assert.False(File.Exists(paths.MonitoringDatabasePath));
        Assert.False(File.Exists(paths.CatalogDatabasePath));
        Assert.False(File.Exists(paths.WalletDatabasePath));
    }

    private sealed class PathFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ObserverApplicationPathsTests", Guid.NewGuid().ToString("N"));
        public PathFixture() => Directory.CreateDirectory(Root);
        public string CreateDirectory(string name)
        {
            var path = Path.Combine(Root, name); Directory.CreateDirectory(path); return path;
        }
        public void Dispose()
        {
            var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ObserverApplicationPathsTests")) + Path.DirectorySeparatorChar;
            var resolved = Path.GetFullPath(Root);
            if (!resolved.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid isolated application paths cleanup target.");
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
