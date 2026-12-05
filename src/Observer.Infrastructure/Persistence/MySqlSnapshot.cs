using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MySqlConnector;
using Observer.Core;
using NativeSqliteConnection = Microsoft.Data.Sqlite.SqliteConnection;
using NativeSqliteConnectionStringBuilder = Microsoft.Data.Sqlite.SqliteConnectionStringBuilder;
using NativeSqliteOpenMode = Microsoft.Data.Sqlite.SqliteOpenMode;

namespace Observer.Infrastructure;

public sealed record MySqlTableDigest(string Table, long Rows, string Sha256);

/// <summary>Consistent portable snapshots. Encrypted vaults preserve ciphertext; PlainVault explicitly exports plaintext keys.</summary>
public static class MySqlSnapshot
{
    public static void Copy(DbConnection source, NativeSqliteConnection target, CancellationToken token = default)
    {
        var unwrapped = RelationalConnection.Unwrap(source);
        if (unwrapped is NativeSqliteConnection sqlite) { token.ThrowIfCancellationRequested(); sqlite.BackupDatabase(target); return; }
        if (unwrapped is not MySqlConnection mysql) throw new NotSupportedException("不支持该数据库的快照导出");
        var role = RelationalConnection.TryGetTarget(source, out var registered) ? registered.Role : MySqlSchema.ReadRole(mysql);
        CopyCore(mysql, role, target, token);
    }

    public static Task ExportAsync(MySqlConnection source, RelationalStoreRole role, string targetPath, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath); var target = Path.GetFullPath(targetPath);
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            if (File.Exists(target)) throw new IOException("备份目标已存在，禁止覆盖");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!); var staging = target + ".mysql-snapshot-" + Guid.NewGuid().ToString("N");
            try
            {
                using (new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) { }
                using (var destination = new NativeSqliteConnection(new NativeSqliteConnectionStringBuilder { DataSource = staging, Mode = NativeSqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
                { destination.Open(); CopyCore(source, role, destination, token); }
                token.ThrowIfCancellationRequested(); File.Move(staging, target);
            }
            finally
            {
                foreach (var file in new[] { staging, staging + "-wal", staging + "-shm", staging + "-journal" })
                    if (File.Exists(file)) File.Delete(file);
            }
        }, token);
    }

    private static void CopyCore(MySqlConnection source, RelationalStoreRole role, NativeSqliteConnection target, CancellationToken token)
    {
        MySqlSchema.VerifyManagedStructure(source, role, token);
        if (target.State != ConnectionState.Open) throw new InvalidOperationException("快照目标连接尚未打开");
        using (var check = target.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*'";
            if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) != 0) throw new InvalidDataException("快照目标包含已有数据结构，禁止覆盖");
            check.CommandText = "PRAGMA foreign_keys=ON; PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL;"; check.ExecuteNonQuery();
        }
        // The first InnoDB SELECT establishes one repeatable-read snapshot for every exported table.
        using var read = source.BeginTransaction(IsolationLevel.RepeatableRead);
        using var write = target.BeginTransaction();
        MySqlSchema.CreateLegacySchema(target, write, role);
        foreach (var table in MySqlSchema.InDependencyOrder(role))
        {
            token.ThrowIfCancellationRequested();
            using var query = source.CreateCommand(); query.Transaction = read; query.CommandTimeout = 0;
            query.CommandText = MySqlTransfer.Select(table);
            using var rows = query.ExecuteReaderAsync(token).GetAwaiter().GetResult();
            using var insert = target.CreateCommand(); insert.Transaction = write;
            insert.CommandText = MySqlTransfer.Insert(table);
            for (var i = 0; i < table.Columns.Count; i++) insert.Parameters.AddWithValue("@p" + i, DBNull.Value);
            insert.Prepare(); using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); long count = 0;
            while (rows.ReadAsync(token).GetAwaiter().GetResult())
            {
                var values = MySqlTransfer.ReadRow(rows, table); MySqlTransfer.Append(hash, values, table); count++;
                for (var i = 0; i < values.Length; i++) insert.Parameters[i].Value = values[i];
                insert.ExecuteNonQuery();
            }
            var expected = new MySqlTableDigest(table.Name, count, Convert.ToHexString(hash.GetHashAndReset()));
            var copied = MySqlTransfer.Digest(target, write, table, token);
            if (expected != copied) throw new InvalidDataException("快照逐行校验失败：" + table.Name);
        }
        foreach (var counter in MySqlTransfer.ReadMySqlSequences(source, read, role, token))
        {
            using var sequence = target.CreateCommand(); sequence.Transaction = write;
            sequence.CommandText = "UPDATE sqlite_sequence SET seq=MAX(seq,@seq) WHERE name=@name";
            sequence.Parameters.AddWithValue("@name", counter.Key); sequence.Parameters.AddWithValue("@seq", counter.Value);
            if (sequence.ExecuteNonQuery() == 0)
            { sequence.CommandText = "INSERT INTO sqlite_sequence(name,seq) VALUES(@name,@seq)"; sequence.ExecuteNonQuery(); }
        }
        using (var check = target.CreateCommand())
        {
            check.Transaction = write; check.CommandText = "PRAGMA foreign_key_check"; using var reader = check.ExecuteReader();
            if (reader.Read()) throw new InvalidDataException("快照关联校验失败");
        }
        token.ThrowIfCancellationRequested(); write.Commit(); read.Commit();
    }
}

