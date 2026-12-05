using System.Globalization;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>一条后缀索引匹配结果：目录 Id 不落索引，密钥引用由调用方按地址从目录点查补齐。</summary>
public sealed record OwnWalletSuffixMatch(string Address, int Suffix, long RegisteredUtc);

/// <summary>
/// 每个钱包分片一个的后缀匹配索引库（派生数据，可随时从地址目录重建）：
/// OwnWalletSuffix 以「地址反转串」为主键前缀排序，把「与查询地址末尾连续相同的最长后缀」
/// 变成反转串前缀范围查询，配合对后缀长度的二分查找，任何数据量下都只需约 6 次索引探测，
/// 与目录行数无关（百亿级同样成立）。
/// OwnWalletSuffixState 保存回填检查点（目录 Id 单调递增），任何中断都可幂等续跑；
/// 目录标识变化时检查点自动归零重建。
/// </summary>
public sealed class OwnWalletSuffixIndexStore
{
    /// <summary>TRON 主网地址固定 34 位；最长有意义后缀为 33（完全相同视为无匹配，与旧扫描语义一致）。</summary>
    public const int AddressLength = 34;
    public const int MinimumSuffix = 4;
    private const int PageSize = 100;
    private static readonly string MaximumTail = new('z', AddressLength);
    private readonly string _connection;
    private readonly string _database;
    private readonly bool _nameConflict;
    private readonly SemaphoreSlim _setup = new(1, 1);
    private readonly SemaphoreSlim _catchUp = new(1, 1);
    private volatile bool _ready;
    public string DatabaseName => _database;

    public OwnWalletSuffixIndexStore(WalletShardRegistration registration, int shardIndex)
    {
        _database = MySqlWalletLayout.GetSuffixIndexDatabase(registration.Options, shardIndex);
        var logical = MySqlWalletLayout.GetLogicalPath(registration.VaultPath, shardIndex);
        if (!StorageRegistry.TryGet(logical, out var target) || target.Role != RelationalStoreRole.PlainVault)
            throw new InvalidDataException("后缀索引需要已配置的钱包分片");
        _nameConflict = MySqlWalletLayout.EnumerateTargets(registration.Options)
            .Any(candidate => string.Equals(candidate.Database, _database, StringComparison.OrdinalIgnoreCase));
        _connection = new MySqlConnectionStringBuilder(target.ConnectionString)
        {
            Database = _database, Pooling = false, DefaultCommandTimeout = 15, ConnectionTimeout = 5
        }.ConnectionString;
    }

    internal static string Reverse(string address)
    {
        var chars = address.ToCharArray();
        Array.Reverse(chars);
        return new string(chars);
    }

