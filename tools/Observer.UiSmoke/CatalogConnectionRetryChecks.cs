using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MySqlConnector;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.UiSmoke;

internal static class CatalogConnectionRetryChecks
{
    internal static async Task VerifyAsync(string monitorPath, MySqlTarget healthyCatalog)
    {
        var path = Path.Combine(Path.GetDirectoryName(monitorPath)!, $"retry-{Guid.NewGuid():N}.db");
        // Reserve a loopback port without listening. No existing MySQL instance can receive the failing probe.
        using var unavailable = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unavailable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var offline = new MySqlConnectionStringBuilder
        {
            Server = "127.0.0.1", Port = (uint)((IPEndPoint)unavailable.LocalEndPoint!).Port,
            UserID = "catalog_fixture", ConnectionTimeout = 1, Pooling = false
        };
        StorageRegistry.Register(path, new MySqlTarget(RelationalStoreRole.Catalog, healthyCatalog.DatabaseName, offline.ConnectionString));
        var catalog = new OwnWalletCatalogViewModel(new OwnWalletCatalogStore(path, monitorPath));
        try
        {
            var panel = new OwnWalletCatalogPanel { DataContext = catalog };
            var retry = (Button)panel.FindName("RetryCatalogConnectionButton");
            var check = (Button)panel.FindName("CheckCatalogButton");
            var startup = catalog.InitializeStorageAsync();
            if (!ReferenceEquals(startup, catalog.InitializeStorageAsync()) || catalog.CanRetryConnection)
                throw new InvalidDataException("A second connection check started during the startup check.");
            await startup.WaitAsync(TimeSpan.FromSeconds(8));
            await panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.DataBind);
            if (retry.Visibility != Visibility.Visible || !retry.IsEnabled || check.IsEnabled || !catalog.Status.Contains("重试连接"))
                throw new InvalidDataException("The catalog page does not offer a retry after the connection failure.");

            StorageRegistry.Register(path, healthyCatalog);
            retry.Command.Execute(null);
            if (!catalog.IsBusy) throw new InvalidDataException("Clicking retry did not start a connection check.");
            await catalog.InitializeStorageAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await panel.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.DataBind);
            if (retry.Visibility != Visibility.Collapsed || !check.IsEnabled || !catalog.HasDirectory || catalog.IsBusy)
                throw new InvalidDataException("The existing catalog page did not recover when MySQL came back.");

            var closing = new OwnWalletCatalogViewModel(new OwnWalletCatalogStore(path, monitorPath));
            var pending = closing.InitializeStorageAsync();
            await closing.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(3));
            if (!pending.IsCompleted || closing.HasDirectory || closing.CanRetryConnection || closing.IsBusy)
                throw new InvalidDataException("Closing the page left a connection check active or published a late result.");
        }
        finally
        {
            await catalog.ShutdownAsync();
            StorageRegistry.Remove(path);
        }
    }
}
