using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class OwnWalletCatalogTests : IDisposable
{
    private const string LegacyWalletSchema = "CREATE TABLE OwnWallets(Id INTEGER PRIMARY KEY AUTOINCREMENT, Chain INTEGER NOT NULL CHECK(Chain IN(0,1,2)), Address TEXT NOT NULL, WalletId TEXT NOT NULL, KeyReference TEXT NOT NULL, RegisteredUtc INTEGER NOT NULL CHECK(RegisteredUtc>0), UNIQUE(Chain,Address))";
    private const string LegacyMetadataSchema = "CREATE TABLE OwnWalletCatalogMetadata(Singleton INTEGER PRIMARY KEY CHECK(Singleton=1), RegisteredCount INTEGER NOT NULL CHECK(RegisteredCount>=0), LastRegisteredUtc INTEGER NOT NULL CHECK(LastRegisteredUtc>=0))";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverOwnWalletCatalog", Guid.NewGuid().ToString("N"));
    private string MainPath => Path.Combine(_root, "observer.db");
    private string CatalogPath => Path.Combine(_root, "Wallets", "catalog.db");
    private OwnWalletCatalogStore Store() => new(CatalogPath, MainPath);
    private static OwnWalletRegistration Wallet(int number, Chain chain = Chain.Ethereum) => new(chain, "0x" + number.ToString("x40"), "wallet-" + number, "vault:wallet-" + number);

    [Fact]
    public async Task BatchPreservesInputOrderNormalizesDuplicatesAndCountsOnlyNewAddresses()
    {
        var store = Store(); await store.InitializeAsync();
        var existing = await store.RegisterAsync(Wallet(10));
        OwnWalletRegistration[] batch = [Wallet(20), Wallet(10) with { Address = "  0x" + Wallet(10).Address[2..].ToUpperInvariant() + "  " }, Wallet(20), Wallet(10, Chain.Bsc)];
        var entries = await store.RegisterBatchAsync(batch);
        Assert.Equal(batch.Length, entries.Count);
        Assert.Equal(existing, entries[1]); Assert.Equal(entries[0], entries[2]);
        Assert.Equal(Chain.Bsc, entries[3].Chain); Assert.NotEqual(existing.Id, entries[3].Id);
        Assert.Equal(new[] { Wallet(20).Address, Wallet(10).Address, Wallet(20).Address, Wallet(10).Address }, entries.Select(entry => entry.Address));
        var summary = await store.SummaryAsync(); Assert.Equal(3, summary.Count);
        Assert.Equal(entries, await Store().RegisterBatchAsync(batch));
        Assert.Equal(summary, await store.SummaryAsync());
        Assert.False(File.Exists(MainPath));
    }

    [Fact]
    public async Task InvalidAndInternallyConflictingBatchesAreRejectedBeforeAnyPublication()
    {
        var store = Store();
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.RegisterBatchAsync(null!));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.RegisterBatchAsync([]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.RegisterBatchAsync(Enumerable.Range(1, OwnWalletCatalogStore.MaximumRegistrationBatchSize + 1).Select(number => Wallet(number)).ToArray()));
        Assert.False(Directory.Exists(_root));
        await store.InitializeAsync();
        await Assert.ThrowsAsync<FormatException>(() => store.RegisterBatchAsync([Wallet(1), Wallet(2) with { Address = "bad" }]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RegisterBatchAsync([Wallet(1), Wallet(1) with { KeyReference = "another-reference" }]));
        Assert.Equal(0, (await store.SummaryAsync()).Count); Assert.Empty((await store.ReadPageAsync()).Rows);
    }

    [Fact]
    public async Task ConflictingExistingAddressRejectsWholeBatchAndRetryKeepsExistingIdentity()
    {
        var store = Store(); await store.InitializeAsync();
        var existing = await store.RegisterAsync(Wallet(3)); var before = await store.SummaryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RegisterBatchAsync([Wallet(1), Wallet(2), Wallet(3) with { WalletId = "different-wallet" }]));
        Assert.Equal(before, await store.SummaryAsync()); Assert.Equal(new[] { existing }, (await store.ReadPageAsync()).Rows);
        var retried = await store.RegisterBatchAsync([Wallet(1), Wallet(2), Wallet(3)]);
        Assert.Equal(existing, retried[2]); Assert.Equal(3, (await store.SummaryAsync()).Count);
    }

    [Fact]
    public async Task ConcurrentBatchesFromSeparateStoresKeepSharedIdentitiesAndCorrectCount()
    {
        var first = Store(); await first.InitializeAsync(); var second = Store();
        var batches = await Task.WhenAll(
            first.RegisterBatchAsync(Enumerable.Range(1, 30).Select(number => Wallet(number)).ToArray()),
            second.RegisterBatchAsync(Enumerable.Range(16, 30).Select(number => Wallet(number)).ToArray()));
        Assert.Equal(batches[0].Skip(15), batches[1].Take(15));
        Assert.Equal(45, (await first.SummaryAsync()).Count);
        Assert.Equal(45, (await first.ReadPageAsync(pageSize: 100)).Rows.Count);
    }

    [Fact]
    public async Task MaximumBatchCanBeCommittedAndCancelledBatchLeavesNoPartialRows()
    {
        var store = Store(); await store.InitializeAsync();
        var batch = Enumerable.Range(1, OwnWalletCatalogStore.MaximumRegistrationBatchSize).Select(number => Wallet(number)).ToArray();
        using (var blocker = OpenCatalog())
        using (var transaction = blocker.BeginTransaction())
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RegisterBatchAsync(batch, cancellation.Token));
        }
        Assert.Equal(0, (await store.SummaryAsync()).Count); Assert.Empty((await store.ReadPageAsync()).Rows);
        Assert.Equal(batch.Length, (await store.RegisterBatchAsync(batch)).Count);
        Assert.Equal(batch.Length, (await store.SummaryAsync()).Count);
    }

    [Fact]
    public async Task CatalogInitializationAndRegistrationNeverTouchMonitoringDatabase()
    {
        Directory.CreateDirectory(_root);
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = MainPath, Pooling = false }.ToString()))
        {
            c.Open(); using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE Monitors(Id TEXT PRIMARY KEY); INSERT INTO Monitors VALUES('keep'); PRAGMA user_version=13;"; cmd.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(MainPath); var store = Store();
        await store.InitializeAsync(); await store.InitializeAsync(); await store.RegisterAsync(Wallet(1));
        Assert.Equal(before, File.ReadAllBytes(MainPath));
        Assert.Equal(new[] { "OwnWalletCatalogMetadata", "OwnWallets" }, CatalogTableNames());
        var summary = await store.SummaryAsync(); Assert.Equal(1, summary.Count); Assert.Equal(2, summary.SchemaVersion); Assert.True(summary.LastRegisteredUtc > 0);
        Assert.True(Guid.TryParseExact(summary.CatalogId, "N", out var identity) && identity != Guid.Empty);
        var health = await store.CheckHealthAsync(); Assert.True(health.IsHealthy); Assert.Contains("未验证", health.Detail);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public void MonitoringFileAndSidecarsCannotBeSelected(string suffix)
    {
        Assert.Throws<ArgumentException>(() => new OwnWalletCatalogStore(MainPath + suffix, MainPath));
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task ReadsAndRegistrationDoNotImplicitlyInitializeOrCreateFiles()
    {
        var store = Store();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SummaryAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadPageAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.FindAsync(Chain.Ethereum, Wallet(1).Address));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RegisterAsync(Wallet(1)));
        Assert.False((await store.CheckHealthAsync()).IsHealthy);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public async Task ExistingUnmanagedDatabaseIsRejectedWithoutAnyChanges()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
        using (var c = OpenCatalog())
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = "CREATE TABLE Monitors(Id TEXT); INSERT INTO Monitors VALUES('preserve'); PRAGMA user_version=13;"; cmd.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(CatalogPath); var store = Store();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.RegisterAsync(Wallet(1)));
        Assert.Equal(before, File.ReadAllBytes(CatalogPath));
    }

    [Fact]
    public async Task NewerOrModifiedSchemaIsRejected()
    {
        var store = Store(); await store.InitializeAsync();
        using (var c = OpenCatalog())
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA user_version=999"; cmd.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SummaryAsync());
        using (var c = OpenCatalog())
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA user_version=2; CREATE TABLE Unexpected(Value TEXT)"; cmd.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.RegisterAsync(Wallet(1)));
    }

    [Fact]
    public async Task CatalogIdentityIsStableAcrossRegistrationAndReopeningAndDistinctForNewCatalogs()
    {
        var store = Store(); await store.InitializeAsync();
        var original = await store.SummaryAsync();
        Assert.True(Guid.TryParseExact(original.CatalogId, "N", out var identity) && identity != Guid.Empty);
        await store.RegisterAsync(Wallet(17));
        await store.InitializeAsync();
        var reopened = Store(); await reopened.InitializeAsync();
        Assert.Equal(original.CatalogId, (await reopened.SummaryAsync()).CatalogId);
        var other = new OwnWalletCatalogStore(Path.Combine(_root, "AnotherCatalog", "catalog.db"), MainPath);
        await other.InitializeAsync();
        Assert.NotEqual(original.CatalogId, (await other.SummaryAsync()).CatalogId);
    }

    [Fact]
    public async Task ExactVersionOneCatalogMigratesAtomicallyAndRetainsEntriesCountsAndStableIdentity()
    {
        var entries = CreateLegacyCatalog();
        var store = Store();
        // Read and registration paths cannot silently adopt or migrate an old catalog.
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SummaryAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.FindAsync(entries[0].Chain, entries[0].Address));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.RegisterAsync(Wallet(99)));
        Assert.Equal(1, ReadCatalogVersion());

        await store.InitializeAsync();
        var summary = await store.SummaryAsync();
        Assert.Equal(2, summary.SchemaVersion);
        Assert.Equal(entries.Length, summary.Count);
        Assert.Equal(entries.Max(entry => entry.RegisteredUtc), summary.LastRegisteredUtc);
        Assert.True(Guid.TryParseExact(summary.CatalogId, "N", out var identity) && identity != Guid.Empty);
        Assert.Equal(entries, (await store.ReadPageAsync()).Rows);
        Assert.Equal(entries[1], await store.FindAsync(entries[1].Chain, entries[1].Address));
        Assert.Equal(new[] { "OwnWalletCatalogMetadata", "OwnWallets" }, CatalogTableNames());

        var reopened = Store();
        await reopened.InitializeAsync(); await reopened.InitializeAsync();
        Assert.Equal(summary, await reopened.SummaryAsync());
        Assert.Equal(entries, (await reopened.ReadPageAsync()).Rows);
        Assert.True((await reopened.CheckHealthAsync()).IsHealthy);
        var added = await reopened.RegisterAsync(Wallet(99));
        Assert.True(added.Id > entries.Max(entry => entry.Id));
        Assert.Equal(summary.CatalogId, (await reopened.SummaryAsync()).CatalogId);
        Assert.Equal(3, (await reopened.SummaryAsync()).Count);
    }

    [Theory]
    [InlineData("CREATE TABLE Unexpected(Value TEXT)")]
    [InlineData("ALTER TABLE OwnWallets ADD COLUMN Unexpected TEXT")]
    [InlineData("PRAGMA application_id=0")]
    public async Task UnknownLegacySchemaOrApplicationIsRejectedWithoutChanges(string modification)
    {
        CreateLegacyCatalog();
        using (var c = OpenCatalog())
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = modification; cmd.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(CatalogPath);
        await Assert.ThrowsAsync<InvalidDataException>(() => Store().InitializeAsync());
        Assert.Equal(before, File.ReadAllBytes(CatalogPath));
        Assert.Equal(1, ReadCatalogVersion());
    }

    [Fact]
    public async Task CancellationWhileWaitingForMigrationLeavesVersionOneIntactAndCanRetry()
    {
        var entries = CreateLegacyCatalog(); var store = Store();
        using (var blocker = OpenCatalog())
        using (var tx = blocker.BeginTransaction())
        {
            using var cmd = blocker.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "UPDATE OwnWalletCatalogMetadata SET LastRegisteredUtc=LastRegisteredUtc WHERE Singleton=1";
            cmd.ExecuteNonQuery();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.InitializeAsync(cancellation.Token));
        }
        Assert.Equal(1, ReadCatalogVersion());
        Assert.Equal(new[] { "OwnWalletCatalogMetadata", "OwnWallets" }, CatalogTableNames());
        await store.InitializeAsync();
        Assert.Equal(entries, (await store.ReadPageAsync()).Rows);
        Assert.Equal(entries.Length, (await store.SummaryAsync()).Count);
    }

    [Fact]
    public async Task MalformedVersionTwoIdentityIsRejected()
    {
        var store = Store(); await store.InitializeAsync();
        using (var c = OpenCatalog())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE OwnWalletCatalogMetadata SET CatalogId='not-a-catalog-identity' WHERE Singleton=1";
            cmd.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(CatalogPath);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SummaryAsync());
        Assert.Equal(before, File.ReadAllBytes(CatalogPath));
    }

    [Fact]
    public async Task FindUsesFullAddressAndNetworkAndReturnsRegisteredReferences()
    {
        var store = Store(); await store.InitializeAsync();
        var ethereum = await store.RegisterAsync(Wallet(301));
        var bsc = await store.RegisterAsync(Wallet(301, Chain.Bsc) with { WalletId = "bsc-wallet", KeyReference = "vault:bsc-wallet" });
        Assert.Equal(ethereum, await store.FindAsync(Chain.Ethereum, "  " + ethereum.Address.ToUpperInvariant().Replace("0X", "0x", StringComparison.Ordinal) + "  "));
        Assert.Equal(bsc, await store.FindAsync(Chain.Bsc, bsc.Address));
        Assert.Null(await store.FindAsync(Chain.Ethereum, Wallet(302).Address));
        // An address sharing the registered address's last four characters must not match it.
        var sameTail = "0x1" + ethereum.Address[3..];
        Assert.Null(await store.FindAsync(Chain.Ethereum, sameTail));
        var tron = await store.RegisterAsync(new(Chain.Tron, TronAddress.FromHex("41" + new string('1', 40)), "tron-wallet", "vault:tron-wallet"));
        Assert.Equal(tron, await store.FindAsync(Chain.Tron, " " + tron.Address + " "));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.FindAsync((Chain)999, ethereum.Address));
        await Assert.ThrowsAsync<FormatException>(() => store.FindAsync(Chain.Tron, "1234"));
        await Assert.ThrowsAsync<FormatException>(() => store.FindAsync(Chain.Ethereum, "1234"));
    }

    [Fact]
    public async Task SameIdentityIsIdempotentAndConflictingReferencesAreRejected()
    {
        var store = Store(); await store.InitializeAsync(); var registration = Wallet(31);
        var first = await store.RegisterAsync(registration);
        Assert.Equal(first, await store.RegisterAsync(registration with { Address = registration.Address.ToUpperInvariant().Replace("0X", "0x", StringComparison.Ordinal) }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RegisterAsync(registration with { WalletId = "another-wallet" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RegisterAsync(registration with { KeyReference = "vault:another" }));
        Assert.Equal(1, (await store.SummaryAsync()).Count);
        Assert.Equal(first, Assert.Single((await store.ReadPageAsync()).Rows));
        await store.RegisterAsync(registration with { Chain = Chain.Bsc });
        Assert.Equal(2, (await store.SummaryAsync()).Count);
    }

    [Fact]
    public async Task KeysetPagesAreBoundedAndDoNotRepeatRows()
    {
        var store = Store(); await store.InitializeAsync();
        for (var i = 1; i <= 23; i++) await store.RegisterAsync(Wallet(i));
        List<long> ids = []; long? cursor = null;
        do
        {
            var page = await store.ReadPageAsync(cursor, pageSize: 7);
            Assert.InRange(page.Rows.Count, 1, 7); ids.AddRange(page.Rows.Select(row => row.Id)); cursor = page.NextCursor;
        } while (cursor != null);
        Assert.Equal(23, ids.Count); Assert.Equal(23, ids.Distinct().Count()); Assert.Equal(ids.Order(), ids);
        Assert.Empty((await store.ReadPageAsync(afterId: ids[^1])).Rows);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ReadPageAsync(pageSize: 101));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ReadPageAsync(pageSize: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ReadPageAsync(afterId: -1));
    }

    [Fact]
    public async Task PrecancelledOperationsCreateNothingAndInitializationCanRetry()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel(); var store = Store();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.InitializeAsync(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RegisterAsync(Wallet(1), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadPageAsync(token: cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.FindAsync(Chain.Ethereum, Wallet(1).Address, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SummaryAsync(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CheckHealthAsync(cancellation.Token));
        Assert.False(Directory.Exists(_root));
        await store.InitializeAsync(); Assert.Equal(0, (await store.SummaryAsync()).Count);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(CatalogPath)!, "*.initializing-*"));
    }

    private OwnWalletCatalogEntry[] CreateLegacyCatalog()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
        var first = Wallet(100); var second = Wallet(101, Chain.Bsc);
        OwnWalletCatalogEntry[] entries =
        [
            new(3, first.Chain, first.Address, first.WalletId, first.KeyReference, 1700000000000),
            new(19, second.Chain, second.Address, second.WalletId, second.KeyReference, 1700000001000)
        ];
        using var c = OpenCatalog(); using var cmd = c.CreateCommand();
        cmd.CommandText = LegacyWalletSchema + ";" + LegacyMetadataSchema + "; PRAGMA application_id=1331118913; PRAGMA user_version=1;";
        cmd.ExecuteNonQuery();
        foreach (var entry in entries)
        {
            cmd.CommandText = "INSERT INTO OwnWallets(Id,Chain,Address,WalletId,KeyReference,RegisteredUtc) VALUES($id,$chain,$address,$wallet,$key,$utc)";
            cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$id", entry.Id); cmd.Parameters.AddWithValue("$chain", (int)entry.Chain);
            cmd.Parameters.AddWithValue("$address", entry.Address); cmd.Parameters.AddWithValue("$wallet", entry.WalletId);
            cmd.Parameters.AddWithValue("$key", entry.KeyReference); cmd.Parameters.AddWithValue("$utc", entry.RegisteredUtc);
            cmd.ExecuteNonQuery();
        }
        cmd.Parameters.Clear();
        cmd.CommandText = "INSERT INTO OwnWalletCatalogMetadata VALUES(1,2,1700000001000)"; cmd.ExecuteNonQuery();
        return entries;
    }

    private int ReadCatalogVersion()
    {
        using var c = OpenCatalog(); using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task CancellationDuringWriteContentionDoesNotCommitRegistration()
    {
        var store = Store(); await store.InitializeAsync();
        using (var blocker = OpenCatalog())
        using (var tx = blocker.BeginTransaction())
        {
            using var cmd = blocker.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "UPDATE OwnWalletCatalogMetadata SET LastRegisteredUtc=LastRegisteredUtc WHERE Singleton=1"; cmd.ExecuteNonQuery();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RegisterAsync(Wallet(1), cancellation.Token));
        }
        Assert.Equal(0, (await store.SummaryAsync()).Count);
        Assert.Empty((await store.ReadPageAsync()).Rows);
        await store.RegisterAsync(Wallet(1)); Assert.Equal(1, (await store.SummaryAsync()).Count);
    }

    [Fact]
    public async Task OnlyFullValidPublicAddressesAndOpaqueReferencesAreAccepted()
    {
        var store = Store(); await store.InitializeAsync();
        await Assert.ThrowsAsync<FormatException>(() => store.RegisterAsync(Wallet(1) with { Address = "1234" }));
        await Assert.ThrowsAsync<FormatException>(() => store.RegisterAsync(Wallet(1, Chain.Tron)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.RegisterAsync(Wallet(1) with { Chain = (Chain)999 }));
        foreach (var reference in new[] { new string('a', 64), "0x" + new string('1', 64), "seed:words", "xprvExample", "private_key:123", "one two three", "vault:passWord" })
            await Assert.ThrowsAsync<ArgumentException>(() => store.RegisterAsync(Wallet(1) with { KeyReference = reference }));
        var tron = TronAddress.FromHex("41" + new string('1', 40));
        Assert.Equal(tron, (await store.RegisterAsync(Wallet(1, Chain.Tron) with { Address = tron })).Address);
        Assert.Equal(1, (await store.SummaryAsync()).Count);
    }

    private SqliteConnection OpenCatalog()
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = CatalogPath, Pooling = false }.ToString()); c.Open(); return c;
    }
    private string[] CatalogTableNames()
    {
        using var c = OpenCatalog(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using var reader = cmd.ExecuteReader(); List<string> names = []; while (reader.Read()) names.Add(reader.GetString(0)); return names.ToArray();
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
