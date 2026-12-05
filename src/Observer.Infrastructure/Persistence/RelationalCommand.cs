using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using MySqlConnector;

namespace Observer.Infrastructure;

internal sealed class RelationalCommand(MySqlRelationalConnection connection, MySqlCommand inner) : DbCommand
{
    private string _sql = "";
    private readonly RelationalParameterCollection _parameters = new(inner.Parameters);
    private DbTransaction? _transaction;
    [AllowNull] public override string CommandText { get => _sql; set => _sql = value ?? ""; }
    public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
    public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
    public override bool DesignTimeVisible { get => inner.DesignTimeVisible; set => inner.DesignTimeVisible = value; }
    public override UpdateRowSource UpdatedRowSource { get => inner.UpdatedRowSource; set => inner.UpdatedRowSource = value; }
    protected override DbConnection? DbConnection
    {
        get => connection;
        set { if (!ReferenceEquals(value, connection)) throw new NotSupportedException("A storage command has a fixed connection."); }
    }
    protected override DbTransaction? DbTransaction
    {
        get => _transaction;
        set { _transaction = value; inner.Transaction = value is RelationalTransaction wrapped ? wrapped.Inner : (MySqlTransaction?)value; }
    }
    protected override DbParameterCollection DbParameterCollection => _parameters;
    public override void Cancel() => inner.Cancel();
    public override void Prepare()
    {
        var plan = ApplyPlan();
        if (plan.AffectedRowsStrategy != MySqlAffectedRowsStrategy.ConditionalAppliedFlag && !plan.CommandText.Contains(';')) inner.Prepare();
    }
    protected override DbParameter CreateDbParameter() => inner.CreateParameter();

    public override int ExecuteNonQuery()
    {
        var plan = ApplyPlan(); var budget = connection.Budget;
        using var registration = budget?.Track(inner);
        try
        {
            if (plan.AffectedRowsStrategy == MySqlAffectedRowsStrategy.ConditionalAppliedFlag)
            { using var reader = inner.ExecuteReader(); return ReadAppliedFlag(reader); }
            var result = inner.ExecuteNonQuery();
            return plan.AffectedRowsStrategy == MySqlAffectedRowsStrategy.NormalizeSingleUpsert ? 1 : result;
        }
        catch (DbException ex) { budget?.ThrowIfInterrupted(ex); throw; }
    }

    public override object? ExecuteScalar()
    {
        ApplyPlan(); var budget = connection.Budget;
        using var registration = budget?.Track(inner);
        try { return NormalizeScalar(inner.ExecuteScalar()); }
        catch (DbException ex) { budget?.ThrowIfInterrupted(ex); throw; }
    }

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        ApplyPlan(); var budget = connection.Budget; var registration = budget?.Track(inner);
        try { return new RelationalReader(inner.ExecuteReader(behavior), budget, registration); }
        catch (Exception ex)
        {
            registration?.Dispose();
            if (ex is DbException) budget?.ThrowIfInterrupted(ex);
            throw;
        }
    }

    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        var plan = ApplyPlan(); var budget = connection.Budget;
        using var registration = budget?.Track(inner);
        try
        {
            if (plan.AffectedRowsStrategy == MySqlAffectedRowsStrategy.ConditionalAppliedFlag)
            {
                await using var reader = await inner.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                return await ReadAppliedFlagAsync(reader, cancellationToken).ConfigureAwait(false);
            }
            var result = await inner.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return plan.AffectedRowsStrategy == MySqlAffectedRowsStrategy.NormalizeSingleUpsert ? 1 : result;
        }
        catch (DbException ex) { budget?.ThrowIfInterrupted(ex); throw; }
    }

    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        ApplyPlan(); var budget = connection.Budget;
        using var registration = budget?.Track(inner);
        try { return NormalizeScalar(await inner.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)); }
        catch (DbException ex) { budget?.ThrowIfInterrupted(ex); throw; }
    }

    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
    {
        ApplyPlan(); var budget = connection.Budget; var registration = budget?.Track(inner);
        try { return new RelationalReader(await inner.ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false), budget, registration); }
        catch (Exception ex)
        {
            registration?.Dispose();
            if (ex is DbException) budget?.ThrowIfInterrupted(ex);
            throw;
        }
    }

    private MySqlSqlPlan ApplyPlan()
    {
        var plan = MySqlSqlDialect.GetPlan(_sql);
        ValidateBindings(plan.CommandText);
        inner.CommandText = plan.CommandText;
        return plan;
    }

    private void ValidateBindings(string sql)
    {
        for (var index = 0; index < sql.Length; index++)
        {
            var character = sql[index];
            if (character is '\'' or '"' or '`')
            {
                var quote = character;
                while (++index < sql.Length)
                {
                    if (sql[index] == '\\' && index + 1 < sql.Length) { index++; continue; }
                    if (sql[index] != quote) continue;
                    if (index + 1 < sql.Length && sql[index + 1] == quote) { index++; continue; }
                    break;
                }
                continue;
            }
            if (character == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            { while (index < sql.Length && sql[index] != '\n') index++; continue; }
            if (character == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                index += 2;
                while (index + 1 < sql.Length && !(sql[index] == '*' && sql[index + 1] == '/')) index++;
                index++; continue;
            }
            if (character != '@') continue;
            if (index + 1 < sql.Length && sql[index + 1] == '@')
            { index++; while (index + 1 < sql.Length && IsParameterCharacter(sql[index + 1])) index++; continue; }
            var start = index;
            while (index + 1 < sql.Length && IsParameterCharacter(sql[index + 1])) index++;
            if (start == index) continue;
            var name = sql[start..(index + 1)];
            if (name != "@observer_applied" && !_parameters.Contains(name))
                throw new InvalidOperationException("A database parameter was not supplied.");
        }
    }
    private static bool IsParameterCharacter(char value) => char.IsLetterOrDigit(value) || value == '_';
    internal static object? NormalizeScalar(object? value) => value switch
    {
        sbyte integer => (long)integer,
        byte integer => (long)integer,
        short integer => (long)integer,
        ushort integer => (long)integer,
        int integer => (long)integer,
        uint integer => (long)integer,
        ulong integer => checked((long)integer),
        decimal number when decimal.Truncate(number) == number && number >= long.MinValue && number <= long.MaxValue => checked((long)number),
        _ => value
    };

    private static int ReadAppliedFlag(DbDataReader reader)
    {
        int? applied = null;
        do
        {
            while (reader.Read())
                if (reader.FieldCount == 1 && reader.GetName(0) == "__observer_applied") applied = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
        } while (reader.NextResult());
        return applied is 0 or 1 ? applied.Value : throw new InvalidDataException("Database write outcome is missing.");
    }
    private static async Task<int> ReadAppliedFlagAsync(DbDataReader reader, CancellationToken token)
    {
        int? applied = null;
        do
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                if (reader.FieldCount == 1 && reader.GetName(0) == "__observer_applied") applied = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
        } while (await reader.NextResultAsync(token).ConfigureAwait(false));
        return applied is 0 or 1 ? applied.Value : throw new InvalidDataException("Database write outcome is missing.");
    }
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    public override async ValueTask DisposeAsync() { await inner.DisposeAsync().ConfigureAwait(false); GC.SuppressFinalize(this); }
}

