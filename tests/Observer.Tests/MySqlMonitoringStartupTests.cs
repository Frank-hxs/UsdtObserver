using System.Security.Cryptography;
using System.Text.Json;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlMonitoringStartupTests
{
    [MySqlFact]
    public async Task InvalidPendingProfileIsPreservedWhileOriginalMonitoringOpensAndCommits()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(1);
        var config = await AddMonitorAsync(fixture);
        var active = await File.ReadAllBytesAsync(fixture.ProfilePath);
        var pending = MySqlStorageConfiguration.PendingPathFor(fixture.ProfilePath);
        await File.WriteAllTextAsync(pending, "{broken-pending-profile");
        var result = await OpenAsync(fixture);
        Assert.True(result.PendingDeferred); Assert.NotEmpty(result.PendingErrorCode);
        Assert.Equal("{broken-pending-profile", await File.ReadAllTextAsync(pending));
        AssertBytesUnchanged(active, await File.ReadAllBytesAsync(fixture.ProfilePath));
        await AssertMonitoringCanCommitAsync(result.Store, config);
    }

    [MySqlFact]
    public async Task UnavailableWalletShardDoesNotBlockActiveMonitoringWithOrWithoutPending()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(2);
        var config = await AddMonitorAsync(fixture);
        var active = await File.ReadAllBytesAsync(fixture.ProfilePath);
        var pending = MySqlStorageConfiguration.PendingPathFor(fixture.ProfilePath);
        await File.WriteAllBytesAsync(pending, active);
        using (var shard = fixture.OpenNative(RelationalStoreRole.PlainVault, 1))
        using (var unavailable = shard.CreateCommand())
        {
            unavailable.CommandText = "RENAME TABLE ObserverStorageMetadata TO UnavailableWalletMetadata";
            unavailable.ExecuteNonQuery();
        }
        var result = await OpenAsync(fixture);
        Assert.True(result.PendingDeferred);
        AssertBytesUnchanged(active, await File.ReadAllBytesAsync(fixture.ProfilePath));
        AssertBytesUnchanged(active, await File.ReadAllBytesAsync(pending));
        await AssertMonitoringCanCommitAsync(result.Store, config);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Set.HasDataAsync());
        // This is the fixture-owned candidate, simulating a later ordinary restart with only its active profile.
        File.Delete(pending);
        var ordinary = await OpenAsync(fixture);
        Assert.False(ordinary.PendingDeferred); Assert.Empty(ordinary.PendingErrorCode);
        Assert.True(ordinary.Store.AutoStart);
        Assert.Equal(100, ordinary.Store.Position(config.Id).Height);
        Assert.True(Assert.Single(ordinary.Store.Configs()).Enabled);
    }

    [Fact]
    public async Task BrokenCandidateWithoutUsableActiveConfigurationStillFailsForSettingsRecovery()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ObserverStartupProfileTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var active = Path.Combine(directory, "mysql-storage.json");
        var pending = MySqlStorageConfiguration.PendingPathFor(active);
        try
        {
            await File.WriteAllTextAsync(pending, "{broken-candidate");
            Task<MySqlMonitoringStartupResult> Open() => MySqlMonitoringStartup.OpenAsync(active,
                Path.Combine(directory, "monitor.db"), Path.Combine(directory, "catalog.db"), Path.Combine(directory, "wallet.db"));
            await Assert.ThrowsAsync<InvalidDataException>(Open);
            await File.WriteAllTextAsync(active, "{broken-active");
            await Assert.ThrowsAsync<JsonException>(Open);
            Assert.Equal("{broken-active", await File.ReadAllTextAsync(active));
            Assert.Equal("{broken-candidate", await File.ReadAllTextAsync(pending));
        }
        finally
        {
            var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ObserverStartupProfileTests")) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(directory).StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid fixture cleanup target.");
            Directory.Delete(directory, recursive: true);
        }
    }

    private static Task<MySqlMonitoringStartupResult> OpenAsync(MySqlShardFixture fixture) =>
        MySqlMonitoringStartup.OpenAsync(fixture.ProfilePath, fixture.MonitorPath, fixture.CatalogPath, fixture.VaultPath);

    private static void AssertBytesUnchanged(byte[] expected, byte[] actual) =>
        Assert.True(CryptographicOperations.FixedTimeEquals(expected, actual));

    private static async Task<MonitorConfig> AddMonitorAsync(MySqlShardFixture fixture)
    {
        var config = new MonitorConfig("startup-monitor", "启动隔离测试", Chain.Ethereum, "https://example.invalid",
            "0x" + new string('a', 40), "0x" + new string('b', 40), 6, 100);
        await fixture.Monitor.AddAsync(config); await fixture.Monitor.SetAutoStartAsync(true);
        return config;
    }

    private static async Task AssertMonitoringCanCommitAsync(ObserverStore monitor, MonitorConfig config)
    {
        Assert.True(monitor.AutoStart); Assert.True(Assert.Single(monitor.Configs()).Enabled);
        var transfer = new Transfer("startup:tx:0", config.Id, 100, "h100", "startup-tx", 0,
            config.Address, "0x" + new string('c', 40), "1000000", 1000);
        await monitor.CommitAsync(config, new(100, "h100", "h99", 1000, [transfer]), default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(100, monitor.Position(config.Id).Height); Assert.Single(monitor.Recent());
    }
}
