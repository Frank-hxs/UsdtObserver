using System.Globalization;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlWalletTopologyTests
{
    [MySqlFact]
    public async Task ReadyLayoutBindsAllDatabaseIdentitiesAndRejectsReducingConfigurationToOne()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync();
        Assert.True(StorageRegistry.TryGet(fixture.MonitorPath, out var monitoringTarget));
        Assert.True(new MySqlConnectionStringBuilder(monitoringTarget.ConnectionString).Pooling);
        for (var index = 0; index < fixture.Options.WalletShardCount; index++)
        {
            Assert.True(StorageRegistry.TryGet(MySqlWalletLayout.GetLogicalPath(fixture.VaultPath, index), out var walletTarget));
            Assert.True(StorageRegistry.TryGet(MySqlWalletLayout.GetLogicalPath(fixture.CatalogPath, index), out var catalogTarget));
            Assert.False(new MySqlConnectionStringBuilder(walletTarget.ConnectionString).Pooling);
            Assert.False(new MySqlConnectionStringBuilder(catalogTarget.ConnectionString).Pooling);
        }
        Assert.True((await MySqlWalletTopology.InspectAsync(fixture.Options, fixture.CreateConnection)).Ready);
        await MySqlWalletTopology.VerifyRuntimeAsync(fixture.VaultPath);
        using var vault = fixture.OpenNative(RelationalStoreRole.PlainVault);
        using var marker = vault.CreateCommand(); marker.CommandText = "SELECT WalletShardCount FROM ObserverStorageMetadata WHERE Singleton=1";
        Assert.Equal(4, Convert.ToInt32(marker.ExecuteScalar(), CultureInfo.InvariantCulture));
        await Assert.ThrowsAsync<InvalidDataException>(() => MySqlWalletTopology.InspectAsync(fixture.Options with { WalletShardCount = 1 }, fixture.CreateConnection));
        var result = await new MySqlConnectionSetupService(fixture.ProfilePath).SavePendingAsync(new(fixture.Options with { WalletShardCount = 1 }));
        Assert.False(result.Saved); Assert.False(File.Exists(result.PendingProfilePath));
        Assert.Contains(result.Inspection.Targets, target => target.Role == RelationalStoreRole.WalletTopology && target.Status == MySqlTargetStatus.Rejected);
        using var other = fixture.OpenNative(RelationalStoreRole.Catalog, 2);
        using var replaceIdentity = other.CreateCommand();
        replaceIdentity.CommandText = "UPDATE ObserverStorageMetadata SET InstanceId=@id WHERE Singleton=1";
        replaceIdentity.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("N")); replaceIdentity.ExecuteNonQuery();
        await Assert.ThrowsAsync<InvalidDataException>(() => MySqlWalletTopology.VerifyAsync(fixture.Options, fixture.CreateConnection));
    }

    [MySqlFact]
    public async Task PreparingLayoutWaitsForStoppedGenerationAndPreservesExistingShardZeroWallets()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(2, prepareTopology: false);
        var original = new MySqlPlainWalletStore(fixture.VaultPath);
        using var wallet = TronWalletGenerator.Generate();
        var saved = Assert.Single(await original.SaveBatchAsync([new(wallet.Address, wallet.PrivateKey)]));
        var summary = await original.SummaryAsync();
        await using (var generation = await original.AcquireGenerationLeaseAsync())
            await Assert.ThrowsAsync<InvalidOperationException>(() => MySqlWalletTopology.PrepareAsync(fixture.Options, fixture.CreateConnection));
        Assert.False((await MySqlWalletTopology.InspectAsync(fixture.Options, fixture.CreateConnection)).Ready);
        await MySqlWalletTopology.PrepareAsync(fixture.Options, fixture.CreateConnection);
        Assert.True((await MySqlWalletTopology.InspectAsync(fixture.Options, fixture.CreateConnection)).Ready);
        Assert.Equal(summary, await original.SummaryAsync());
        Assert.Equal(saved, Assert.Single((await original.ReadPageAsync()).Rows));
    }

    [MySqlFact]
    public async Task ReadyTopologyWithoutPublishedMarkerCanResumeWithoutCreatingAnotherIdentity()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(2);
        using var vault = fixture.OpenNative(RelationalStoreRole.PlainVault);
        using var marker = vault.CreateCommand(); marker.CommandText = "SELECT WalletTopologyId FROM ObserverStorageMetadata WHERE Singleton=1";
        var before = marker.ExecuteScalar();
        marker.CommandText = "UPDATE ObserverStorageMetadata SET WalletShardCount=NULL,WalletTopologyId=NULL WHERE Singleton=1"; marker.ExecuteNonQuery();
        Assert.False((await MySqlWalletTopology.InspectAsync(fixture.Options, fixture.CreateConnection)).Ready);
        await Assert.ThrowsAsync<InvalidDataException>(() => MySqlWalletTopology.VerifyRuntimeAsync(fixture.VaultPath));
        await MySqlWalletTopology.PrepareAsync(fixture.Options, fixture.CreateConnection);
        await MySqlWalletTopology.VerifyRuntimeAsync(fixture.VaultPath);
        marker.CommandText = "SELECT WalletTopologyId FROM ObserverStorageMetadata WHERE Singleton=1";
        Assert.Equal(before, marker.ExecuteScalar());
    }

    [MySqlFact]
    public async Task PartialKnownTopologyResumesButForeignTablesArePreservedAndRejected()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(2);
        using var vault = fixture.OpenNative(RelationalStoreRole.PlainVault);
        using (var marker = vault.CreateCommand())
        { marker.CommandText = "UPDATE ObserverStorageMetadata SET WalletShardCount=NULL,WalletTopologyId=NULL WHERE Singleton=1"; marker.ExecuteNonQuery(); }
        await using var topology = fixture.CreateConnection(MySqlWalletLayout.GetTopologyDatabase(fixture.Options)); await topology.OpenAsync();
        await using var command = topology.CreateCommand();
        command.CommandText = "UPDATE WalletTopology SET Ready=0 WHERE Singleton=1; DROP TABLE WalletShardMembers"; await command.ExecuteNonQueryAsync();
        await MySqlWalletTopology.PrepareAsync(fixture.Options, fixture.CreateConnection);
        Assert.True((await MySqlWalletTopology.InspectAsync(fixture.Options, fixture.CreateConnection)).Ready);
        command.CommandText = "CREATE TABLE PreserveMe(Id BIGINT PRIMARY KEY) ENGINE=InnoDB; INSERT INTO PreserveMe VALUES(17)"; await command.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => MySqlWalletTopology.PrepareAsync(fixture.Options, fixture.CreateConnection));
        command.CommandText = "SELECT Id FROM PreserveMe";
        Assert.Equal(17, Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
    }

    [MySqlFact]
    public async Task SingleShardInspectionDoesNotOpenANonexistentTopologyDatabase()
    {
        await using var fixture = await MySqlShardFixture.CreateAsync(1);
        var opened = new List<string>();
        var result = await MySqlWalletTopology.InspectAsync(fixture.Options, database =>
        {
            opened.Add(database);
            Assert.Equal(fixture.Options.VaultDatabase, database);
            return fixture.CreateConnection(database);
        });
        Assert.True(result.Ready); Assert.Single(opened);
    }
}
