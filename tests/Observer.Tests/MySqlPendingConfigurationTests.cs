using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlPendingConfigurationTests
{
    [MySqlFact]
    public async Task SaveInspectsAndWritesOnlyPendingWithoutChangingCurrentTargets()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var (active, options) = await CreateActiveProfileAsync(fixture);
        var before = await File.ReadAllBytesAsync(active);
        var activeMapping = MySqlStorageConfiguration.ActiveConfigurationPath;
        var targets = ReadRegisteredTargets(fixture);
        var candidate = options with { Server = "localhost" };

        var result = await new MySqlConnectionSetupService(active).SavePendingAsync(new(candidate));

        Assert.True(result.Saved, result.ErrorCode);
        Assert.True(result.Inspection.Connected && result.Inspection.CanUse);
        Assert.Equal(MySqlStorageConfiguration.PendingPathFor(active), result.PendingProfilePath);
        Assert.Equal(candidate, MySqlStorageConfiguration.ReadOptions(result.PendingProfilePath));
        AssertBytesUnchanged(before, await File.ReadAllBytesAsync(active));
        Assert.Equal(activeMapping, MySqlStorageConfiguration.ActiveConfigurationPath);
        AssertRegisteredTargetsUnchanged(fixture, targets);
        Assert.False(File.Exists(fixture.MonitorPath));
        Assert.False(File.Exists(fixture.CatalogPath));
        Assert.False(File.Exists(fixture.VaultPath));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.backup"));
    }

    [MySqlFact]
    public async Task InspectedPendingPromotesExactBytesAndRetainsExactPreviousActiveBackup()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var (active, options) = await CreateActiveProfileAsync(fixture);
        var before = await File.ReadAllBytesAsync(active);
        var activeMapping = MySqlStorageConfiguration.ActiveConfigurationPath;
        var targets = ReadRegisteredTargets(fixture);
        var saved = await new MySqlConnectionSetupService(active).SavePendingAsync(new(options with { Server = "localhost" }));
        Assert.True(saved.Saved, saved.ErrorCode);
        var pendingBytes = await File.ReadAllBytesAsync(saved.PendingProfilePath);
        var inspection = await MySqlStorageConfiguration.InspectProfileAsync(saved.PendingProfilePath);
        Assert.True(inspection.Connected && inspection.CanUse, inspection.ErrorCode);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(pendingBytes)), inspection.ProfileSha256);

        var result = await MySqlStorageConfiguration.PromotePendingAsync(active, inspection.ProfileSha256!);

        Assert.True(result.Promoted, result.ErrorCode);
        Assert.False(result.PendingRetained);
        Assert.NotNull(result.ActiveBackupPath);
        Assert.StartsWith(Path.GetFullPath(fixture.Root) + Path.DirectorySeparatorChar,
            Path.GetFullPath(result.ActiveBackupPath), StringComparison.OrdinalIgnoreCase);
        AssertBytesUnchanged(before, await File.ReadAllBytesAsync(result.ActiveBackupPath));
        AssertBytesUnchanged(pendingBytes, await File.ReadAllBytesAsync(active));
        Assert.False(File.Exists(saved.PendingProfilePath));
        Assert.Equal("localhost", MySqlStorageConfiguration.ReadOptions(active).Server);
        Assert.Equal(activeMapping, MySqlStorageConfiguration.ActiveConfigurationPath);
        AssertRegisteredTargetsUnchanged(fixture, targets);
        Assert.Single(Directory.GetFiles(fixture.Root, "mysql-storage.json.before-*.backup"));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.writing-*"));
    }

    [MySqlFact]
    public async Task ReplacedPendingRejectsStaleInspectionHashAndPreservesNewCandidate()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var (active, options) = await CreateActiveProfileAsync(fixture);
        var before = await File.ReadAllBytesAsync(active);
        var targets = ReadRegisteredTargets(fixture);
        var service = new MySqlConnectionSetupService(active);
        var first = await service.SavePendingAsync(new(options));
        Assert.True(first.Saved, first.ErrorCode);
        var inspection = await MySqlStorageConfiguration.InspectProfileAsync(first.PendingProfilePath);
        Assert.True(inspection.CanUse);
        Assert.NotNull(inspection.ProfileSha256);
        var replacement = await service.SavePendingAsync(new(options with { Server = "localhost" }));
        Assert.True(replacement.Saved, replacement.ErrorCode);
        var replacementBytes = await File.ReadAllBytesAsync(replacement.PendingProfilePath);
        Assert.NotEqual(inspection.ProfileSha256, Convert.ToHexString(SHA256.HashData(replacementBytes)));

        var result = await MySqlStorageConfiguration.PromotePendingAsync(active, inspection.ProfileSha256);

        Assert.False(result.Promoted);
        Assert.Equal("CandidateChanged", result.ErrorCode);
        Assert.Null(result.ActiveBackupPath);
        AssertBytesUnchanged(before, await File.ReadAllBytesAsync(active));
        AssertBytesUnchanged(replacementBytes, await File.ReadAllBytesAsync(replacement.PendingProfilePath));
        AssertRegisteredTargetsUnchanged(fixture, targets);
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.backup"));
    }

    [MySqlFact]
    public async Task FailedAuthenticationCannotReplacePreviouslySavedCandidateOrActiveProfile()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var (active, options) = await CreateActiveProfileAsync(fixture);
        var service = new MySqlConnectionSetupService(active);
        var saved = await service.SavePendingAsync(new(options));
        Assert.True(saved.Saved, saved.ErrorCode);
        var activeBytes = await File.ReadAllBytesAsync(active);
        var pendingBytes = await File.ReadAllBytesAsync(saved.PendingProfilePath);
        var targets = ReadRegisteredTargets(fixture);
        var unrelatedPassword = Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N"));
        try
        {
            var request = new MySqlConnectionRequest(options with { UserId = "obs_missing_" + Guid.NewGuid().ToString("N")[..12] }, unrelatedPassword);
            var result = await service.SavePendingAsync(request);
            Assert.False(result.Saved);
            Assert.False(result.Inspection.Connected);
            Assert.NotEmpty(result.ErrorCode);
        }
        finally { CryptographicOperations.ZeroMemory(unrelatedPassword); }
        AssertBytesUnchanged(activeBytes, await File.ReadAllBytesAsync(active));
        AssertBytesUnchanged(pendingBytes, await File.ReadAllBytesAsync(saved.PendingProfilePath));
        AssertRegisteredTargetsUnchanged(fixture, targets);
    }

    [MySqlFact]
    public async Task CanceledPromotionLeavesBothFilesAndCurrentTargetsUnchanged()
    {
        await using var fixture = await MySqlFixture.CreateAsync(plaintext: true);
        var (active, options) = await CreateActiveProfileAsync(fixture);
        var saved = await new MySqlConnectionSetupService(active).SavePendingAsync(new(options));
        Assert.True(saved.Saved, saved.ErrorCode);
        var activeBytes = await File.ReadAllBytesAsync(active);
        var pendingBytes = await File.ReadAllBytesAsync(saved.PendingProfilePath);
        var targets = ReadRegisteredTargets(fixture);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MySqlStorageConfiguration.PromotePendingAsync(
            active, Convert.ToHexString(SHA256.HashData(pendingBytes)), cancellation.Token));

        AssertBytesUnchanged(activeBytes, await File.ReadAllBytesAsync(active));
        AssertBytesUnchanged(pendingBytes, await File.ReadAllBytesAsync(saved.PendingProfilePath));
        AssertRegisteredTargetsUnchanged(fixture, targets);
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.backup"));
    }

    [Fact]
    public void ExplicitEmptyPasswordSurvivesProtectedProfileRoundTripWithoutAnyConnection()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "ObserverPendingConfigurationTests", Guid.NewGuid().ToString("N"));
        var active = Path.Combine(root, "mysql-storage.json");
        var options = new MySqlStorageOptions("127.0.0.1", 3306, "fixture", "empty_monitor", "empty_catalog", "empty_wallet", true);
        var activeMapping = MySqlStorageConfiguration.ActiveConfigurationPath;
        try
        {
            MySqlStorageConfiguration.Save(active, options, []);
            using (var decoded = MySqlStorageConfiguration.DecodeCredentials(MySqlStorageConfiguration.ReadBytes(active)))
            {
                Assert.Empty(decoded.Password);
                Assert.Equal(options, decoded.Options);
            }
            using (var reused = MySqlStorageConfiguration.CaptureCredentials(new(options), active)) Assert.Empty(reused.Password);
            using (var selected = MySqlStorageConfiguration.CaptureCredentials(new(options, explicitEmptyPassword: true), active))
                Assert.Empty(selected.Password);
            Assert.Equal(options, MySqlStorageConfiguration.ReadOptions(active));
            Assert.Equal(activeMapping, MySqlStorageConfiguration.ActiveConfigurationPath);
            Assert.Single(Directory.GetFiles(root));
            var pending = MySqlStorageConfiguration.PendingPathFor(active);
            File.WriteAllText(pending, "{invalid-profile");
            var correctedOptions = options with { Server = "localhost" };
            using (var recovered = MySqlStorageConfiguration.CaptureCredentials(new(correctedOptions), active))
            {
                Assert.Empty(recovered.Password);
                Assert.Equal(correctedOptions, recovered.Options);
            }
            Assert.Equal("{invalid-profile", File.ReadAllText(pending));
            Assert.Equal(options, MySqlStorageConfiguration.ReadOptions(active));
            Assert.Equal(activeMapping, MySqlStorageConfiguration.ActiveConfigurationPath);
        }
        finally
        {
            var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ObserverPendingConfigurationTests")) + Path.DirectorySeparatorChar;
            var resolved = Path.GetFullPath(root);
            if (!resolved.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid isolated configuration cleanup target.");
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }

    private static async Task<(string ActivePath, MySqlStorageOptions Options)> CreateActiveProfileAsync(MySqlFixture fixture)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Isolated test credentials require Windows user protection.");
        var targets = ReadRegisteredTargets(fixture);
        var connection = new MySqlConnectionStringBuilder(targets[0].ConnectionString);
        var options = new MySqlStorageOptions(connection.Server, connection.Port, connection.UserID,
            targets[0].DatabaseName, targets[1].DatabaseName, targets[2].DatabaseName, true);
        var path = Environment.GetEnvironmentVariable("USDTOBSERVER_MYSQL_ADMIN_FILE")
            ?? throw new InvalidOperationException("Protected test credential file is required.");
        var password = ProtectedData.Unprotect(await File.ReadAllBytesAsync(path), null, DataProtectionScope.CurrentUser);
        var active = Path.Combine(fixture.Root, "mysql-storage.json");
        try { MySqlStorageConfiguration.Save(active, options, password); }
        finally { CryptographicOperations.ZeroMemory(password); }
        return (active, options);
    }

    private static MySqlTarget[] ReadRegisteredTargets(MySqlFixture fixture) =>
        new[] { fixture.MonitorPath, fixture.CatalogPath, fixture.VaultPath }.Select(path =>
            StorageRegistry.TryGet(path, out var target) ? target : throw new InvalidOperationException("Fixture target is missing.")).ToArray();

    private static void AssertRegisteredTargetsUnchanged(MySqlFixture fixture, IReadOnlyList<MySqlTarget> expected)
    {
        var actual = ReadRegisteredTargets(fixture);
        for (var index = 0; index < actual.Length; index++) Assert.Same(expected[index], actual[index]);
    }

    private static void AssertBytesUnchanged(byte[] expected, byte[] actual) =>
        Assert.True(CryptographicOperations.FixedTimeEquals(expected, actual), "Protected profile bytes changed unexpectedly.");
}
