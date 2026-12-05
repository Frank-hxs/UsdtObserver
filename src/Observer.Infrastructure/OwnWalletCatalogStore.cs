using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>An independent public-wallet catalog. It never opens ObserverStore or stores signing material.</summary>
public sealed class OwnWalletCatalogStore
{
    public const int MaximumRegistrationBatchSize = 100;
    private const int ApplicationId = 0x4F574341;
    private const int SchemaVersion = 2;
    private const string WalletSchema = "CREATE TABLE OwnWallets(Id INTEGER PRIMARY KEY AUTOINCREMENT, Chain INTEGER NOT NULL CHECK(Chain IN(0,1,2)), Address TEXT NOT NULL, WalletId TEXT NOT NULL, KeyReference TEXT NOT NULL, RegisteredUtc INTEGER NOT NULL CHECK(RegisteredUtc>0), UNIQUE(Chain,Address))";
    private const string Version1MetadataSchema = "CREATE TABLE OwnWalletCatalogMetadata(Singleton INTEGER PRIMARY KEY CHECK(Singleton=1), RegisteredCount INTEGER NOT NULL CHECK(RegisteredCount>=0), LastRegisteredUtc INTEGER NOT NULL CHECK(LastRegisteredUtc>=0))";
    private const string MetadataSchema = "CREATE TABLE OwnWalletCatalogMetadata(Singleton INTEGER PRIMARY KEY CHECK(Singleton=1), RegisteredCount INTEGER NOT NULL CHECK(RegisteredCount>=0), LastRegisteredUtc INTEGER NOT NULL CHECK(LastRegisteredUtc>=0), CatalogId TEXT NOT NULL)";
    private static readonly Regex Identifier = new("^[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex RawKey = new("^(?:0x)?[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly string _monitoringPath;
    public string DatabasePath { get; }

    public OwnWalletCatalogStore(string catalogPath, string monitoringDatabasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(monitoringDatabasePath);
        DatabasePath = Path.GetFullPath(catalogPath);
        _monitoringPath = Path.GetFullPath(monitoringDatabasePath);
        if (new[] { _monitoringPath, _monitoringPath + "-wal", _monitoringPath + "-shm", _monitoringPath + "-journal" }
            .Any(path => string.Equals(DatabasePath, path, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("钱包目录必须使用独立文件，不能使用监控数据库", nameof(catalogPath));
    }

    /// <summary>The only read/setup operation that may create the catalog. Existing unmanaged files are rejected unchanged.</summary>
    public async Task InitializeAsync(CancellationToken token = default)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (StorageRegistry.IsMySql(DatabasePath))
            {
                await Task.Run(() =>
                {
                    using var c = OpenConnection(SqliteOpenMode.ReadWrite);
                    MySqlSchema.Initialize((MySqlConnector.MySqlConnection)RelationalConnection.Unwrap(c), RelationalStoreRole.Catalog, token);
                    using var budget = new QueryBudget(c, token);
                    using var tx = c.BeginTransaction();
                    using var cmd = c.CreateCommand(); cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO OwnWalletCatalogMetadata(Singleton,RegisteredCount,LastRegisteredUtc,CatalogId) VALUES(1,0,0,$catalog) ON CONFLICT(Singleton) DO NOTHING";
                    cmd.Parameters.AddWithValue("$catalog", Guid.NewGuid().ToString("N"));
                    cmd.ExecuteNonQuery(); token.ThrowIfCancellationRequested(); tx.Commit();
                }, token).ConfigureAwait(false);
                return;
            }
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(DatabasePath))
                {
                    InitializeExisting(token);
                    return;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
                var stagingPath = DatabasePath + ".initializing-" + Guid.NewGuid().ToString("N");
                try
                {
                    // Publish only a completed catalog; cancellation leaves no half-initialized target.
                    using (new FileStream(stagingPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) { }
                    using (var c = OpenConnection(SqliteOpenMode.ReadWrite, stagingPath))
                    {
                        using var interruption = new QueryBudget(c, token, enforceReadLimit: false);
                        using var cmd = c.CreateCommand();
                        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;";
                        cmd.ExecuteNonQuery();
                        using var tx = c.BeginTransaction(); cmd.Transaction = tx;
                        cmd.CommandText = WalletSchema + ";" + MetadataSchema + "; INSERT INTO OwnWalletCatalogMetadata VALUES(1,0,0,$catalog); PRAGMA application_id=" + ApplicationId + "; PRAGMA user_version=" + SchemaVersion + ";";
                        cmd.Parameters.AddWithValue("$catalog", Guid.NewGuid().ToString("N"));
                        cmd.ExecuteNonQuery();
                        token.ThrowIfCancellationRequested(); tx.Commit();
                    }
                    token.ThrowIfCancellationRequested(); File.Move(stagingPath, DatabasePath);
                }
                finally
                {
                    foreach (var file in new[] { stagingPath, stagingPath + "-wal", stagingPath + "-shm" })
                        if (File.Exists(file)) File.Delete(file);
                }
            }, token).ConfigureAwait(false);
        }
        catch (DbException ex) when (token.IsCancellationRequested) { throw new OperationCanceledException("钱包目录初始化已取消", ex, token); }
        finally { _writer.Release(); }
    }

    private void InitializeExisting(CancellationToken token)
    {
        bool migrate;
        // Reject unknown files using a read-only, consistent preflight before opening a writer.
        using (var existing = OpenExisting(readOnly: true))
        using (var budget = new QueryBudget(existing, token, enforceReadLimit: false))
        using (var tx = existing.BeginTransaction(deferred: true))
        {
            migrate = ReadSchemaVersion(existing, tx) == 1;
            ValidateSchema(existing, tx, migrate ? 1 : SchemaVersion);
            token.ThrowIfCancellationRequested();
            tx.Commit();
        }
        if (!migrate) return;

        using var c = OpenExisting(readOnly: false);
        using var interruption = new QueryBudget(c, token, enforceReadLimit: false);
        using (var settings = c.CreateCommand()) { settings.CommandText = "PRAGMA synchronous=FULL"; settings.ExecuteNonQuery(); }
        using var transaction = c.BeginTransaction();
        // Another process may already have migrated the file while this writer waited.
        if (ReadSchemaVersion(c, transaction) == SchemaVersion)
        {
            ValidateSchema(c, transaction);
        }
        else
        {
            ValidateSchema(c, transaction, expectedVersion: 1);
            using var cmd = c.CreateCommand(); cmd.Transaction = transaction;
            // Recreate the canonical metadata SQL rather than relying on ALTER TABLE's
            // rewritten/quoted schema text. The wallet table and its indexes are untouched.
            cmd.CommandText = """
                CREATE TEMP TABLE CatalogMetadataMigration AS
                    SELECT Singleton,RegisteredCount,LastRegisteredUtc FROM OwnWalletCatalogMetadata;
                DROP TABLE OwnWalletCatalogMetadata;
                """ + MetadataSchema + ";" + """
                INSERT INTO OwnWalletCatalogMetadata(Singleton,RegisteredCount,LastRegisteredUtc,CatalogId)
                    SELECT Singleton,RegisteredCount,LastRegisteredUtc,$catalog FROM CatalogMetadataMigration;
                DROP TABLE temp.CatalogMetadataMigration;
                """ + "PRAGMA user_version=" + SchemaVersion + ";";
            cmd.Parameters.AddWithValue("$catalog", Guid.NewGuid().ToString("N"));
            cmd.ExecuteNonQuery();
            ValidateSchema(c, transaction);
        }
        token.ThrowIfCancellationRequested();
        transaction.Commit();
    }

    public async Task<OwnWalletCatalogEntry> RegisterAsync(OwnWalletRegistration registration, CancellationToken token = default) =>
        (await RegisterBatchAsync([registration], token).ConfigureAwait(false))[0];

    /// <summary>Atomically registers one bounded batch. Results preserve input order, including identical repeated registrations.</summary>
    public async Task<IReadOnlyList<OwnWalletCatalogEntry>> RegisterBatchAsync(IReadOnlyList<OwnWalletRegistration> registrations, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        if (registrations.Count is < 1 or > MaximumRegistrationBatchSize) throw new ArgumentOutOfRangeException(nameof(registrations));
        token.ThrowIfCancellationRequested();
        var normalized = new OwnWalletRegistration[registrations.Count];
        var unique = new Dictionary<(Chain Chain, string Address), OwnWalletRegistration>();
        for (var index = 0; index < normalized.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var registration = normalized[index] = Normalize(registrations[index]);
            var identity = (registration.Chain, registration.Address);
            if (unique.TryGetValue(identity, out var repeated))
                EnsureSameReference(repeated.WalletId, repeated.KeyReference, registration);
            else unique.Add(identity, registration);
        }
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run<IReadOnlyList<OwnWalletCatalogEntry>>(() =>
            {
                using var c = OpenExisting(readOnly: false);
                using var budget = new QueryBudget(c, token, enforceReadLimit: false);
                ValidateSchema(c);
                if (!RelationalConnection.IsMySqlConnection(c))
                    using (var settings = c.CreateCommand()) { settings.CommandText = "PRAGMA synchronous=FULL"; settings.ExecuteNonQuery(); }
                using var tx = c.BeginTransaction();
                var requested = unique.Values.ToArray();
                var entries = ReadBatchEntries(c, tx, requested, token);
                List<OwnWalletRegistration> missing = [];
                foreach (var registration in requested)
                {
                    if (entries.TryGetValue((registration.Chain, registration.Address), out var existing))
                        EnsureSameReference(existing.WalletId, existing.KeyReference, registration);
                    else missing.Add(registration);
                }
                if (missing.Count > 0)
                {
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    using var cmd = c.CreateCommand(); cmd.Transaction = tx;
                    var values = new string[missing.Count];
                    for (var index = 0; index < missing.Count; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        var registration = missing[index];
                        values[index] = $"($chain{index},$address{index},$wallet{index},$reference{index},$now)";
                        cmd.Parameters.AddWithValue($"$chain{index}", (int)registration.Chain);
                        cmd.Parameters.AddWithValue($"$address{index}", registration.Address);
                        cmd.Parameters.AddWithValue($"$wallet{index}", registration.WalletId);
                        cmd.Parameters.AddWithValue($"$reference{index}", registration.KeyReference);
                    }
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.CommandText = "INSERT INTO OwnWallets(Chain,Address,WalletId,KeyReference,RegisteredUtc) VALUES" + string.Join(',', values);
                    if (cmd.ExecuteNonQuery() != missing.Count) throw new InvalidDataException("钱包目录批量登记数量不一致");
                    cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$count", missing.Count); cmd.Parameters.AddWithValue("$now", now);
                    cmd.CommandText = "UPDATE OwnWalletCatalogMetadata SET RegisteredCount=RegisteredCount+$count,LastRegisteredUtc=MAX(LastRegisteredUtc,$now) WHERE Singleton=1";
                    if (cmd.ExecuteNonQuery() != 1) throw new InvalidDataException("钱包目录元数据不完整");
                    // Read the actual identities; auto-increment values need not be contiguous on either backend.
                    foreach (var pair in ReadBatchEntries(c, tx, missing, token)) entries.Add(pair.Key, pair.Value);
                }
                if (entries.Count != requested.Length) throw new InvalidDataException("钱包目录批量登记结果不完整");
                var result = normalized.Select(registration => entries[(registration.Chain, registration.Address)]).ToArray();
                token.ThrowIfCancellationRequested(); tx.Commit();
                return result;
            }, token).ConfigureAwait(false);
        }
        catch (DbException ex) when (token.IsCancellationRequested) { throw new OperationCanceledException("钱包登记已取消，请重新核对已提交进度", ex, token); }
        finally { _writer.Release(); }
    }

    private static Dictionary<(Chain Chain, string Address), OwnWalletCatalogEntry> ReadBatchEntries(
        DbConnection connection, DbTransaction transaction, IReadOnlyList<OwnWalletRegistration> registrations, CancellationToken token)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        var predicates = new string[registrations.Count];
        for (var index = 0; index < registrations.Count; index++)
        {
            predicates[index] = $"(Chain=$chain{index} AND Address=$address{index})";
            command.Parameters.AddWithValue($"$chain{index}", (int)registrations[index].Chain);
            command.Parameters.AddWithValue($"$address{index}", registrations[index].Address);
        }
        command.CommandText = "SELECT Id,Chain,Address,WalletId,KeyReference,RegisteredUtc FROM OwnWallets WHERE " + string.Join(" OR ", predicates);
        using var reader = command.ExecuteReader();
        var entries = new Dictionary<(Chain Chain, string Address), OwnWalletCatalogEntry>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested(); var entry = ReadEntry(reader);
            entries.Add((entry.Chain, entry.Address), entry);
        }
        return entries;
    }

    private static void EnsureSameReference(string walletId, string keyReference, OwnWalletRegistration registration)
    {
        if (walletId != registration.WalletId || keyReference != registration.KeyReference)
            throw new InvalidOperationException("该完整地址已有不同的钱包标识或密钥引用，已拒绝覆盖");
    }

    public Task<OwnWalletCatalogPage> ReadPageAsync(long? afterId = null, int pageSize = 50, CancellationToken token = default)
    {
        if (pageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(pageSize), "每页应为 1 至 100 条");
        if (afterId < 0) throw new ArgumentOutOfRangeException(nameof(afterId));
        return ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Id,Chain,Address,WalletId,KeyReference,RegisteredUtc FROM OwnWallets WHERE Id>$after ORDER BY Id LIMIT $limit";
            cmd.Parameters.AddWithValue("$after", afterId ?? 0); cmd.Parameters.AddWithValue("$limit", pageSize + 1);
            using var reader = cmd.ExecuteReader(); List<OwnWalletCatalogEntry> rows = [];
            while (reader.Read()) { token.ThrowIfCancellationRequested(); rows.Add(ReadEntry(reader)); }
            var more = rows.Count > pageSize;
            if (more) rows.RemoveAt(rows.Count - 1);
            return new OwnWalletCatalogPage(rows, more ? rows[^1].Id : null);
        }, token);
    }

    /// <summary>Exact address lookup through the unique (Chain, Address) index; does not scan or compare address suffixes.</summary>
    public Task<OwnWalletCatalogEntry?> FindAsync(Chain chain, string address, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var normalized = NormalizeAddress(chain, address);
        return ReadAsync<OwnWalletCatalogEntry?>(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Id,Chain,Address,WalletId,KeyReference,RegisteredUtc FROM OwnWallets WHERE Chain=$chain AND Address=$address";
            cmd.Parameters.AddWithValue("$chain", (int)chain); cmd.Parameters.AddWithValue("$address", normalized);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadEntry(reader) : null;
        }, token);
    }

    /// <summary>索引派生地址的回查：地址来自同一目录的派生后缀索引（登记时已校验过），这里只做唯一索引点查。</summary>
    internal Task<OwnWalletCatalogEntry?> FindIndexedAsync(string address, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return ReadAsync<OwnWalletCatalogEntry?>(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Id,Chain,Address,WalletId,KeyReference,RegisteredUtc FROM OwnWallets WHERE Chain=$chain AND Address=$address";
            cmd.Parameters.AddWithValue("$chain", (int)Chain.Tron); cmd.Parameters.AddWithValue("$address", address);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadEntry(reader) : null;
        }, token);
    }

    /// <summary>Constant-size metadata read; does not scan wallet records.</summary>
    public Task<OwnWalletCatalogSummary> SummaryAsync(CancellationToken token = default) => ReadAsync(c =>
    {
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT RegisteredCount,LastRegisteredUtc,CatalogId FROM OwnWalletCatalogMetadata WHERE Singleton=1";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("钱包目录元数据不完整");
        return new OwnWalletCatalogSummary(reader.GetInt64(0), reader.GetInt64(1), SchemaVersion, reader.GetString(2));
    }, token);

    /// <summary>Explicit potentially expensive database check. Cancellation interrupts SQLite VM work.</summary>
    public async Task<OwnWalletCatalogHealth> CheckHealthAsync(CancellationToken token = default)
    {
        try
        {
            return await ReadAsync(c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = RelationalConnection.IsMySqlConnection(c)
                    ? "SELECT 'ok' FROM OwnWalletCatalogMetadata WHERE Singleton=1" : "PRAGMA quick_check";
                using var reader = cmd.ExecuteReader();
                var healthy = reader.Read() && reader.GetString(0) == "ok" && !reader.Read();
                return new OwnWalletCatalogHealth(healthy, healthy ? "钱包目录数据库检查通过；未验证密钥引用或地址控制权" : "钱包目录数据库检查未通过", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }, token, enforceReadLimit: false).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbException or InvalidDataException or InvalidOperationException && !token.IsCancellationRequested)
        {
            return new(false, "钱包目录不可用或格式不兼容，请保留文件检查", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
    }

    private async Task<T> ReadAsync<T>(Func<DbConnection, T> read, CancellationToken token, bool enforceReadLimit = true)
    {
        try
        {
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested(); using var c = OpenExisting(readOnly: true);
                using var budget = new QueryBudget(c, token, enforceReadLimit);
                ValidateSchema(c); var value = read(c); token.ThrowIfCancellationRequested(); return value;
            }, token).ConfigureAwait(false);
        }
        catch (DbException ex) when (token.IsCancellationRequested) { throw new OperationCanceledException("钱包目录查询已取消", ex, token); }
    }

    private DbConnection OpenExisting(bool readOnly)
    {
        if (!StorageRegistry.IsMySql(DatabasePath) && !File.Exists(DatabasePath)) throw new InvalidOperationException("钱包目录尚未初始化，请先初始化独立目录");
        return OpenConnection(readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite);
    }

    private DbConnection OpenConnection(SqliteOpenMode mode, string? path = null)
    {
        if (path == null && StorageRegistry.IsMySql(DatabasePath))
            return RelationalConnection.Open(DatabasePath, new SqliteConnectionStringBuilder { DataSource = DatabasePath, Mode = mode, Pooling = false, DefaultTimeout = 1 }.ToString());
        // No read or registration path has ReadWriteCreate; connection pooling is independent of monitoring.
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path ?? DatabasePath, Mode = mode, Pooling = false, DefaultTimeout = 1 }.ToString());
        try { c.Open(); return c; }
        catch { c.Dispose(); throw; }
    }

    private static int ReadSchemaVersion(DbConnection c, DbTransaction? transaction = null)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = transaction; cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void ValidateSchema(DbConnection c, DbTransaction? transaction = null, int expectedVersion = SchemaVersion)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = transaction;
        if (RelationalConnection.IsMySqlConnection(c))
        {
            MySqlSchema.VerifyManagedStructure((MySqlConnector.MySqlConnection)RelationalConnection.Unwrap(c), RelationalStoreRole.Catalog);
        }
        else
        {
        cmd.CommandText = "PRAGMA application_id";
        if (Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != ApplicationId)
            throw new InvalidDataException("该文件不是独立的钱包目录，禁止采用或写入");
        cmd.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != expectedVersion)
            throw new InvalidDataException("钱包目录版本不兼容，禁止写入");
        cmd.CommandText = "SELECT name,type,sql FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' ORDER BY name";
        using (var reader = cmd.ExecuteReader())
        {
            if (!reader.Read() || reader.GetString(0) != "OwnWalletCatalogMetadata" || reader.GetString(1) != "table" || reader.GetString(2) != (expectedVersion == 1 ? Version1MetadataSchema : MetadataSchema) ||
                !reader.Read() || reader.GetString(0) != "OwnWallets" || reader.GetString(1) != "table" || reader.GetString(2) != WalletSchema || reader.Read())
                throw new InvalidDataException("钱包目录表结构不兼容，禁止写入");
        }
        }
        cmd.CommandText = expectedVersion == 1
            ? "SELECT RegisteredCount,LastRegisteredUtc FROM OwnWalletCatalogMetadata WHERE Singleton=1"
            : "SELECT RegisteredCount,LastRegisteredUtc,CatalogId FROM OwnWalletCatalogMetadata WHERE Singleton=1";
        using var metadata = cmd.ExecuteReader();
        if (!metadata.Read() || metadata.GetInt64(0) < 0 || metadata.GetInt64(1) < 0)
            throw new InvalidDataException("钱包目录元数据不完整");
        if (expectedVersion != 1 && (!Guid.TryParseExact(metadata.GetString(2), "N", out var identity) || identity == Guid.Empty
            || metadata.GetString(2) != identity.ToString("N")))
            throw new InvalidDataException("钱包目录标识不完整");
    }

    private static OwnWalletCatalogEntry ReadEntry(DbDataReader reader) => new(reader.GetInt64(0), (Chain)reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt64(5));

    private static OwnWalletRegistration Normalize(OwnWalletRegistration value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var address = NormalizeAddress(value.Chain, value.Address);
        ValidateIdentifier(value.WalletId); ValidateIdentifier(value.KeyReference);
        return value with { Address = address };
    }

    private static string NormalizeAddress(Chain chain, string value)
    {
        if (!Enum.IsDefined(chain)) throw new ArgumentOutOfRangeException(nameof(chain), "不支持的钱包网络");
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var address = chain == Chain.Tron ? value.Trim() : AddressRules.Evm(value);
        if (chain == Chain.Tron) _ = TronAddress.ToHex(address);
        return address;
    }

    private static void ValidateIdentifier(string value)
    {
        if (value == null || !Identifier.IsMatch(value) || RawKey.IsMatch(value) ||
            value.StartsWith("xprv", StringComparison.OrdinalIgnoreCase) || value.StartsWith("tprv", StringComparison.OrdinalIgnoreCase) ||
            new[] { "private", "mnemonic", "seed", "secret", "password" }.Any(word => value.Contains(word, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("钱包标识和密钥引用只接受 1 至 128 位不含空格的标识符，请勿输入私钥、助记词或密码");
    }
}
