using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;
using NativeSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlSchemaTests
{
    [Fact]
    public async Task ExplicitManifestMatchesActualCurrentSqliteFactories()
    {
        var root = Path.Combine(Path.GetTempPath(), "ObserverSchemaManifestTests", Guid.NewGuid().ToString("N"));
        var monitorPath = Path.Combine(root, "observer.db"); var catalogPath = Path.Combine(root, "catalog.db"); var vaultPath = Path.Combine(root, "vault.db");
        var password = Encoding.UTF8.GetBytes("schema-only-fixture-password");
        try
        {
            var monitor = new ObserverStore(monitorPath); monitor.Initialize();
            await new OwnWalletCatalogStore(catalogPath, monitorPath).InitializeAsync();
            await new WalletVaultStore(vaultPath, monitorPath, catalogPath).CreateAsync(password);
            foreach (var pair in new[] { (RelationalStoreRole.Monitor, monitorPath), (RelationalStoreRole.Catalog, catalogPath), (RelationalStoreRole.Vault, vaultPath) })
            {
                using var c = new NativeSqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = pair.Item2, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); c.Open();
                foreach (var table in MySqlSchema.GetLegacyTables(pair.Item1))
                {
                    using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA table_info(" + MySqlSchema.Quote(table.Name) + ")"; using var rows = cmd.ExecuteReader();
                    foreach (var column in table.Columns)
                    { Assert.True(rows.Read()); Assert.Equal(column.Name, rows.GetString(1)); Assert.Equal(column.SqliteType, rows.GetString(2)); Assert.Equal(column.PrimaryOrder, rows.GetInt32(5)); }
                    Assert.False(rows.Read());
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password); NativeSqliteConnection.ClearAllPools();
            var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ObserverSchemaManifestTests")) + Path.DirectorySeparatorChar;
            var resolved = Path.GetFullPath(root); if (!resolved.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid fixture cleanup target");
            if (Directory.Exists(resolved)) Directory.Delete(resolved, true);
        }
    }

    [MySqlFact]
    public async Task ManagedSchemasEnforceForeignKeysChecksBinaryAddressesAndActiveOnlyUniqueness()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        foreach (var role in fixture.Roles) { using var c = fixture.OpenNative(role); MySqlSchema.VerifyManagedStructure(c, role); }
        using var monitor = fixture.OpenNative(RelationalStoreRole.Monitor);
        using var insert = monitor.CreateCommand(); insert.CommandText = "INSERT INTO `Monitors`(`Id`,`Config`) VALUES('monitor','{}')"; insert.ExecuteNonQuery();
        insert.CommandText = "INSERT INTO `CaptureBindings` VALUES('missing','missing')";
        Assert.Throws<MySqlException>(() => insert.ExecuteNonQuery());
        insert.CommandText = "INSERT INTO `NotificationHistory`(`MonitorId`,`Kind`,`AnchorUtc`,`DeadlineUtc`,`CoveredHeight`,`Message`,`State`,`CreatedUtc`) VALUES('monitor','fixture',1,2,1,'fixture','Active',1)";
        insert.ExecuteNonQuery(); Assert.Throws<MySqlException>(() => insert.ExecuteNonQuery());
        insert.CommandText = "UPDATE `NotificationHistory` SET `State`='Historical'"; insert.ExecuteNonQuery();
        insert.CommandText = "INSERT INTO `NotificationHistory`(`MonitorId`,`Kind`,`AnchorUtc`,`DeadlineUtc`,`CoveredHeight`,`Message`,`State`,`CreatedUtc`) VALUES('monitor','fixture',1,2,1,'fixture','Historical',1)";
        insert.ExecuteNonQuery(); insert.ExecuteNonQuery();
        using var catalog = fixture.OpenNative(RelationalStoreRole.Catalog);
        using var cmd = catalog.CreateCommand(); cmd.CommandText = "INSERT INTO `OwnWallets`(`Chain`,`Address`,`WalletId`,`KeyReference`,`RegisteredUtc`) VALUES(2,'TCaseSensitive','fixture','ref',1),(2,'Tcasesensitive','fixture','ref',1)"; cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT COUNT(*) FROM `OwnWallets`"; Assert.Equal(2L, Convert.ToInt64(cmd.ExecuteScalar()));
        cmd.CommandText = "INSERT INTO `OwnWallets`(`Chain`,`Address`,`WalletId`,`KeyReference`,`RegisteredUtc`) VALUES(99,'wrong','fixture','ref',1)";
        Assert.Throws<MySqlException>(() => cmd.ExecuteNonQuery());
        MySqlSchema.VerifyManagedStructure(catalog, RelationalStoreRole.Catalog);
    }

    [MySqlFact]
    public async Task UnmanagedOrInterruptedSchemasAreNeverAdoptedAndUnknownObjectsFailVerification()
    {
        await using var fixture = await MySqlFixture.CreateAsync(initializeSchemas: false);
        using var monitor = fixture.OpenNative(RelationalStoreRole.Monitor); using var cmd = monitor.CreateCommand();
        cmd.CommandText = "CREATE TABLE `PreserveMe` (`Id` BIGINT PRIMARY KEY)"; cmd.ExecuteNonQuery();
        Assert.Throws<InvalidDataException>(() => MySqlSchema.Initialize(monitor, RelationalStoreRole.Monitor));
        cmd.CommandText = "SELECT COUNT(*) FROM `PreserveMe`"; Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
        using var catalog = fixture.OpenNative(RelationalStoreRole.Catalog); MySqlSchema.Initialize(catalog, RelationalStoreRole.Catalog);
        using var tamper = catalog.CreateCommand(); tamper.CommandText = "ALTER TABLE `OwnWallets` MODIFY `Address` VARCHAR(128) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci NOT NULL"; tamper.ExecuteNonQuery();
        Assert.Throws<InvalidDataException>(() => MySqlSchema.VerifyManagedStructure(catalog, RelationalStoreRole.Catalog));
    }

    [MySqlFact]
    public async Task DeletedAutoincrementHighWaterSurvivesImportAndPortableSnapshot()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var legacy = Path.Combine(fixture.Root, "legacy-catalog.db"); var store = new OwnWalletCatalogStore(legacy, Path.Combine(fixture.Root, "legacy-monitor.db"));
        await store.InitializeAsync();
        for (var i = 1; i <= 5; i++) await store.RegisterAsync(new(Chain.Ethereum, "0x" + i.ToString("x40"), "fixture", "ref"));
        using (var c = new NativeSqliteConnection("Data Source=" + legacy))
        { c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "DELETE FROM OwnWallets WHERE Id>2; UPDATE OwnWalletCatalogMetadata SET RegisteredCount=2"; cmd.ExecuteNonQuery(); }
        using var target = fixture.OpenNative(RelationalStoreRole.Catalog);
        await MySqlMigrationService.ImportSqliteAsync(legacy, target, RelationalStoreRole.Catalog);
        await MySqlMigrationService.VerifyAsync(legacy, target, RelationalStoreRole.Catalog);
        var next = await fixture.Catalog.RegisterAsync(new(Chain.Ethereum, "0x" + 6.ToString("x40"), "fixture", "ref")); Assert.True(next.Id > 5);
        using (var delete = target.CreateCommand()) { delete.CommandText = "DELETE FROM OwnWallets WHERE Id>2; UPDATE OwnWalletCatalogMetadata SET RegisteredCount=2"; delete.ExecuteNonQuery(); }
        var backup = Path.Combine(fixture.Root, "catalog-backup.db"); await MySqlSnapshot.ExportAsync(target, RelationalStoreRole.Catalog, backup);
        var restored = new OwnWalletCatalogStore(backup, Path.Combine(fixture.Root, "other-monitor.db"));
        var restoredNext = await restored.RegisterAsync(new(Chain.Ethereum, "0x" + 7.ToString("x40"), "fixture", "ref")); Assert.True(restoredNext.Id > next.Id);
    }
}
