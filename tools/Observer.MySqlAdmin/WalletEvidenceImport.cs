using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Infrastructure;

namespace Observer.MySqlAdmin;

/// <summary>Copies financial evidence into archive tables, with no executable task or wallet key fields.</summary>
internal static class WalletEvidenceImport
{
    private sealed record Field(string Name, string Type = "BIGINT")
    {
        public string Identifier => MySqlSchema.Quote(Name);
    }

    private static readonly Field[] TransferFields =
    [
        new("Id"), new("State"), new("CreatedUtc"), new("UpdatedUtc"), new("AmountSun"), new("FirstAmountSun"),
        new("MainAddress", "VARCHAR(128)"), new("MatchedAddress", "VARCHAR(128)"), new("CAddress", "VARCHAR(128)"),
        new("FirstHash", "VARCHAR(128)"), new("SecondHash", "VARCHAR(128)"), new("FeeHash", "VARCHAR(128)"),
        new("FirstBroadcastUtc"), new("FirstConfirmedUtc"), new("SecondBroadcastUtc"), new("CompletedUtc"),
        new("FirstFeeSun"), new("SecondFeeSun"), new("FirstNetUsage"), new("SecondNetUsage"),
        new("FirstEnergyUsage"), new("SecondEnergyUsage")
    ];

    private static readonly Field[] ChargeFields =
    [
        new("TaskId"), new("Kind", "VARCHAR(32)"), new("Reference", "VARCHAR(128)"), new("Detail", "LONGTEXT")
    ];

    public static async Task<long> CopyAsync(string path, MySqlConnection target, CancellationToken token)
    {
        using var source = LocalSqliteImport.OpenSqlite(path);
        using var snapshot = source.BeginTransaction(deferred: true);
        var available = ReadColumns(source, snapshot, "Disbursements");
        if (!available.Contains("Id")) throw new InvalidDataException("代付台账缺少记录标识。");
        var chargeColumns = ReadColumns(source, snapshot, "TaskExpenseEvidence");
        var hasCharges = ChargeFields.All(field => chargeColumns.Contains(field.Name));

        List<string> predicates = ["0"];
        foreach (var field in new[] { "FirstHash", "SecondHash", "FeeHash" })
            if (available.Contains(field)) predicates.Add($"COALESCE(d.{MySqlSchema.Quote(field)},'') <> ''");
        if (hasCharges) predicates.Add("EXISTS (SELECT 1 FROM TaskExpenseEvidence p WHERE p.TaskId=d.Id)");
        var projection = string.Join(",", TransferFields.Select(field =>
            available.Contains(field.Name) ? "d." + field.Identifier : "NULL AS " + field.Identifier));
        var transferSql = $"SELECT {projection} FROM Disbursements d WHERE {string.Join(" OR ", predicates)} ORDER BY d.Id";
        var transferKey = MySqlSchema.Quote("Id");
        var chargeKey = string.Join(",", ChargeFields.Take(3).Select(field => field.Identifier));

        await CreateTableAsync(target, "WalletTransferEvidence", TransferFields, transferKey, token).ConfigureAwait(false);
        if (hasCharges)
            await CreateTableAsync(target, "WalletTransferCharges", ChargeFields, chargeKey, token).ConfigureAwait(false);

        await using var transaction = await target.BeginTransactionAsync(token).ConfigureAwait(false);
        var count = await CopyRowsAsync(source, snapshot, transferSql, target, transaction, "WalletTransferEvidence",
            TransferFields, transferKey, token).ConfigureAwait(false);

        if (hasCharges)
        {
            const string chargesSql = "SELECT TaskId,Kind,Reference,Detail FROM TaskExpenseEvidence ORDER BY TaskId,Kind,Reference";
            var charges = await CopyRowsAsync(source, snapshot, chargesSql, target, transaction, "WalletTransferCharges",
                ChargeFields, chargeKey, token).ConfigureAwait(false);
            Console.WriteLine($"已校验　WalletTransferCharges　{charges:N0} 行");
        }

        await transaction.CommitAsync(token).ConfigureAwait(false);
        return count;
    }

    private static async Task CreateTableAsync(MySqlConnection target, string name, Field[] fields, string keys, CancellationToken token)
    {
        await using var command = target.CreateCommand();
        command.CommandText = $"CREATE TABLE {MySqlSchema.Quote(name)} (" +
            string.Join(",", fields.Select(field => $"{field.Identifier} {field.Type}")) +
            $", PRIMARY KEY ({keys})) ENGINE=InnoDB DEFAULT CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    private static HashSet<string> ReadColumns(SqliteConnection source, SqliteTransaction transaction, string table)
    {
        using var query = source.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "PRAGMA table_info(" + MySqlSchema.Quote(table) + ")";
        using var reader = query.ExecuteReader();
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) fields.Add(reader.GetString(1));
        return fields;
    }

    private static async Task<long> CopyRowsAsync(SqliteConnection source, SqliteTransaction snapshot, string query,
        MySqlConnection target, MySqlTransaction transaction, string table, Field[] fields, string keys, CancellationToken token)
    {
        var name = MySqlSchema.Quote(table);
        var columns = string.Join(",", fields.Select(field => field.Identifier));
        using var read = source.CreateCommand();
        read.Transaction = snapshot;
        read.CommandText = query;
        using var original = read.ExecuteReader();
        await using var command = target.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO {name} ({columns}) VALUES ({string.Join(",", fields.Select((_, i) => "@p" + i))})";
        for (var i = 0; i < fields.Length; i++)
            command.Parameters.Add("@p" + i, fields[i].Type == "BIGINT" ? MySqlDbType.Int64 : MySqlDbType.Text);

        using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long count = 0;
        while (original.Read())
        {
            token.ThrowIfCancellationRequested();
            var row = ReadRow(original, fields);
            for (var i = 0; i < row.Length; i++) command.Parameters[i].Value = row[i] ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            expected.AppendData(JsonSerializer.SerializeToUtf8Bytes(row));
            count++;
        }

        command.CommandText = $"SELECT {columns} FROM {name} ORDER BY {keys}";
        command.Parameters.Clear();
        await using var imported = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        using var actual = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long copied = 0;
        while (await imported.ReadAsync(token).ConfigureAwait(false))
        {
            actual.AppendData(JsonSerializer.SerializeToUtf8Bytes(ReadRow(imported, fields)));
            copied++;
        }
        if (count != copied || !expected.GetHashAndReset().AsSpan().SequenceEqual(actual.GetHashAndReset()))
            throw new InvalidDataException($"历史归档 {table} 的逐行校验不一致。");
        return count;
    }

    private static object?[] ReadRow(DbDataReader reader, Field[] fields) => fields.Select((field, index) =>
        reader.IsDBNull(index) ? null : field.Type == "BIGINT" ? (object)reader.GetInt64(index) : reader.GetString(index))
        .ToArray();
}
