using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

/// <summary>后缀匹配索引：验证最长后缀二分查找、注册最早并列、4 位门槛、跨分片合并、回填检查点与幂等性。全部离线（本地 MySQL 分片夹具）。</summary>
public sealed class OwnWalletSuffixMatcherTests : IAsyncDisposable
{
    private readonly List<MySqlShardFixture> _fixtures = [];

    /// <summary>
    /// 构造一个 34 位地址串（仅用于索引语义测试，不需要通过校验码）。
    /// marker 使各地址互不相同；before 是后缀前一位，用于精确控制与查询地址的共同后缀长度
    /// （查询与行的 before 相同即多一位命中，不同即截断），消除随机前缀带来的偶发长匹配。
    /// </summary>
    private static string Craft(char marker, char before, string suffix) =>
        "T" + marker + new string(marker, 31 - suffix.Length) + before + suffix;

    /// <summary>生成一个真实 TRON 地址（用完即清零私钥）。</summary>
    private static string GenerateAddress()
    {
        using var wallet = TronWalletGenerator.Generate();
        return wallet.Address;
    }

    private static OwnWalletCatalogEntry Entry(long id, string address, long registered) =>
        new(id, Chain.Tron, address, "wallet:fixture", "plain:fixture/key/" + id, registered);

    private async Task<MySqlShardFixture> ArrangeAsync(int shards)
    {
        var fixture = await MySqlShardFixture.CreateAsync(shards);
        _fixtures.Add(fixture);
        return fixture;
    }

    [MySqlFact]
    public async Task StoreFindsLongestSuffixIndependentOfRegistration()
    {
        var fixture = await ArrangeAsync(4);
        var store = new MySqlWalletShardSet(fixture.VaultPath).Shards[0].SuffixIndex;
        var longest = Craft('1', 'x', "1234");
        var plainA = Craft('2', 'A', "1234");
        var plainB = Craft('3', 'A', "1234");
        await store.RegisterBatchAsync([
            Entry(1, longest, 500), Entry(2, plainA, 100), Entry(3, plainB, 200)]);

        var match = await store.SearchAsync(Craft('Q', 'x', "1234"));
        Assert.NotNull(match);
        Assert.Equal(5, match!.Suffix);
        Assert.Equal(longest, match.Address);
    }

    [MySqlFact]
    public async Task StoreTieBreaksByEarliestRegistration()
    {
        var fixture = await ArrangeAsync(4);
        var store = new MySqlWalletShardSet(fixture.VaultPath).Shards[0].SuffixIndex;
        var first = Craft('1', 'A', "5678");
        var second = Craft('2', 'A', "5678");
        var third = Craft('3', 'A', "5678");
        await store.RegisterBatchAsync([Entry(1, first, 300), Entry(2, second, 50), Entry(3, third, 200)]);

        var match = await store.SearchAsync(Craft('Q', 'B', "5678"));
        Assert.NotNull(match);
        Assert.Equal(4, match!.Suffix);
        Assert.Equal(second, match.Address);
    }

    [MySqlFact]
    public async Task StoreReturnsNullBelowFourCharacterThreshold()
    {
        var fixture = await ArrangeAsync(4);
        var store = new MySqlWalletShardSet(fixture.VaultPath).Shards[0].SuffixIndex;
        await store.RegisterBatchAsync([Entry(1, Craft('1', 'A', "123"), 100)]);

        Assert.Null(await store.SearchAsync(Craft('Q', 'B', "123")));
        Assert.Null(await store.SearchAsync(Craft('Q', 'B', "1234")));
        Assert.Null(await store.SearchAsync("短"));
    }

    [MySqlFact]
    public async Task StoreExcludesQueryItself()
    {
        var fixture = await ArrangeAsync(4);
        var store = new MySqlWalletShardSet(fixture.VaultPath).Shards[0].SuffixIndex;
        var own = Craft('1', 'A', "5678");
        await store.RegisterBatchAsync([Entry(1, own, 100)]);
        Assert.Null(await store.SearchAsync(own));
    }

    [MySqlFact]
    public async Task MatcherMergesAcrossShardsAndCompletesKeyReference()
    {
        var fixture = await ArrangeAsync(4);
        var longest = Craft('1', 'x', "1234");
        var earliest = Craft('2', 'A', "1234");
        var later = Craft('3', 'A', "1234");
        // 直接把目录行种入对应分片的目录库（测试夹具级播种），模拟「目录已有、索引待回填」的历史数据。
        await SeedCatalogAsync(fixture, 0, [(longest, "key:longest", 500)]);
        await SeedCatalogAsync(fixture, 1, [(earliest, "key:earliest", 100)]);
        await SeedCatalogAsync(fixture, 3, [(later, "key:later", 200)]);

        var matcher = new OwnWalletSuffixMatcher(new MySqlWalletShardSet(fixture.VaultPath));
        Assert.Equal(3, await matcher.CatchUpAsync(1000));
        var query = Craft('Q', 'x', "1234");
        var candidate = await matcher.SearchBestMatchAsync(query);
        Assert.NotNull(candidate);
        Assert.Equal(5, candidate!.Suffix);
        Assert.Equal(longest, candidate.Address);
        Assert.Equal("key:longest", candidate.KeyReference);

        // 最长后缀相同且分属不同分片时，注册最早者胜出。
        var query2 = Craft('R', 'B', "7890");
        await SeedCatalogAsync(fixture, 2, [(Craft('4', 'A', "7890"), "key:a", 300)]);
        var winner = Craft('5', 'A', "7890");
        await SeedCatalogAsync(fixture, 3, [(winner, "key:b", 25)]);
        await matcher.CatchUpAsync(1000);
        var candidate2 = await matcher.SearchBestMatchAsync(query2);
        Assert.NotNull(candidate2);
        Assert.Equal(4, candidate2!.Suffix);
        Assert.Equal(winner, candidate2.Address);
        Assert.Equal("key:b", candidate2.KeyReference);
    }

