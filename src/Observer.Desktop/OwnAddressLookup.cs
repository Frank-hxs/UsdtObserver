using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Desktop;

// Search public addresses only. Old installations may contain directory entries from before routing was enabled.
internal sealed class OwnAddressLookup(OwnWalletCatalogStore catalog, WalletShardRegistration? registration)
{
    internal static string Normalize(string input)
    {
        var address = input.Trim();
        if (address.Length == 42 && address.StartsWith("41", StringComparison.Ordinal)) address = TronAddress.FromHex(address);
        _ = TronAddress.ToHex(address);
        return address;
    }

    internal async Task<(string Message, int? GeneratedShard)> FindAsync(string address, CancellationToken token)
    {
        if (registration == null)
        {
            if (StorageRegistry.IsMySql(catalog.DatabasePath)) throw new InvalidOperationException("地址分库配置尚未就绪");
            var entry = await catalog.FindAsync(Chain.Tron, address, token).ConfigureAwait(false);
            return (entry?.Address == address ? "已找到 · 自有钱包地址目录" : "未在自有钱包地址目录中找到", null);
        }
        var shardCount = registration.Options.WalletShardCount;
        var routed = MySqlWalletShardSet.RouteAddress(address, shardCount);
        async Task<bool> InCatalog(int index)
        {
            if (!StorageRegistry.TryGet(MySqlWalletLayout.GetLogicalPath(registration.CatalogPath, index), out var target) || target.Role != RelationalStoreRole.Catalog)
                throw new InvalidOperationException("地址目录分库尚未连接");
            return await ContainsAsync(target, target.DatabaseName, address, main: false, token).ConfigureAwait(false);
        }
        if (await InCatalog(routed).ConfigureAwait(false)) return ($"已找到 · 软件生成的钱包 · 分库 {routed}", routed);
        if (!StorageRegistry.TryGet(registration.VaultPath, out var vault))
            throw new InvalidOperationException("主钱包库尚未连接");
        if (await ContainsAsync(vault, MySqlWalletLayout.GetMainWalletDatabase(registration.Options), address, main: true, token).ConfigureAwait(false))
            return ("已找到 · 已导入的主钱包", null);
        for (var i = 0; i < shardCount; i++)
            if (i != routed && await InCatalog(i).ConfigureAwait(false)) return ($"已找到 · 软件生成的钱包 · 分库 {i}", i);
        // 分片零保留旧记录：分片启用前生成的地址仍在基础目录库，最后再查一次（密钥由基础钱包库兜底读取）。
        if (StorageRegistry.TryGet(registration.CatalogPath, out var baseCatalog) && baseCatalog.Role == RelationalStoreRole.Catalog &&
            await ContainsAsync(baseCatalog, baseCatalog.DatabaseName, address, main: false, token).ConfigureAwait(false))
            return ("已找到 · 软件生成的钱包（旧版目录）", null);
        return ("未在自有地址目录或导入的主钱包中找到", null);
    }

    private static async Task<bool> ContainsAsync(MySqlTarget target, string database, string address, bool main, CancellationToken token)
    {
        var options = new MySqlConnectionStringBuilder(target.ConnectionString) { Database = database };
        await using var db = new MySqlConnection(options.ConnectionString);
        try { await db.OpenAsync(token).ConfigureAwait(false); }
        catch (MySqlException e) when (main && e.Number == 1049) { return false; } // Created on the first import.
        using var cmd = db.CreateCommand();
        cmd.CommandText = main ? "SELECT Address FROM MainWallets WHERE Chain=2 AND Address=@address LIMIT 1"
                               : "SELECT Address FROM OwnWallets WHERE Chain=2 AND Address=@address LIMIT 1";
        cmd.Parameters.AddWithValue("@address", address);
        return await cmd.ExecuteScalarAsync(token).ConfigureAwait(false) is string stored && stored == address;
    }
}