internal sealed class RelationalParameterCollection(MySqlParameterCollection inner) : DbParameterCollection
{
    internal static string Name(string name) => name.StartsWith('$') ? "@" + name[1..] : name;
    internal DbParameter AddWithValue(string name, object value) => inner.AddWithValue(Name(name), value);
    public override int Count => inner.Count;
    public override object SyncRoot => ((ICollection)inner).SyncRoot;
    public override int Add(object value)
    { inner.Add(Adapt(value)); return inner.Count - 1; }
    public override void AddRange(Array values) { foreach (var value in values) Add(value!); }
    public override void Clear() => inner.Clear();
    public override bool Contains(object value) => inner.Contains(value);
    public override bool Contains(string value) => inner.Contains(Name(value));
    public override void CopyTo(Array array, int index) => ((ICollection)inner).CopyTo(array, index);
    public override IEnumerator GetEnumerator() => inner.GetEnumerator();
    public override int IndexOf(object value) => inner.IndexOf(value);
    public override int IndexOf(string parameterName) => inner.IndexOf(Name(parameterName));
    public override void Insert(int index, object value)
    { inner.Insert(index, Adapt(value)); }
    public override void Remove(object value) => inner.Remove(value);
    public override void RemoveAt(int index) => inner.RemoveAt(index);
    public override void RemoveAt(string parameterName) => inner.RemoveAt(Name(parameterName));
    protected override DbParameter GetParameter(int index) => inner[index];
    protected override DbParameter GetParameter(string parameterName) => inner[Name(parameterName)];
    protected override void SetParameter(int index, DbParameter value) => inner[index] = Adapt(value);
    protected override void SetParameter(string parameterName, DbParameter value) => inner[Name(parameterName)] = Adapt(value);
    private static MySqlParameter Adapt(object value)
    {
        if (value is MySqlParameter mysql) { mysql.ParameterName = Name(mysql.ParameterName); return mysql; }
        if (value is not DbParameter parameter) throw new ArgumentException("A database parameter is required.", nameof(value));
        var converted = new MySqlParameter
        {
            ParameterName = Name(parameter.ParameterName), Value = parameter.Value ?? DBNull.Value,
            Direction = parameter.Direction, IsNullable = parameter.IsNullable, Size = parameter.Size,
            Precision = parameter.Precision, Scale = parameter.Scale, SourceColumn = parameter.SourceColumn,
            SourceVersion = parameter.SourceVersion, SourceColumnNullMapping = parameter.SourceColumnNullMapping
        };
        // Legacy SQLite prepared parameters start with an empty string and are later assigned integers/blobs.
        // Retain provider inference for those parameters instead of freezing their initial String DbType.
        if (parameter is not Microsoft.Data.Sqlite.SqliteParameter) converted.DbType = parameter.DbType;
        return converted;
    }
}
