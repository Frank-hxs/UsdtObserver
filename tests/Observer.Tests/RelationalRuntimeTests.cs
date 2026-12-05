using System.Data;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class RelationalRuntimeTests
{
    [Fact]
    public void AddCopiesLegacyParameterAndRetainsDynamicValueTypeInference()
    {
        using var connection = Connection(); using var command = connection.CreateCommand();
        var source = new SqliteParameter("$value", "");
        Assert.Equal(0, command.Parameters.Add(source));
        var copied = Assert.IsType<MySqlParameter>(command.Parameters["$value"]);
        Assert.NotSame(source, copied); Assert.Equal("@value", copied.ParameterName);
        command.Parameters[0].Value = 123L;
        Assert.Equal(DbType.Int64, copied.DbType); Assert.Equal(123L, copied.Value);
        command.Parameters["$value"].Value = new byte[] { 1, 2 };
        Assert.Equal(DbType.Binary, copied.DbType);
    }

    [Fact]
    public void InsertCopiesMetadataAndNormalizesNamedLookup()
    {
        using var connection = Connection(); using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$first", 1);
        var source = new SqliteParameter("$inserted", "abc")
        { Size = 12, IsNullable = true, SourceColumn = "Name", SourceVersion = DataRowVersion.Original };
        command.Parameters.Insert(0, source);
        var copied = Assert.IsType<MySqlParameter>(command.Parameters["$inserted"]);
        Assert.Equal("@inserted", copied.ParameterName); Assert.Equal("abc", copied.Value);
        Assert.Equal(12, copied.Size); Assert.True(copied.IsNullable);
        Assert.Equal("Name", copied.SourceColumn); Assert.Equal(source.SourceVersion, copied.SourceVersion);
        Assert.Equal(0, command.Parameters.IndexOf("$inserted")); Assert.True(command.Parameters.Contains("@inserted"));
        command.Parameters.RemoveAt("$inserted"); Assert.Single(command.Parameters.Cast<object>());
    }

    [Fact]
    public void BothSetParameterOverloadsAdaptForeignProviderValues()
    {
        using var connection = Connection(); using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$first", 0);
        command.Parameters[0] = new SqliteParameter("$first", 9L);
        Assert.Equal(9L, command.Parameters["$first"].Value);
        command.Parameters["$first"] = new SqliteParameter("$first", "replacement");
        Assert.Equal("replacement", command.Parameters[0].Value);
        Assert.Equal("@first", command.Parameters[0].ParameterName);
        Assert.IsType<MySqlParameter>(command.Parameters[0]);
    }

    [Fact]
    public void MissingBusinessParameterFailsBeforeOpeningDatabase()
    {
        using var connection = Connection(); using var command = connection.CreateCommand();
        command.CommandText = "SELECT $missing";
        var error = Assert.Throws<InvalidOperationException>(() => command.ExecuteScalar());
        Assert.Equal("A database parameter was not supplied.", error.Message);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public void IntegralProviderWidthsNormalizeToTheLegacySigned64BitType()
    {
        object[] values = [(sbyte)1, (byte)1, (short)1, (ushort)1, 1, 1U, 1L, 1UL];
        Assert.All(values, value => Assert.Equal(1L, Assert.IsType<long>(RelationalCommand.NormalizeScalar(value))));
    }

    [Fact]
    public void UnsignedBoundaryIsCheckedAndCannotWrapIntoNegativeIds()
    {
        Assert.Equal(long.MaxValue, RelationalCommand.NormalizeScalar((ulong)long.MaxValue));
        Assert.Throws<OverflowException>(() => RelationalCommand.NormalizeScalar((ulong)long.MaxValue + 1));
    }

    [Fact]
    public void ExactIntegralDecimalConvertsWhileFractionAndLargeDecimalRemainExact()
    {
        Assert.Equal(42L, Assert.IsType<long>(RelationalCommand.NormalizeScalar(42.000m)));
        Assert.Equal(12.5m, Assert.IsType<decimal>(RelationalCommand.NormalizeScalar(12.5m)));
        Assert.Equal(decimal.MaxValue, Assert.IsType<decimal>(RelationalCommand.NormalizeScalar(decimal.MaxValue)));
        Assert.Equal(decimal.MinValue, Assert.IsType<decimal>(RelationalCommand.NormalizeScalar(decimal.MinValue)));
    }

    [Fact]
    public void RawAmountStringsAndNullRepresentationsAreNotCoerced()
    {
        var amount = new string('9', 78);
        Assert.Same(amount, RelationalCommand.NormalizeScalar(amount));
        Assert.Same(DBNull.Value, RelationalCommand.NormalizeScalar(DBNull.Value));
        Assert.Null(RelationalCommand.NormalizeScalar(null));
    }

    private static MySqlRelationalConnection Connection() => new(new MySqlTarget(RelationalStoreRole.Monitor,
        "unit_test", "Server=127.0.0.1;UserID=unit_test;Database=unit_test;SslMode=Required"));
}
