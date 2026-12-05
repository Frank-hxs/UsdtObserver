using System.Data.Common;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

public static class StorageBackend
{
    public static bool HasData(string logicalPath)
    {
        if (!StorageRegistry.TryGet(logicalPath, out var target)) return File.Exists(logicalPath);
        using var c = RelationalConnection.Open(logicalPath, new SqliteConnectionStringBuilder { DataSource = logicalPath }.ToString());
        using var cmd = c.CreateCommand();
        cmd.CommandText = DataPresenceQuery(target.Role);
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    public static async Task<bool> HasDataAsync(string logicalPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!StorageRegistry.TryGet(logicalPath, out var target)) return File.Exists(logicalPath);
        var options = new MySqlConnectionStringBuilder(target.ConnectionString) { Database = target.DatabaseName };
        await using var connection = new MySqlConnection(options.ConnectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = DataPresenceQuery(target.Role);
        var count = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        return Convert.ToInt64(count, System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    private static string DataPresenceQuery(RelationalStoreRole role) => role switch
    {
        RelationalStoreRole.Monitor => "SELECT COUNT(*) FROM Settings",
        RelationalStoreRole.Catalog => "SELECT COUNT(*) FROM OwnWalletCatalogMetadata WHERE Singleton=1",
        RelationalStoreRole.Vault => "SELECT COUNT(*) FROM VaultHeader WHERE Singleton=1",
        RelationalStoreRole.PlainVault => "SELECT COUNT(*) FROM PlainWalletState WHERE Singleton=1",
        _ => throw new InvalidOperationException("Unknown storage role.")
    };

    public static string Location(string logicalPath) => StorageRegistry.TryGet(logicalPath, out var target)
        ? $"MySQL / {target.DatabaseName}" : logicalPath;

    internal static IDisposable AcquireVaultLease(string logicalPath)
    {
        var connection = RelationalConnection.Open(logicalPath, new SqliteConnectionStringBuilder { DataSource = logicalPath }.ToString());
        try
        {
            var name = "observer:vault:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(connection.Database)))[..40];
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT GET_LOCK($name,0)"; command.Parameters.AddWithValue("$name", name);
            if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 1)
                throw new InvalidOperationException("钱包库已有解锁任务，请先停止该任务");
            return new VaultLease(connection, name);
        }
        catch { connection.Dispose(); throw; }
    }

    internal interface IVerifiedLease { void VerifyHeld(); }

    private sealed class VaultLease(DbConnection connection, string name) : IDisposable, IVerifiedLease
    {
        private bool _disposed;
        public void VerifyHeld()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT IS_USED_LOCK($name)=CONNECTION_ID()";
            command.Parameters.AddWithValue("$name", name);
            if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 1)
                throw new InvalidOperationException("钱包库服务器租约已失效，生成已停止");
        }
        public void Dispose()
        {
            if (_disposed) return; _disposed = true;
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT RELEASE_LOCK($name)"; command.Parameters.AddWithValue("$name", name); command.ExecuteScalar();
            }
            catch (DbException) { }
            finally { connection.Dispose(); }
        }
    }
}
