using System.Text.Json;
using Observer.Core;

namespace Observer.Tests;

public sealed class MySqlWalletLayoutTests
{
    private static MySqlStorageOptions Options(int count = 4) => new("127.0.0.1", 3306, "user", "monitor", "catalog", "wallet", true, count);

    [Fact]
    public void OriginalProfileRetainsSingleShardAndSafeGenerationDefaults()
    {
        var options = JsonSerializer.Deserialize<MySqlStorageOptions>("""{"Server":"127.0.0.1","Port":3306,"UserId":"user","MonitorDatabase":"monitor","CatalogDatabase":"catalog","VaultDatabase":"wallet","WalletPrivateKeysPlaintext":true}""")!;
        MySqlWalletLayout.Validate(options);
        Assert.Equal(1, options.WalletShardCount); Assert.Equal(64, options.WalletGenerationBatchSize);
        Assert.Equal(2, options.WalletWriteConcurrency); Assert.Equal(500, options.WalletBatchDelayMilliseconds);
        Assert.Equal(3, MySqlWalletLayout.EnumerateTargets(options).Count);
    }

    [Fact]
    public void PhysicalAndLogicalShardNamesPreserveOriginalZeroAndStayDeterministic()
    {
        var options = Options();
        Assert.Equal("catalog", MySqlWalletLayout.GetCatalogDatabase(options, 0));
        Assert.Equal("wallet", MySqlWalletLayout.GetVaultDatabase(options, 0));
        Assert.Equal("catalog_s03", MySqlWalletLayout.GetCatalogDatabase(options, 3));
        Assert.Equal("wallet_s03", MySqlWalletLayout.GetVaultDatabase(options, 3));
        Assert.Equal("wallet_topology", MySqlWalletLayout.GetTopologyDatabase(options));
        var path = Path.Combine(Path.GetTempPath(), "wallet.db");
        Assert.Equal(Path.GetFullPath(path), MySqlWalletLayout.GetLogicalPath(path, 0));
        Assert.Equal(Path.GetFullPath(path) + ".shard-03", MySqlWalletLayout.GetLogicalPath(path, 3));
        var targets = MySqlWalletLayout.EnumerateTargets(options);
        Assert.Equal(10, targets.Count); Assert.Equal(10, targets.Select(target => target.Database).Distinct().Count());
        Assert.Single(targets, target => target.Role == RelationalStoreRole.Monitor);
        Assert.Single(targets, target => target.Role == RelationalStoreRole.WalletTopology);
    }

    [Theory]
    [InlineData(0)] [InlineData(3)] [InlineData(50)] [InlineData(128)]
    public void InvalidShardCountIsRejected(int count) => Assert.Throws<ArgumentException>(() => MySqlWalletLayout.Validate(Options(count)));

    [Fact]
    public void ExpandedNamesAndGenerationBoundsAreValidatedBeforeAnyDatabaseAccess()
    {
        Assert.Throws<ArgumentException>(() => MySqlWalletLayout.Validate(Options() with { MonitorDatabase = "catalog_s01" }));
        Assert.Throws<ArgumentException>(() => MySqlWalletLayout.Validate(Options() with { VaultDatabase = new string('w', 60) }));
        MySqlWalletLayout.Validate(Options(1) with { VaultDatabase = new string('w', 64) });
        Assert.Throws<ArgumentException>(() => MySqlWalletLayout.Validate(Options() with { WalletPrivateKeysPlaintext = false }));
        Assert.Throws<ArgumentException>(() => MySqlWalletLayout.Validate(Options() with { WalletGenerationBatchSize = 101 }));
        Assert.Throws<ArgumentException>(() => MySqlWalletLayout.Validate(Options() with { WalletWriteConcurrency = 5 }));
        Assert.Throws<ArgumentException>(() => MySqlWalletLayout.Validate(Options() with { WalletBatchDelayMilliseconds = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => MySqlWalletLayout.GetVaultDatabase(Options(), 4));
    }
}
