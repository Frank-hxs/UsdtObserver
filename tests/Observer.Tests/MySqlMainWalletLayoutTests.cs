using System.Text.Json;
using Observer.Core;

namespace Observer.Tests;

public sealed class MySqlMainWalletLayoutTests
{
    private static MySqlStorageOptions Options(string vault = "wallet") =>
        new("127.0.0.1", 3306, "user", "monitor", "catalog", vault, true);

    [Fact]
    public void OptionalMainWalletNameDoesNotChangeExistingMandatoryTargets()
    {
        var options = Options();
        Assert.Equal("wallet_main", MySqlWalletLayout.GetMainWalletDatabase(options));
        Assert.Equal(3, MySqlWalletLayout.EnumerateTargets(options).Count);
        Assert.DoesNotContain(MySqlWalletLayout.EnumerateTargets(options), target => target.Role == RelationalStoreRole.MainWallet);
        var oldProfile = JsonSerializer.Deserialize<MySqlStorageOptions>("""{"Server":"127.0.0.1","Port":3306,"UserId":"user","MonitorDatabase":"monitor","CatalogDatabase":"catalog","VaultDatabase":"wallet","WalletPrivateKeysPlaintext":true}""")!;
        Assert.Equal("wallet_main", MySqlWalletLayout.GetMainWalletDatabase(oldProfile));
        MySqlWalletLayout.Validate(oldProfile);
    }

    [Fact]
    public void LongExistingNamesRemainValidAndDeriveStableDistinctBoundedMainNames()
    {
        var first = Options(new string('w', 64));
        var second = Options(new string('w', 63) + "x");
        MySqlWalletLayout.Validate(first); MySqlWalletLayout.Validate(second);
        var name = MySqlWalletLayout.GetMainWalletDatabase(first);
        Assert.InRange(name.Length, 1, 64);
        Assert.Matches("^[A-Za-z][A-Za-z0-9_]{0,63}$", name);
        Assert.Equal(name, MySqlWalletLayout.GetMainWalletDatabase(first));
        Assert.Equal(name, MySqlWalletLayout.GetMainWalletDatabase(
            first with { VaultDatabase = first.VaultDatabase.ToUpperInvariant() }), ignoreCase: true);
        Assert.NotEqual(name, MySqlWalletLayout.GetMainWalletDatabase(second));
        Assert.Equal(3, MySqlWalletLayout.EnumerateTargets(first).Count);
    }

    [Fact]
    public void PublicEntryContractContainsOnlyMetadataAndPrivateKeyPresence()
    {
        var properties = typeof(MainWalletEntry).GetProperties().Select(property => property.Name).ToArray();
        Assert.Contains("HasPrivateKey", properties);
        Assert.DoesNotContain("PrivateKeyHex", properties);
        Assert.DoesNotContain("PrivateKey", properties);
        Assert.DoesNotContain(typeof(MainWalletEntry).GetProperties(), property => property.PropertyType == typeof(byte[]));
    }

    [Theory]
    [InlineData("MainWalletPermissionDenied")]
    [InlineData("MainWalletUnavailable")]
    [InlineData("MainWalletConflict")]
    public void MainWalletWorkerFailuresRemainRecognizedSafePublicCodes(string code) =>
        Assert.Equal(code, WalletGenerationProtocol.SafeErrorCode(code));
}