internal static class MySqlTransfer
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static string Select(MySqlTableDefinition table) => "SELECT " + Columns(table) + " FROM " + MySqlSchema.Quote(table.Name) + " ORDER BY " +
        string.Join(',', table.Columns.Where(column => column.PrimaryOrder > 0).OrderBy(column => column.PrimaryOrder).Select(column => MySqlSchema.Quote(column.Name)));
    internal static string Columns(MySqlTableDefinition table) => string.Join(',', table.Columns.Select(column => MySqlSchema.Quote(column.Name)));
    internal static string Insert(MySqlTableDefinition table) => "INSERT INTO " + MySqlSchema.Quote(table.Name) + " (" + Columns(table) + ") VALUES(" + string.Join(',', Enumerable.Range(0, table.Columns.Count).Select(i => "@p" + i)) + ")";
    internal static object[] ReadRow(DbDataReader reader, MySqlTableDefinition table)
    {
        var values = new object[table.Columns.Count];
        for (var i = 0; i < values.Length; i++)
        {
            var column = table.Columns[i]; var value = reader.GetValue(i);
            if (value == DBNull.Value)
            { if (!column.Nullable) throw new InvalidDataException("迁移数据包含不允许的空值：" + table.Name + "." + column.Name); values[i] = DBNull.Value; continue; }
            if (column.SqliteType == "INTEGER")
            {
                if (value is not (long or int or short or byte or sbyte or ushort or uint or ulong)) throw new InvalidDataException("迁移整数列的实际类型不匹配：" + table.Name + "." + column.Name);
                values[i] = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }
            else if (column.SqliteType == "BLOB")
            {
                if (value is not byte[] bytes || bytes.Length != column.MaximumLength) throw new InvalidDataException("加密字段长度无效，禁止改变或截断迁移数据：" + table.Name + "." + column.Name);
                values[i] = bytes;
            }
            else
            {
                if (value is not string text || column.MaximumLength.HasValue && text.Length > column.MaximumLength.Value || column.Name is "Amount" or "FirstAmount" or "PrivateKeyHex" && text.Any(character => character > 127))
                    throw new InvalidDataException("迁移文本类型或长度超出目标范围，禁止截断：" + table.Name + "." + column.Name);
                _ = StrictUtf8.GetByteCount(text); values[i] = text;
            }
        }
        return values;
    }

    internal static void Append(IncrementalHash hash, IReadOnlyList<object> values, MySqlTableDefinition table)
    {
        Span<byte> number = stackalloc byte[8];
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i]; hash.AppendData([value == DBNull.Value ? (byte)0 : table.Columns[i].SqliteType == "INTEGER" ? (byte)1 : table.Columns[i].SqliteType == "TEXT" ? (byte)2 : (byte)3]);
            if (value == DBNull.Value) continue;
            if (value is long integer) { System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(number, integer); hash.AppendData(number); continue; }
            var bytes = value is byte[] blob ? blob : StrictUtf8.GetBytes((string)value);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(number, bytes.LongLength); hash.AppendData(number); hash.AppendData(bytes);
        }
    }

    internal static MySqlTableDigest Digest(DbConnection connection, DbTransaction? transaction, MySqlTableDefinition table, CancellationToken token)
    {
        using var cmd = connection.CreateCommand(); cmd.Transaction = transaction; cmd.CommandText = Select(table); cmd.CommandTimeout = 0;
        using var reader = cmd.ExecuteReaderAsync(token).GetAwaiter().GetResult(); using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); long count = 0;
        while (reader.ReadAsync(token).GetAwaiter().GetResult()) { token.ThrowIfCancellationRequested(); Append(hash, ReadRow(reader, table), table); count++; }
        return new(table.Name, count, Convert.ToHexString(hash.GetHashAndReset()));
    }

    internal static Dictionary<string, long> ReadMySqlSequences(MySqlConnection c, MySqlTransaction? tx, RelationalStoreRole role, CancellationToken token)
    {
        using var session = c.CreateCommand(); session.Transaction = tx; session.CommandText = "SELECT @@SESSION.information_schema_stats_expiry";
        var expiry = Convert.ToInt64(session.ExecuteScalar(), CultureInfo.InvariantCulture);
        session.CommandText = "SET SESSION information_schema_stats_expiry=0"; session.ExecuteNonQuery();
        Dictionary<string, long> counters = [];
        try
        {
            foreach (var table in MySqlSchema.GetLegacyTables(role).Where(table => table.LegacySql.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase)))
            {
                using var cmd = c.CreateCommand(); cmd.Transaction = tx;
                cmd.CommandText = "SELECT AUTO_INCREMENT FROM information_schema.tables WHERE TABLE_SCHEMA=DATABASE() AND TABLE_NAME=@name";
                cmd.Parameters.AddWithValue("@name", table.Name);
                var value = cmd.ExecuteScalarAsync(token).GetAwaiter().GetResult();
                if (value == null || value == DBNull.Value) throw new InvalidDataException("MySQL 自增序列缺失：" + table.Name);
                counters.Add(table.Name, Math.Max(0, Convert.ToInt64(value, CultureInfo.InvariantCulture) - 1));
            }
        }
        finally { session.CommandText = "SET SESSION information_schema_stats_expiry=@expiry"; session.Parameters.AddWithValue("@expiry", expiry); session.ExecuteNonQuery(); }
        return counters;
    }

    internal sealed class ExplicitIdScope : IDisposable
    {
        private readonly MySqlConnection _connection; private readonly string _mode;
        internal ExplicitIdScope(MySqlConnection connection)
        {
            _connection = connection; using var cmd = connection.CreateCommand(); cmd.CommandText = "SELECT @@SESSION.sql_mode";
            _mode = Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
            cmd.CommandText = "SET SESSION sql_mode=@mode"; cmd.Parameters.AddWithValue("@mode", string.Join(',', _mode.Split(',', StringSplitOptions.RemoveEmptyEntries).Concat(["NO_AUTO_VALUE_ON_ZERO", "STRICT_ALL_TABLES"]).Distinct(StringComparer.OrdinalIgnoreCase)));
            cmd.ExecuteNonQuery();
        }
        public void Dispose()
        { using var cmd = _connection.CreateCommand(); cmd.CommandText = "SET SESSION sql_mode=@mode"; cmd.Parameters.AddWithValue("@mode", _mode); cmd.ExecuteNonQuery(); }
    }
}