    [MySqlFact]
    public async Task CatchUpIndexesLegacyRowsAndIsIdempotent()
    {
        var fixture = await ArrangeAsync(4);
        var set = new MySqlWalletShardSet(fixture.VaultPath);
        var generated = Enumerable.Range(0, 40)
            .Select(_ => (Address: GenerateAddress(), Registered: 1_700_000_000_000L + _))
            .ToArray();
        foreach (var group in generated.GroupBy(wallet => MySqlWalletShardSet.RouteAddress(wallet.Address, 4)))
        {
            await set.Shards[group.Key].Catalog.RegisterBatchAsync(group.Select((wallet, index) =>
                new OwnWalletRegistration(Chain.Tron, wallet.Address, "vault:fixture", $"plain:fixture/key/{group.Key}-{index}")).ToArray());
        }
        var matcher = new OwnWalletSuffixMatcher(set);
        Assert.Equal(40, await matcher.CatchUpAsync(10_000));
        Assert.Equal(40, set.Shards.Sum(shard => shard.SuffixIndex.CountAsync().GetAwaiter().GetResult()));
        var (indexed, registered) = await matcher.IndexProgressAsync();
        Assert.Equal(40, indexed);
        Assert.Equal(40, registered);
        // 幂等：再跑一遍不新增不报错；查询自有地址按旧语义视为无匹配（完全相同不算后缀命中）。
        Assert.Equal(0, await matcher.CatchUpAsync(10_000));
        Assert.Equal(40, set.Shards.Sum(shard => shard.SuffixIndex.CountAsync().GetAwaiter().GetResult()));
        foreach (var wallet in generated.Take(3)) Assert.Null(await matcher.SearchBestMatchAsync(wallet.Address));
    }

    [MySqlFact]
    public async Task CatchUpRespectsBudgetAndResumesFromCheckpoint()
    {
        var fixture = await ArrangeAsync(4);
        var set = new MySqlWalletShardSet(fixture.VaultPath);
        var generated = Enumerable.Range(0, 25).Select(_ => GenerateAddress()).ToArray();
        foreach (var group in generated.GroupBy(address => MySqlWalletShardSet.RouteAddress(address, 4)))
        {
            await set.Shards[group.Key].Catalog.RegisterBatchAsync(group.Select((address, index) =>
                new OwnWalletRegistration(Chain.Tron, address, "vault:fixture", $"plain:fixture/key/{group.Key}-{index}")).ToArray());
        }
        var matcher = new OwnWalletSuffixMatcher(set);
        long total = 0;
        for (var round = 0; round < 10 && total < 25; round++) total += await matcher.CatchUpAsync(5);
        Assert.Equal(25, total);
        Assert.Equal(25, set.Shards.Sum(shard => shard.SuffixIndex.CountAsync().GetAwaiter().GetResult()));
    }

    private static async Task SeedCatalogAsync(MySqlShardFixture fixture, int shard, IReadOnlyList<(string Address, string Key, long Registered)> rows)
    {
        await using var db = fixture.OpenNative(RelationalStoreRole.Catalog, shard);
        using var cmd = db.CreateCommand();
        foreach (var (address, key, registered) in rows)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = "INSERT INTO OwnWallets(Chain,Address,WalletId,KeyReference,RegisteredUtc) VALUES(2,@address,'wallet:fixture',@key,@registered)";
            cmd.Parameters.AddWithValue("@address", address);
            cmd.Parameters.AddWithValue("@key", key);
            cmd.Parameters.AddWithValue("@registered", registered);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var fixture in _fixtures)
        {
            // 后缀索引库由存储对象惰性创建，不在夹具的托管清单里，这里显式清理。
            try
            {
                await using var server = fixture.CreateConnection("");
                await server.OpenAsync();
                for (var index = 0; index < fixture.Options.WalletShardCount; index++)
                {
                    using var drop = server.CreateCommand();
                    drop.CommandText = "DROP DATABASE IF EXISTS " + MySqlSchema.Quote(MySqlWalletLayout.GetSuffixIndexDatabase(fixture.Options, index));
                    await drop.ExecuteNonQueryAsync();
                }
            }
            catch (MySqlException) { }
            await fixture.DisposeAsync();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}

