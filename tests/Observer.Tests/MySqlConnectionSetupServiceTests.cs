using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlConnectionSetupServiceTests
{
    [MySqlFact]
    public async Task InspectIsReadOnlyAndDoesNotPublishOrChangeRegistry()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        using var credentials = Credentials.For(fixture);
        fixture.Monitor.Initialize(); await fixture.Monitor.SetAutoStartAsync(true);
        await fixture.Catalog.InitializeAsync(); await new MySqlPlainWalletStore(fixture.VaultPath).InitializeAsync();
        var active = Path.Combine(fixture.Root, "not-created", "settings.json");
        var service = new MySqlConnectionSetupService(active);
        StorageRegistry.TryGet(fixture.MonitorPath, out var original);
        var activeConfiguration = MySqlStorageConfiguration.ActiveConfigurationPath;
        var beforeSequence = Scalar(fixture, RelationalStoreRole.Catalog, "SELECT AUTO_INCREMENT FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='OwnWallets'");
        var result = await service.InspectAsync(new(credentials.Options, credentials.Password));
        Assert.True(result.Connected); Assert.True(result.CanUse); Assert.Equal(3, result.Targets.Count);
        Assert.All(result.Targets, target => Assert.Equal(MySqlTargetStatus.ManagedReady, target.Status));
        Assert.True(fixture.Monitor.AutoStart); Assert.Equal(0, (await fixture.Catalog.SummaryAsync()).Count);
        Assert.Equal(beforeSequence, Scalar(fixture, RelationalStoreRole.Catalog, "SELECT AUTO_INCREMENT FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME='OwnWallets'"));
        StorageRegistry.TryGet(fixture.MonitorPath, out var after); Assert.Same(original, after);
        Assert.Equal(activeConfiguration, MySqlStorageConfiguration.ActiveConfigurationPath);
        Assert.False(Directory.Exists(Path.GetDirectoryName(active)));
    }

    [MySqlFact]
    public async Task PreparationKeepsPopulatedManagedMonitorAndOnlyPreparesMissingOrEmptyTargets()
    {
        await using var fixture = await MySqlFixture.CreateAsync(initializeSchemas: false, plaintext: true);
        using var credentials = Credentials.For(fixture);
        using (var monitor = fixture.OpenNative(RelationalStoreRole.Monitor)) MySqlSchema.Initialize(monitor, RelationalStoreRole.Monitor);
        fixture.Monitor.Initialize(); await fixture.Monitor.SetAutoStartAsync(true);
        var beforeRows = Scalar(fixture, RelationalStoreRole.Monitor, "SELECT COUNT(*) FROM Settings");
        var beforeIdentity = Scalar(fixture, RelationalStoreRole.Monitor, "SELECT InstanceId FROM ObserverStorageMetadata WHERE Singleton=1");
        Execute(fixture, RelationalStoreRole.Monitor, "DROP DATABASE " + MySqlSchema.Quote(credentials.Options.CatalogDatabase));
        try
        {
            var service = new MySqlConnectionSetupService(Path.Combine(fixture.Root, "settings.json"));
            var request = new MySqlConnectionRequest(credentials.Options, credentials.Password);
            var before = await service.InspectAsync(request);
            Assert.True(before.Connected); Assert.False(before.CanUse);
            Assert.Equal(MySqlTargetStatus.ManagedReady, before.Targets.Single(target => target.Role == RelationalStoreRole.Monitor).Status);
            Assert.Equal(MySqlTargetStatus.Missing, before.Targets.Single(target => target.Role == RelationalStoreRole.Catalog).Status);
            Assert.Equal(MySqlTargetStatus.Empty, before.Targets.Single(target => target.Role == RelationalStoreRole.PlainVault).Status);
            var prepared = await service.PrepareEmptyTargetsAsync(request);
            Assert.True(prepared.CanUse); Assert.True(prepared.Connected);
            Assert.True(fixture.Monitor.AutoStart);
            Assert.Equal(beforeRows, Scalar(fixture, RelationalStoreRole.Monitor, "SELECT COUNT(*) FROM Settings"));
            Assert.Equal(beforeIdentity, Scalar(fixture, RelationalStoreRole.Monitor, "SELECT InstanceId FROM ObserverStorageMetadata WHERE Singleton=1"));
            Assert.False(File.Exists(service.ActiveProfilePath)); Assert.False(File.Exists(service.PendingProfilePath));
        }
        finally
        {
            // The fixture owns this exact name; make its normal cleanup possible even when a preparation assertion fails.
            Execute(fixture, RelationalStoreRole.Monitor, "CREATE DATABASE IF NOT EXISTS " + MySqlSchema.Quote(credentials.Options.CatalogDatabase));
        }
    }

    [MySqlFact]
    public async Task ForeignNonemptyTargetRejectsAllPreparationBeforeAnyDdl()
    {
        await using var fixture = await MySqlFixture.CreateAsync(initializeSchemas: false, plaintext: true);
        using var credentials = Credentials.For(fixture);
        Execute(fixture, RelationalStoreRole.Catalog, "CREATE TABLE ForeignKeep(Id BIGINT PRIMARY KEY,Note VARCHAR(32)); INSERT INTO ForeignKeep VALUES(1,'keep')");
        var service = new MySqlConnectionSetupService(Path.Combine(fixture.Root, "settings.json"));
        var request = new MySqlConnectionRequest(credentials.Options, credentials.Password);
        var result = await service.PrepareEmptyTargetsAsync(request);
        Assert.False(result.CanUse);
        Assert.Equal(MySqlTargetStatus.Rejected, result.Targets.Single(target => target.Role == RelationalStoreRole.Catalog).Status);
        Assert.Equal("keep", Scalar(fixture, RelationalStoreRole.Catalog, "SELECT Note FROM ForeignKeep WHERE Id=1"));
        Assert.Equal(0L, Convert.ToInt64(Scalar(fixture, RelationalStoreRole.Monitor, "SELECT COUNT(*) FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE()")));
        Assert.Equal(0L, Convert.ToInt64(Scalar(fixture, RelationalStoreRole.PlainVault, "SELECT COUNT(*) FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE()")));
        var saved = await service.SavePendingAsync(request); Assert.False(saved.Saved);
        Assert.False(File.Exists(service.ActiveProfilePath)); Assert.False(File.Exists(service.PendingProfilePath));
    }

    [MySqlFact]
    public async Task WrongManagedRoleIsRejectedWithoutAdoptingOrPreparingOtherTargets()
    {
        await using var fixture = await MySqlFixture.CreateAsync(initializeSchemas: false, plaintext: true);
        using var credentials = Credentials.For(fixture);
        using (var connection = fixture.OpenNative(RelationalStoreRole.Catalog)) MySqlSchema.Initialize(connection, RelationalStoreRole.PlainVault);
        var service = new MySqlConnectionSetupService(Path.Combine(fixture.Root, "settings.json"));
        var result = await service.PrepareEmptyTargetsAsync(new(credentials.Options, credentials.Password));
        Assert.False(result.CanUse);
        Assert.Equal(MySqlTargetStatus.Rejected, result.Targets.Single(target => target.Role == RelationalStoreRole.Catalog).Status);
        Assert.Equal("PlainVault", Scalar(fixture, RelationalStoreRole.Catalog, "SELECT Role FROM ObserverStorageMetadata WHERE Singleton=1"));
        Assert.Equal(0L, Convert.ToInt64(Scalar(fixture, RelationalStoreRole.Monitor, "SELECT COUNT(*) FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE()")));
    }

    [MySqlFact]
    public async Task SelectOnlyAccountIsConnectedButCannotBeSavedAsOperationalConfiguration()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        using var credentials = Credentials.For(fixture);
        var user = "obs_it_reader_" + Guid.NewGuid().ToString("N")[..12];
        var password = Encoding.UTF8.GetBytes("Fixture!Aa1-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));
        var created = false;
        try
        {
            using (var connection = fixture.OpenNative(RelationalStoreRole.Monitor))
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "CREATE USER '" + user + "'@'localhost' IDENTIFIED BY @password";
                command.Parameters.AddWithValue("@password", Encoding.UTF8.GetString(password)); command.ExecuteNonQuery(); created = true;
                command.Parameters.Clear();
                foreach (var database in new[] { credentials.Options.MonitorDatabase, credentials.Options.CatalogDatabase, credentials.Options.VaultDatabase })
                {
                    command.CommandText = "GRANT SELECT ON " + MySqlSchema.Quote(database) + ".* TO '" + user + "'@'localhost'"; command.ExecuteNonQuery();
                }
            }
            var service = new MySqlConnectionSetupService(Path.Combine(fixture.Root, "settings.json"));
            var request = new MySqlConnectionRequest(credentials.Options with { UserId = user }, password);
            var inspected = await service.InspectAsync(request);
            Assert.True(inspected.Connected); Assert.False(inspected.CanUse); Assert.Equal("PermissionDenied", inspected.ErrorCode);
            Assert.All(inspected.Targets, target => Assert.Equal(MySqlTargetStatus.PermissionDenied, target.Status));
            Assert.False((await service.SavePendingAsync(request)).Saved);
            Assert.False(File.Exists(service.ActiveProfilePath)); Assert.False(File.Exists(service.PendingProfilePath));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
            if (created) Execute(fixture, RelationalStoreRole.Monitor, "DROP USER '" + user + "'@'localhost'");
        }
    }

    [Theory]
    [InlineData("5.7.44", false)]
    [InlineData("8.0.15", false)]
    [InlineData("8.0.16", true)]
    [InlineData("8.0.37-commercial", true)]
    [InlineData("8.4.0", true)]
    [InlineData("5.5.5-10.11.7-MariaDB", false)]
    [InlineData("10.11.7-MariaDB", false)]
    [InlineData("unknown", false)]
    public void ServerVersionGateRejectsUnsupportedEnginesBeforePreparation(string version, bool expected) =>
        Assert.Equal(expected, MySqlConnectionSetupService.IsSupportedServerVersion(version));

    private static object? Scalar(MySqlFixture fixture, RelationalStoreRole role, string sql)
    { using var connection = fixture.OpenNative(role); using var command = connection.CreateCommand(); command.CommandText = sql; return command.ExecuteScalar(); }
    private static void Execute(MySqlFixture fixture, RelationalStoreRole role, string sql)
    { using var connection = fixture.OpenNative(role); using var command = connection.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery(); }

    private sealed class Credentials(MySqlStorageOptions options, byte[] password) : IDisposable
    {
        public MySqlStorageOptions Options { get; } = options;
        public byte[] Password { get; } = password;
        public static Credentials For(MySqlFixture fixture)
        {
            if (!StorageRegistry.TryGet(fixture.MonitorPath, out var monitor) || !StorageRegistry.TryGet(fixture.CatalogPath, out var catalog) || !StorageRegistry.TryGet(fixture.VaultPath, out var vault))
                throw new InvalidOperationException("The isolated fixture has no mappings.");
            var builder = new MySqlConnectionStringBuilder(monitor.ConnectionString);
            return new(new(builder.Server, builder.Port, builder.UserID, monitor.DatabaseName, catalog.DatabaseName, vault.DatabaseName, vault.Role == RelationalStoreRole.PlainVault),
                Encoding.UTF8.GetBytes(builder.Password));
        }
        public void Dispose() => CryptographicOperations.ZeroMemory(Password);
        public override string ToString() => "Isolated test credentials";
    }
}
