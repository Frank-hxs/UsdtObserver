using System.Diagnostics;
using System.Globalization;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class MySqlOwnWalletCatalogTests
{
    private static OwnWalletRegistration Wallet(int number) =>
        new(Chain.Ethereum, "0x" + number.ToString("x40"), "wallet-" + number, "catalog:ref-" + number);

    [MySqlFact]
    public async Task MaximumBatchAndConcurrentOverlapsKeepIdsCountsAndIdempotence()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var catalog = fixture.Catalog; await catalog.InitializeAsync();
        var registrations = Enumerable.Range(1, OwnWalletCatalogStore.MaximumRegistrationBatchSize).Select(Wallet).ToArray();
        var results = await Task.WhenAll(catalog.RegisterBatchAsync(registrations), fixture.Catalog.RegisterBatchAsync(registrations.Reverse().ToArray()));
        Assert.Equal(results[0], results[1].Reverse());
        Assert.Equal(registrations.Length, (await catalog.SummaryAsync()).Count);
        var summary = await catalog.SummaryAsync();
        var repeated = await fixture.Catalog.RegisterBatchAsync([Wallet(1), Wallet(2), Wallet(1)]);
        Assert.Equal(results[0][0], repeated[0]); Assert.Equal(results[0][1], repeated[1]); Assert.Equal(repeated[0], repeated[2]);
        Assert.Equal(summary, await catalog.SummaryAsync());
        Assert.False(File.Exists(fixture.CatalogPath));
    }

    [MySqlFact]
    public async Task ConflictingAddressRejectsWholeBatchWithoutPublishingNewRows()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var catalog = fixture.Catalog; await catalog.InitializeAsync();
        var existing = await catalog.RegisterAsync(Wallet(3)); var before = await catalog.SummaryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RegisterBatchAsync([Wallet(1), Wallet(2), Wallet(3) with { KeyReference = "different-ref" }]));
        Assert.Equal(before, await catalog.SummaryAsync());
        Assert.Equal(new[] { existing }, (await catalog.ReadPageAsync()).Rows);
        var retried = await catalog.RegisterBatchAsync([Wallet(1), Wallet(2), Wallet(3)]);
        Assert.Equal(existing, retried[2]); Assert.Equal(3, (await catalog.SummaryAsync()).Count);
    }

    [MySqlFact]
    public async Task CancellationAtMetadataUpdateRollsBackInsertedBatchAndAllowsRetry()
    {
        await using var fixture = await MySqlFixture.CreateAsync();
        var catalog = fixture.Catalog; await catalog.InitializeAsync();
        using var blocker = fixture.OpenNative(RelationalStoreRole.Catalog);
        using var transaction = blocker.BeginTransaction();
        using (var command = blocker.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT RegisteredCount FROM OwnWalletCatalogMetadata WHERE Singleton=1 FOR UPDATE";
            Assert.Equal(0, Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture));
        }
        OwnWalletRegistration[] registrations = [Wallet(1), Wallet(2)];
        using var cancellation = new CancellationTokenSource();
        var pending = catalog.RegisterBatchAsync(registrations, cancellation.Token);
        try
        {
            using var probe = fixture.OpenNative(RelationalStoreRole.Catalog);
            using var command = probe.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*) FROM performance_schema.data_lock_waits AS pending_wait
                JOIN performance_schema.data_locks AS requested_lock
                  ON requested_lock.ENGINE=pending_wait.ENGINE AND requested_lock.ENGINE_LOCK_ID=pending_wait.REQUESTING_ENGINE_LOCK_ID
                WHERE requested_lock.OBJECT_SCHEMA=DATABASE() AND requested_lock.OBJECT_NAME='OwnWalletCatalogMetadata'
                """;
            var timer = Stopwatch.StartNew();
            while (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
            {
                if (pending.IsCompleted) await pending;
                if (timer.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("The batch did not reach its metadata update.");
                await Task.Delay(20);
            }
            // The INSERT precedes this blocked metadata UPDATE. Other connections must still see neither rows nor count.
            Assert.Equal(0, (await fixture.Catalog.SummaryAsync()).Count);
            Assert.Empty((await fixture.Catalog.ReadPageAsync()).Rows);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            cancellation.Cancel(); transaction.Rollback();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
        }
        Assert.Equal(0, (await catalog.SummaryAsync()).Count);
        Assert.Empty((await catalog.ReadPageAsync()).Rows);
        Assert.Equal(2, (await catalog.RegisterBatchAsync(registrations)).Count);
        Assert.Equal(2, (await catalog.SummaryAsync()).Count);
    }
}
