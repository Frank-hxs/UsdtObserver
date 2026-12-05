using System.Security.Cryptography;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

/// <summary>匹配地址私钥的跨分片读取：地址按其哈希路由到非零分片时，旧实现只查分片零会漏读。</summary>
public sealed class ShardedPlainKeyLookupTests : IAsyncDisposable
{
    private readonly List<MySqlShardFixture> _fixtures = [];

    [MySqlFact]
    public async Task FindsKeyInRoutedShardWhenAddressHashesOutsideShardZero()
    {
        var fixture = await MySqlShardFixture.CreateAsync(4);
        _fixtures.Add(fixture);
        var set = new MySqlWalletShardSet(fixture.VaultPath);
        Assert.Equal(4, set.Shards.Count);

        // 生成一把路由到非零分片的私钥。
        byte[] key;
        string address;
        int routed;
        do
        {
            key = RandomNumberGenerator.GetBytes(32);
            address = TronWalletGenerator.DeriveAddress(key);
            routed = MySqlWalletShardSet.RouteAddress(address, 4);
        } while (routed == 0);

        // 只把密钥写入路由分片（与钱包生成的实际落库方式一致）。
        var saved = await set.Shards[routed].Wallet.SaveBatchAsync([new WalletVaultKey(address, key)]);
        Assert.Single(saved);

        // 修复后的跨分片读取必须命中。
        var found = await MySqlPlainWalletStore.ReadPrivateKeyByAddressAcrossShardsAsync(fixture.VaultPath, address);
        Assert.NotNull(found);
        Assert.Equal(key, found);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(found);

        // 证明旧实现的漏读：单看基础路径（分片零）找不到这把密钥。
        var baseOnly = await new MySqlPlainWalletStore(fixture.VaultPath).ReadPrivateKeyByAddressAsync(address);
        Assert.Null(baseOnly);
    }

    [MySqlFact]
    public async Task FallsBackToShardZeroForLegacyWallet()
    {
        var fixture = await MySqlShardFixture.CreateAsync(4);
        _fixtures.Add(fixture);
        var set = new MySqlWalletShardSet(fixture.VaultPath);

        // 旧钱包保存在分片零，但地址哈希路由可能指向其它分片。
        byte[] key;
        string address;
        do
        {
            key = RandomNumberGenerator.GetBytes(32);
            address = TronWalletGenerator.DeriveAddress(key);
        } while (MySqlWalletShardSet.RouteAddress(address, 4) == 0);
        await set.Shards[0].Wallet.SaveBatchAsync([new WalletVaultKey(address, key)]);

        // 路由分片未命中，回退扫描分片零时必须找到。
        var found = await MySqlPlainWalletStore.ReadPrivateKeyByAddressAcrossShardsAsync(fixture.VaultPath, address);
        Assert.NotNull(found);
        Assert.Equal(key, found);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(found);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var fixture in _fixtures) await fixture.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
