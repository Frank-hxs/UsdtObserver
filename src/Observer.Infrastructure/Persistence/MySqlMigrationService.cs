using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using MySqlConnector;
using Observer.Core;
using NativeSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using NativeSqliteConnectionStringBuilder = Microsoft.Data.Sqlite.SqliteConnectionStringBuilder;
using NativeSqliteOpenMode = Microsoft.Data.Sqlite.SqliteOpenMode;
using NativeSqliteTransaction = Microsoft.Data.Sqlite.SqliteTransaction;

namespace Observer.Infrastructure;

public sealed record MySqlMigrationProgress(RelationalStoreRole Role, string Table, long Rows, string Stage);
public sealed record MySqlMigrationReport(RelationalStoreRole Role, IReadOnlyList<MySqlTableDigest> Tables);

/// <summary>Copies an immutable SQLite snapshot into an empty managed staging schema, preserving encrypted BLOBs without a password.</summary>
public static class MySqlMigrationService
{
    public static Task<MySqlMigrationReport> ImportSqliteAsync(string sourcePath, MySqlConnection target, RelationalStoreRole role,
        CancellationToken token = default, IProgress<MySqlMigrationProgress>? progress = null) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        using var source = OpenSource(sourcePath); using var snapshot = source.BeginTransaction(deferred: true);
        VerifySource(source, snapshot, role, token); MySqlSchema.VerifyManagedStructure(target, role, token);
        using var explicitIds = new MySqlTransfer.ExplicitIdScope(target);
        var sequences = ReadSqliteSequences(source, snapshot, role);
        foreach (var table in MySqlSchema.GetLegacyTables(role))
        {
            using var check = target.CreateCommand(); check.CommandText = "SELECT 1 FROM " + MySqlSchema.Quote(table.Name) + " LIMIT 1";
            if (check.ExecuteScalarAsync(token).GetAwaiter().GetResult() != null) throw new InvalidDataException("MySQL 迁移目标已有业务数据，禁止覆盖：" + table.Name);
        }
        // A partially copied schema is never accepted by runtime readers or registry cutover.
        MySqlSchema.SetReady(target, role, ready: false, token);
        List<MySqlTableDigest> sourceDigests = [];
        foreach (var table in MySqlSchema.InDependencyOrder(role))
        {
            token.ThrowIfCancellationRequested(); using var query = source.CreateCommand(); query.Transaction = snapshot; query.CommandText = MySqlTransfer.Select(table);
            using var reader = query.ExecuteReader(); using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); long count = 0;
            MySqlTransaction? batch = null;
            try
            {
                using var insert = target.CreateCommand(); insert.CommandText = MySqlTransfer.Insert(table); insert.CommandTimeout = 30;
                for (var i = 0; i < table.Columns.Count; i++) insert.Parameters.AddWithValue("@p" + i, DBNull.Value);
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested(); var values = MySqlTransfer.ReadRow(reader, table);
                    batch ??= target.BeginTransaction(IsolationLevel.ReadCommitted); insert.Transaction = batch;
                    for (var i = 0; i < values.Length; i++) insert.Parameters[i].Value = values[i];
                    insert.ExecuteNonQueryAsync(token).GetAwaiter().GetResult(); MySqlTransfer.Append(hash, values, table); count++;
                    if (count % 256 == 0) { batch.Commit(); batch.Dispose(); batch = null; progress?.Report(new(role, table.Name, count, "复制")); }
                }
                token.ThrowIfCancellationRequested(); batch?.Commit();
            }
            finally { batch?.Dispose(); }
            sourceDigests.Add(new(table.Name, count, Convert.ToHexString(hash.GetHashAndReset()))); progress?.Report(new(role, table.Name, count, "校验"));
        }
        using (var verification = target.BeginTransaction(IsolationLevel.RepeatableRead))
        {
            foreach (var table in MySqlSchema.GetLegacyTables(role))
            {
                var expected = sourceDigests.Single(digest => digest.Table == table.Name);
                if (MySqlTransfer.Digest(target, verification, table, token) != expected) throw new InvalidDataException("MySQL 迁移逐行数量或 SHA-256 校验失败：" + table.Name);
            }
            VerifyForeignKeys(target, verification, role, token); verification.Commit();
        }
        foreach (var sequence in sequences)
        {
            if (sequence.Value == long.MaxValue) throw new InvalidDataException("SQLite 自增序列已耗尽：" + sequence.Key);
            using var cmd = target.CreateCommand(); cmd.CommandText = "ALTER TABLE " + MySqlSchema.Quote(sequence.Key) + " AUTO_INCREMENT=" + checked(sequence.Value + 1).ToString(CultureInfo.InvariantCulture);
            cmd.ExecuteNonQueryAsync(token).GetAwaiter().GetResult();
        }
        var actualSequences = MySqlTransfer.ReadMySqlSequences(target, null, role, token);
        if (sequences.Any(sequence => actualSequences[sequence.Key] < sequence.Value)) throw new InvalidDataException("MySQL 自增高水位校验失败");
        token.ThrowIfCancellationRequested(); MySqlSchema.SetReady(target, role, ready: true, token);
        MySqlSchema.VerifyManagedStructure(target, role, token);
        return new MySqlMigrationReport(role, sourceDigests);
    }, token);

    public static Task<MySqlMigrationReport> VerifyAsync(string sourcePath, MySqlConnection target, RelationalStoreRole role, CancellationToken token = default) => Task.Run(() =>
    {
        using var source = OpenSource(sourcePath); using var snapshot = source.BeginTransaction(deferred: true); VerifySource(source, snapshot, role, token);
        MySqlSchema.VerifyManagedStructure(target, role, token); using var read = target.BeginTransaction(IsolationLevel.RepeatableRead); List<MySqlTableDigest> digests = [];
        foreach (var table in MySqlSchema.GetLegacyTables(role))
        {
            var expected = MySqlTransfer.Digest(source, snapshot, table, token); var actual = MySqlTransfer.Digest(target, read, table, token);
            if (expected != actual) throw new InvalidDataException("SQLite 与 MySQL 的逐行数量或 SHA-256 不一致：" + table.Name); digests.Add(actual);
        }
        VerifyForeignKeys(target, read, role, token);
        var expectedSequences = ReadSqliteSequences(source, snapshot, role); var actualSequences = MySqlTransfer.ReadMySqlSequences(target, read, role, token);
        if (expectedSequences.Any(sequence => actualSequences[sequence.Key] < sequence.Value)) throw new InvalidDataException("SQLite 与 MySQL 的自增高水位不一致");
        read.Commit(); return new MySqlMigrationReport(role, digests);
    }, token);

    private static NativeSqliteConnection OpenSource(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path)) throw new FileNotFoundException("SQLite 迁移来源不存在");
        var source = new NativeSqliteConnection(new NativeSqliteConnectionStringBuilder { DataSource = Path.GetFullPath(path), Mode = NativeSqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        try { source.Open(); return source; } catch { source.Dispose(); throw; }
    }

    private static Dictionary<string, long> ReadSqliteSequences(NativeSqliteConnection c, NativeSqliteTransaction tx, RelationalStoreRole role)
    {
        Dictionary<string, long> sequences = [];
        foreach (var table in MySqlSchema.GetLegacyTables(role).Where(table => table.LegacySql.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase)))
        {
            using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "SELECT seq FROM sqlite_sequence WHERE name=@name"; cmd.Parameters.AddWithValue("@name", table.Name);
            sequences.Add(table.Name, Convert.ToInt64(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture));
        }
        return sequences;
    }

    internal static void VerifySource(NativeSqliteConnection source, NativeSqliteTransaction tx, RelationalStoreRole role, CancellationToken token)
    {
        using var budget = new QueryBudget(source, token, enforceReadLimit: false);
        using var cmd = source.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA user_version";
        if (Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != MySqlSchema.GetLegacyVersion(role)) throw new InvalidDataException("SQLite 来源版本需要先在副本上升级到受支持版本");
        cmd.CommandText = "PRAGMA application_id";
        if (Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) != MySqlSchema.GetLegacyApplicationId(role)) throw new InvalidDataException("SQLite 来源角色或身份不匹配");
        cmd.CommandText = "SELECT name FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' AND type<>'index'";
        List<string> names = []; using (var reader = cmd.ExecuteReader()) while (reader.Read()) names.Add(reader.GetString(0));
        var tables = MySqlSchema.GetLegacyTables(role);
        if (names.Count != tables.Count || tables.Any(table => !names.Contains(table.Name, StringComparer.Ordinal))) throw new InvalidDataException("SQLite 来源表清单不匹配");
        foreach (var table in tables)
        {
            token.ThrowIfCancellationRequested(); cmd.CommandText = "PRAGMA table_info(" + MySqlSchema.Quote(table.Name) + ")";
            using (var reader = cmd.ExecuteReader())
            {
                foreach (var column in table.Columns)
                    if (!reader.Read() || reader.GetString(1) != column.Name || reader.GetString(2) != column.SqliteType || reader.GetInt32(5) != column.PrimaryOrder || (reader.GetInt32(3) == 0 && reader.GetInt32(5) == 0) != column.Nullable)
                        throw new InvalidDataException("SQLite 来源列结构不匹配：" + table.Name);
                if (reader.Read()) throw new InvalidDataException("SQLite 来源包含未知列：" + table.Name);
            }
        }
        foreach (var pragma in new[] { "PRAGMA quick_check", "PRAGMA foreign_key_check" })
        {
            cmd.CommandText = pragma; using var reader = cmd.ExecuteReader();
            if (pragma.EndsWith("quick_check", StringComparison.Ordinal))
            { if (!reader.Read() || reader.GetString(0) != "ok" || reader.Read()) throw new InvalidDataException("SQLite 来源完整性检查未通过"); }
            else if (reader.Read()) throw new InvalidDataException("SQLite 来源关联检查未通过");
        }
    }

    private static void VerifyForeignKeys(MySqlConnection c, MySqlTransaction tx, RelationalStoreRole role, CancellationToken token)
    {
        foreach (var table in MySqlSchema.GetLegacyTables(role))
            foreach (var key in table.ForeignKeys)
            {
                using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandTimeout = 0;
                cmd.CommandText = "SELECT 1 FROM " + MySqlSchema.Quote(table.Name) + " c LEFT JOIN " + MySqlSchema.Quote(key.ParentTable) + " p ON c." + MySqlSchema.Quote(key.Column) + "=p." + MySqlSchema.Quote(key.ParentColumn) + " WHERE c." + MySqlSchema.Quote(key.Column) + " IS NOT NULL AND p." + MySqlSchema.Quote(key.ParentColumn) + " IS NULL LIMIT 1";
                if (cmd.ExecuteScalarAsync(token).GetAwaiter().GetResult() != null) throw new InvalidDataException("MySQL 关联校验失败：" + table.Name);
            }
    }
}