    private async Task<MySqlConnection> OpenAsync(CancellationToken token)
    {
        if (_nameConflict) throw new InvalidDataException("后缀索引库与已有数据库重名：" + _database);
        if (!_ready)
        {
            await _setup.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!_ready)
                {
                    await InitializeAsync(token).ConfigureAwait(false);
                    _ready = true;
                }
            }
            finally { _setup.Release(); }
        }
        var connection = new MySqlConnection(_connection);
        try { await connection.OpenAsync(token).ConfigureAwait(false); return connection; }
        catch { await connection.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>惰性建库：新库一次建好（受管结构），此后每次打开只做身份校验。</summary>
    private async Task InitializeAsync(CancellationToken token)
    {
        using var db = new MySqlConnection(_connection);
        try { await db.OpenAsync(token).ConfigureAwait(false); }
        catch (MySqlException ex) when (ex.Number == 1049)
        {
            using var server = new MySqlConnection(new MySqlConnectionStringBuilder(_connection) { Database = "" }.ConnectionString);
            await server.OpenAsync(token).ConfigureAwait(false);
            using var create = server.CreateCommand();
            create.CommandText = "CREATE DATABASE IF NOT EXISTS " + MySqlSchema.Quote(_database) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
            await create.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            await db.OpenAsync(token).ConfigureAwait(false);
        }
        MySqlSchema.Initialize(db, RelationalStoreRole.SuffixIndex, token);
        using var state = db.CreateCommand();
        state.CommandText = "INSERT INTO OwnWalletSuffixState(Singleton,LastOwnWalletId,CatalogId) VALUES(1,0,'') ON DUPLICATE KEY UPDATE Singleton=Singleton";
        await state.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    /// <summary>幂等写入一批目录登记结果（只索引 TRON）。生成器与回填可并发调用，冲突行忽略。</summary>
    public async Task RegisterBatchAsync(IReadOnlyList<OwnWalletCatalogEntry> entries, CancellationToken token = default)
    {
        if (entries.Count is < 1 or > OwnWalletCatalogStore.MaximumRegistrationBatchSize)
            throw new ArgumentOutOfRangeException(nameof(entries));
        var tron = entries.Where(entry => entry.Chain == Chain.Tron).ToArray();
        if (tron.Length == 0) return;
        await using var db = await OpenAsync(token).ConfigureAwait(false);
        using var tx = await db.BeginTransactionAsync(token).ConfigureAwait(false);
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        AppendInsert(cmd, tron);
        cmd.CommandText = "INSERT INTO OwnWalletSuffix(Chain,ReversedAddress,Address,RegisteredUtc) VALUES "
            + string.Join(',', tron.Select((_, index) => $"(@chain{index},@rev{index},@addr{index},@utc{index})"))
            + " ON DUPLICATE KEY UPDATE Chain=Chain";
        await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    /// 从目录回填至多 maxRows 行（检查点按目录 Id 单调推进，可中断、可并发安全重入）。
    /// 返回本次实际索引的行数；目录标识与检查点记录不一致时从零重建。
    /// </summary>
    public async Task<long> CatchUpAsync(OwnWalletCatalogStore catalog, int maxRows, CancellationToken token = default)
    {
        if (maxRows < 1) throw new ArgumentOutOfRangeException(nameof(maxRows));
        await _catchUp.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var catalogId = (await catalog.SummaryAsync(token).ConfigureAwait(false)).CatalogId;
            await using var db = await OpenAsync(token).ConfigureAwait(false);
            long after;
            using (var read = db.CreateCommand())
            {
                read.CommandText = "SELECT LastOwnWalletId,CatalogId FROM OwnWalletSuffixState WHERE Singleton=1";
                await using var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (!await reader.ReadAsync(token).ConfigureAwait(false)) throw new InvalidDataException("后缀索引状态缺失");
                after = reader.GetInt64(0);
                if (reader.GetString(1) != catalogId) after = 0;
            }
            long indexed = 0;
            while (indexed < maxRows)
            {
                token.ThrowIfCancellationRequested();
                var page = await catalog.ReadPageAsync(after, PageSize, token).ConfigureAwait(false);
                if (page.Rows.Count == 0) break;
                var batch = new List<OwnWalletCatalogEntry>();
                var checkpoint = after;
                foreach (var row in page.Rows)
                {
                    if (row.Chain == Chain.Tron && indexed < maxRows) { batch.Add(row); indexed++; }
                    else if (row.Chain == Chain.Tron) break; // 预算用完：停在这一行之前，下轮从检查点续跑
                    checkpoint = row.Id;
                }
                if (batch.Count > 0)
                {
                    using var tx = await db.BeginTransactionAsync(token).ConfigureAwait(false);
                    using var cmd = db.CreateCommand(); cmd.Transaction = tx;
                    AppendInsert(cmd, batch);
                    cmd.CommandText = "INSERT INTO OwnWalletSuffix(Chain,ReversedAddress,Address,RegisteredUtc) VALUES "
                        + string.Join(',', batch.Select((_, index) => $"(@chain{index},@rev{index},@addr{index},@utc{index})"))
                        + " ON DUPLICATE KEY UPDATE Chain=Chain";
                    await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                    cmd.Parameters.Clear();
                    cmd.CommandText = "UPDATE OwnWalletSuffixState SET LastOwnWalletId=@last,CatalogId=@catalog WHERE Singleton=1";
                    cmd.Parameters.AddWithValue("@last", checkpoint);
                    cmd.Parameters.AddWithValue("@catalog", catalogId);
                    if (await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw new InvalidDataException("后缀索引状态缺失");
                    await tx.CommitAsync(token).ConfigureAwait(false);
                    after = checkpoint;
                }
                else if (checkpoint > after)
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "UPDATE OwnWalletSuffixState SET LastOwnWalletId=@last,CatalogId=@catalog WHERE Singleton=1";
                    cmd.Parameters.AddWithValue("@last", checkpoint);
                    cmd.Parameters.AddWithValue("@catalog", catalogId);
                    if (await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) throw new InvalidDataException("后缀索引状态缺失");
                    after = checkpoint;
                }
                if (indexed >= maxRows || page.NextCursor == null) break;
            }
            return indexed;
        }
        finally { _catchUp.Release(); }
    }

    /// <summary>
    /// 最长后缀二分查找：对后缀长度 L 的「存在性」单调递减（更短后缀必然存在），
    /// 因此约 log2(30) ≈ 5 次索引范围探测即可定位最长后缀，再取该组中注册最早的地址。
    /// 与查询完全相同的地址视为无匹配（与旧扫描语义一致）。
    /// </summary>
    public async Task<OwnWalletSuffixMatch?> SearchAsync(string referenceAddress, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(referenceAddress)) return null;
        var query = referenceAddress.Trim();
        var length = query.Length;
        // 与查询等长的地址不视为命中（全等排除）；比查询长的查询串允许整条地址作为后缀命中。
        var maxLength = length <= AddressLength ? length - 1 : AddressLength;
        if (length < MinimumSuffix + 1 || maxLength < MinimumSuffix) return null;
        var reversed = Reverse(query);
        await using var db = await OpenAsync(token).ConfigureAwait(false);
        if (!await ExistsAsync(db, reversed, MinimumSuffix, query, token).ConfigureAwait(false)) return null;
        var low = MinimumSuffix;
        var high = maxLength;
        var best = MinimumSuffix;
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            if (await ExistsAsync(db, reversed, mid, query, token).ConfigureAwait(false))
            {
                best = mid;
                low = mid + 1;
            }
            else high = mid - 1;
        }
        var prefix = reversed[..best];
        var (lower, upper) = Range(prefix, best);
        using var cmd = db.CreateCommand();
        // 前缀组内取注册最早：范围扫描 + 组内排序。组大小即同后缀地址数（随机生成下百级以内），
        // 排序开销与组大小相关而与总行数无关；存在性探测仍保持与行数无关。
        cmd.CommandText = best == AddressLength
            ? """
              SELECT Address,RegisteredUtc FROM OwnWalletSuffix
              WHERE Chain=2 AND ReversedAddress=@lo AND Address<>@q
              ORDER BY RegisteredUtc,Address LIMIT 1
              """
            : """
              SELECT Address,RegisteredUtc FROM OwnWalletSuffix
              WHERE Chain=2 AND ReversedAddress>=@lo AND ReversedAddress<@hi AND Address<>@q
              ORDER BY RegisteredUtc,Address LIMIT 1
              """;
        cmd.Parameters.AddWithValue("@lo", lower);
        cmd.Parameters.AddWithValue("@hi", upper);
        cmd.Parameters.AddWithValue("@q", query);
        await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await reader.ReadAsync(token).ConfigureAwait(false)
            ? new OwnWalletSuffixMatch(reader.GetString(0), best, reader.GetInt64(1))
            : null;
    }

    /// <summary>诊断用行数（测试与维护）。</summary>
    public async Task<long> CountAsync(CancellationToken token = default)
    {
        await using var db = await OpenAsync(token).ConfigureAwait(false);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM OwnWalletSuffix";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static async Task<bool> ExistsAsync(MySqlConnection db, string reversedQuery, int suffix, string query, CancellationToken token)
    {
        var prefix = reversedQuery[..suffix];
        var (lower, upper) = Range(prefix, suffix);
        using var cmd = db.CreateCommand();
        cmd.CommandText = suffix == AddressLength
            ? """
              SELECT 1 FROM OwnWalletSuffix
              WHERE Chain=2 AND ReversedAddress=@lo AND Address<>@q LIMIT 1
              """
            : """
              SELECT 1 FROM OwnWalletSuffix
              WHERE Chain=2 AND ReversedAddress>=@lo AND ReversedAddress<@hi AND Address<>@q LIMIT 1
              """;
        cmd.Parameters.AddWithValue("@lo", lower);
        cmd.Parameters.AddWithValue("@hi", upper);
        cmd.Parameters.AddWithValue("@q", query);
        return await cmd.ExecuteScalarAsync(token).ConfigureAwait(false) != null;
    }

    /// <summary>长度为 suffix 的反转前缀对应 [prefix, prefix+'z'*(34-suffix))，开区间上界恰好覆盖所有同后缀地址。</summary>
    private static (string Lower, string Upper) Range(string prefix, int suffix) =>
        (prefix, prefix + MaximumTail[..(AddressLength - suffix)]);

    private static void AppendInsert(MySqlCommand cmd, IReadOnlyList<OwnWalletCatalogEntry> entries)
    {
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            cmd.Parameters.AddWithValue($"@chain{index}", (int)entry.Chain);
            cmd.Parameters.AddWithValue($"@rev{index}", Reverse(entry.Address));
            cmd.Parameters.AddWithValue($"@addr{index}", entry.Address);
            cmd.Parameters.AddWithValue($"@utc{index}", entry.RegisteredUtc);
        }
    }
}
