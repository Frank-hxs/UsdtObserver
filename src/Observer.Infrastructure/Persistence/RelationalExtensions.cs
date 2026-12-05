using System.Data.Common;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace Observer.Infrastructure;

public static class RelationalExtensions
{
    public static DbParameter AddWithValue(this DbParameterCollection parameters, string name, object? value) => parameters switch
    {
        RelationalParameterCollection wrapped => wrapped.AddWithValue(name, value ?? DBNull.Value),
        SqliteParameterCollection sqlite => sqlite.AddWithValue(name, value ?? DBNull.Value),
        MySqlParameterCollection mysql => mysql.AddWithValue(RelationalParameterCollection.Name(name), value ?? DBNull.Value),
        _ => throw new NotSupportedException("Unsupported database parameter collection.")
    };

    public static DbTransaction BeginTransaction(this DbConnection connection, bool deferred) => connection switch
    {
        MySqlRelationalConnection mysql => mysql.Begin(deferred),
        SqliteConnection sqlite => sqlite.BeginTransaction(deferred),
        _ => connection.BeginTransaction()
    };

    public static void BackupDatabase(this DbConnection source, SqliteConnection target)
    {
        if (source is SqliteConnection sqlite) sqlite.BackupDatabase(target);
        else MySqlSnapshot.Copy(source, target);
    }
}
