using System.Collections;
using System.Data;
using System.Data.Common;
using System.Globalization;

namespace Observer.Infrastructure;

internal sealed class RelationalReader(DbDataReader inner, QueryBudget? budget, IDisposable? registration) : DbDataReader
{
    private IDisposable? _registration = registration;
    public override int Depth => inner.Depth;
    public override int FieldCount => inner.FieldCount;
    public override bool HasRows => inner.HasRows;
    public override bool IsClosed => inner.IsClosed;
    public override int RecordsAffected => inner.RecordsAffected;
    public override object this[int ordinal] => GetValue(ordinal);
    public override object this[string name] => GetValue(GetOrdinal(name));
    public override bool GetBoolean(int ordinal) => Convert.ToBoolean(GetValue(ordinal), CultureInfo.InvariantCulture);
    public override byte GetByte(int ordinal) => Convert.ToByte(GetValue(ordinal), CultureInfo.InvariantCulture);
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
    public override char GetChar(int ordinal) => inner.GetChar(ordinal);
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
    public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
    public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
    public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
    public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);
    public override Type GetFieldType(int ordinal)
    {
        var type = inner.GetFieldType(ordinal);
        return type == typeof(sbyte) || type == typeof(byte) || type == typeof(short) || type == typeof(ushort) ||
            type == typeof(int) || type == typeof(uint) || type == typeof(ulong) ? typeof(long) : type;
    }
    public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
    public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
    public override short GetInt16(int ordinal) => Convert.ToInt16(GetValue(ordinal), CultureInfo.InvariantCulture);
    public override int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal), CultureInfo.InvariantCulture);
    public override long GetInt64(int ordinal) => Convert.ToInt64(GetValue(ordinal), CultureInfo.InvariantCulture);
    public override string GetName(int ordinal) => inner.GetName(ordinal);
    public override int GetOrdinal(string name) => inner.GetOrdinal(name);
    public override string GetString(int ordinal) => inner.GetString(ordinal);
    public override object GetValue(int ordinal) => RelationalCommand.NormalizeScalar(inner.GetValue(ordinal))!;
    public override int GetValues(object[] values)
    {
        var count = inner.GetValues(values);
        for (var index = 0; index < count; index++) values[index] = RelationalCommand.NormalizeScalar(values[index])!;
        return count;
    }
    public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
    public override T GetFieldValue<T>(int ordinal)
    {
        if (typeof(T) == typeof(long)) return (T)(object)GetInt64(ordinal);
        if (typeof(T) == typeof(int)) return (T)(object)GetInt32(ordinal);
        return inner.GetFieldValue<T>(ordinal);
    }
    public override DataTable? GetSchemaTable() => inner.GetSchemaTable();
    public override bool Read()
    {
        budget?.ThrowIfInterrupted();
        try { return inner.Read(); }
        catch (DbException ex) { budget?.ThrowIfInterrupted(ex); throw; }
    }
    public override bool NextResult()
    {
        budget?.ThrowIfInterrupted();
        try { return inner.NextResult(); }
        catch (DbException ex) { budget?.ThrowIfInterrupted(ex); throw; }
    }
    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        budget?.ThrowIfInterrupted();
        try { return await inner.ReadAsync(cancellationToken).ConfigureAwait(false); }
        catch (DbException ex) { budget?.ThrowIfInterrupted(ex); throw; }
    }
    public override async Task<bool> NextResultAsync(CancellationToken cancellationToken)
    {
        budget?.ThrowIfInterrupted();
        try { return await inner.NextResultAsync(cancellationToken).ConfigureAwait(false); }
        catch (DbException ex) { budget?.ThrowIfInterrupted(ex); throw; }
    }
    public override void Close()
    { try { Interlocked.Exchange(ref _registration, null)?.Dispose(); } finally { inner.Close(); } }
    protected override void Dispose(bool disposing)
    { if (disposing) { try { Interlocked.Exchange(ref _registration, null)?.Dispose(); } finally { inner.Dispose(); } } base.Dispose(disposing); }
    public override async ValueTask DisposeAsync()
    {
        try { Interlocked.Exchange(ref _registration, null)?.Dispose(); }
        finally { await inner.DisposeAsync().ConfigureAwait(false); }
        GC.SuppressFinalize(this);
    }
}
