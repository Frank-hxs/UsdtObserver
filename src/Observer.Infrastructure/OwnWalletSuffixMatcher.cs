using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>
/// 分片目录的后缀匹配入口：先按预算回填各分片的后缀索引（幂等、可中断、生成器已写入的零成本跳过），
/// 再并行在各分片做最长后缀二分查找，最后按「后缀最长、注册最早、地址字典序」确定性合并，
/// 并从目录唯一索引点查补齐密钥引用。索引不可用时抛出存储异常，由调用方决定是否回退全量扫描。
/// </summary>
public sealed class OwnWalletSuffixMatcher
{
    /// <summary>每次查询前为每个分片回填的行数预算：小目录一次补全，大目录（百万级）一到两轮补齐；生成器实时写入已覆盖增量。</summary>
    private const int CatchUpRowsPerShard = 100_000;
    /// <summary>回填检查节流：连续匹配之间最多每 30 秒核对一次目录增量（生成器已实时写索引，回填只负责历史数据与补缺）。</summary>
    private static readonly TimeSpan CatchUpInterval = TimeSpan.FromSeconds(30);
    private readonly MySqlWalletShardSet _shards;
    private DateTimeOffset _nextCatchUp;

    public OwnWalletSuffixMatcher(MySqlWalletShardSet shards) => _shards = shards;

    public async Task<DisbursementCandidate?> SearchBestMatchAsync(string referenceAddress, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(referenceAddress)) return null;
        var shards = _shards.Shards;
        if (DateTimeOffset.UtcNow >= _nextCatchUp)
        {
            _nextCatchUp = DateTimeOffset.UtcNow + CatchUpInterval;
            await RunBoundedAsync(shards, 2, (shard, ct) =>
                shard.SuffixIndex.CatchUpAsync(shard.Catalog, CatchUpRowsPerShard, ct), token).ConfigureAwait(false);
        }

        var matches = new (int Index, OwnWalletSuffixMatch Match)?[shards.Count];
        await RunBoundedAsync(shards, 4, async (shard, ct) =>
        {
            var match = await shard.SuffixIndex.SearchAsync(referenceAddress, ct).ConfigureAwait(false);
            if (match != null) matches[shard.Index] = (shard.Index, match);
        }, token).ConfigureAwait(false);

        (int Index, OwnWalletSuffixMatch Match)? best = null;
        foreach (var found in matches)
        {
            if (found is not { } candidate) continue;
            if (best is not { } current || Better(candidate.Match, current.Match)) best = candidate;
        }
        if (best is not { } winner) return null;
        var entry = await shards[winner.Index].Catalog.FindIndexedAsync(winner.Match.Address, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("匹配到的地址已不在目录中，请重新检查目录");
        return new DisbursementCandidate(entry.Id, entry.Address, entry.KeyReference, winner.Match.Suffix, entry.RegisteredUtc);
    }

    /// <summary>维护/测试入口：为每个分片回填至多 maxRowsPerShard 行，返回全部分片合计索引的行数。</summary>
    public async Task<long> CatchUpAsync(int maxRowsPerShard, CancellationToken token = default)
    {
        if (maxRowsPerShard < 1) throw new ArgumentOutOfRangeException(nameof(maxRowsPerShard));
        long total = 0;
        await RunBoundedAsync(_shards.Shards, 2, async (shard, ct) =>
        {
            var indexed = await shard.SuffixIndex.CatchUpAsync(shard.Catalog, maxRowsPerShard, ct).ConfigureAwait(false);
            Interlocked.Add(ref total, indexed);
        }, token).ConfigureAwait(false);
        return total;
    }

    /// <summary>全部分片合计的 (已索引行数, 目录登记总数)，供维护界面显示回填进度。</summary>
    public async Task<(long Indexed, long Registered)> IndexProgressAsync(CancellationToken token = default)
    {
        long indexed = 0, registered = 0;
        await RunBoundedAsync(_shards.Shards, 2, async (shard, ct) =>
        {
            Interlocked.Add(ref indexed, await shard.SuffixIndex.CountAsync(ct).ConfigureAwait(false));
            Interlocked.Add(ref registered, (await shard.Catalog.SummaryAsync(ct).ConfigureAwait(false)).Count);
        }, token).ConfigureAwait(false);
        return (indexed, registered);
    }

    internal static bool Better(OwnWalletSuffixMatch candidate, OwnWalletSuffixMatch current) =>
        candidate.Suffix > current.Suffix ||
        (candidate.Suffix == current.Suffix && (candidate.RegisteredUtc < current.RegisteredUtc ||
            (candidate.RegisteredUtc == current.RegisteredUtc &&
             string.CompareOrdinal(candidate.Address, current.Address) < 0)));

    /// <summary>有界并行的分片操作：任一失败即取消其余，与分片集只读路径保持一致。</summary>
    private static async Task RunBoundedAsync<T>(IReadOnlyList<T> items, int concurrency,
        Func<T, CancellationToken, Task> action, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var slots = new SemaphoreSlim(concurrency, concurrency);
        var tasks = items.Select(async item =>
        {
            await slots.WaitAsync(stop.Token).ConfigureAwait(false);
            try { await action(item, stop.Token).ConfigureAwait(false); }
            catch
            {
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally { slots.Release(); }
        }).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}
