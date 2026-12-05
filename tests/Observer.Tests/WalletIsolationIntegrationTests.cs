using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class WalletIsolationIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverWalletIsolationTests", Guid.NewGuid().ToString("N"));
    private readonly MonitorConfig _config = new("isolation", "isolation", Chain.Ethereum, "https://example.org",
        "0x" + new string('a', 40), "0x" + new string('b', 40), 6, 100);

    [Fact]
    public async Task CatalogWriterLockAndCancellationDoNotBlockMonitoringCommitOrChangeRunIntent()
    {
        var monitor = CreateMonitor();
        await monitor.SetAutoStartAsync(true);
        var catalog = new OwnWalletCatalogStore(Path.Combine(_root, "Wallets", "catalog.db"), monitor.DatabasePath);
        await catalog.InitializeAsync();
        await using var operation = new BackgroundOperation();
        using var blocker = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = catalog.DatabasePath, Pooling = false, Mode = SqliteOpenMode.ReadWrite }.ToString());
        blocker.Open();
        using var blockedTransaction = blocker.BeginTransaction();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await operation.StartAsync(async context =>
        {
            entered.SetResult();
            await catalog.RegisterAsync(new(Chain.Ethereum, "0x" + new string('c', 40), "own-wallet", "key-ref-1"), context.CancellationToken);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BackgroundOperationState.Running, operation.Snapshot.State);

        var transfer = new Transfer("isolation:tx:0", _config.Id, 100, "h100", "tx", 0, _config.Address,
            "0x" + new string('d', 40), "1000000", 1000);
        await monitor.CommitAsync(_config, new(100, "h100", "h99", 1000, [transfer]), default)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(100, monitor.Position(_config.Id).Height);
        Assert.Single(monitor.Recent());

        await operation.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BackgroundOperationState.Stopped, operation.Snapshot.State);
        blockedTransaction.Rollback();
        Assert.Equal(0, (await catalog.SummaryAsync()).Count);
        Assert.True(monitor.AutoStart);
        Assert.True(Assert.Single(monitor.Configs()).Enabled);
        monitor.ValidateIntegrity();
    }

    [Fact]
    public async Task IncompatibleCatalogFaultIsContainedWithoutChangingMonitoringData()
    {
        var monitor = CreateMonitor();
        await monitor.SetAutoStartAsync(true);
        var catalog = new OwnWalletCatalogStore(Path.Combine(_root, "Wallets", "catalog.db"), monitor.DatabasePath);
        await catalog.InitializeAsync();
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = catalog.DatabasePath, Pooling = false }.ToString()))
        {
            c.Open(); using var command = c.CreateCommand();
            command.CommandText = "PRAGMA user_version=999"; command.ExecuteNonQuery();
        }
        await using var operation = new BackgroundOperation();
        await operation.StartAsync(async context =>
        {
            var health = await catalog.CheckHealthAsync(context.CancellationToken);
            if (!health.IsHealthy) throw new InvalidDataException(health.Detail);
        });
        await operation.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(BackgroundOperationState.Faulted, operation.Snapshot.State);
        Assert.True(monitor.AutoStart);
        Assert.True(Assert.Single(monitor.Configs()).Enabled);
        Assert.Empty(monitor.Recent());
        monitor.ValidateIntegrity();
    }

    private ObserverStore CreateMonitor()
    {
        var store = new ObserverStore(Path.Combine(_root, "observer.db"));
        store.Initialize(); store.AddAsync(_config).GetAwaiter().GetResult(); return store;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        var testParent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ObserverWalletIsolationTests")) + Path.DirectorySeparatorChar;
        var directory = Path.GetFullPath(_root);
        if (!directory.StartsWith(testParent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid test cleanup path.");
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
