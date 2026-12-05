using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed class MySqlTarget(RelationalStoreRole role, string databaseName, string connectionString)
{
    public RelationalStoreRole Role { get; } = role;
    public string DatabaseName { get; } = databaseName;
    /// <summary>Sensitive provider connection string. Never include it in diagnostics.</summary>
    [JsonIgnore]
    public string ConnectionString { get; } = connectionString;
    public override string ToString() => $"MySQL {Role}: {DatabaseName}";
}

public static class StorageRegistry
{
    private static readonly ConcurrentDictionary<string, MySqlTarget> Targets = new(StringComparer.OrdinalIgnoreCase);
    public static void Register(string logicalPath, MySqlTarget target)
    { ArgumentNullException.ThrowIfNull(target); Targets[Path.GetFullPath(logicalPath)] = target; }
    public static bool TryGet(string logicalPath, [NotNullWhen(true)] out MySqlTarget? target) => Targets.TryGetValue(Path.GetFullPath(logicalPath), out target);
    public static bool IsMySql(string logicalPath) => TryGet(logicalPath, out _);
    public static bool Remove(string logicalPath) => Targets.TryRemove(Path.GetFullPath(logicalPath), out _);
    public static void Clear() => Targets.Clear();
}

public static class RelationalConnection
{
    public static DbConnection Open(string logicalPath, string sqliteConnectionString)
    {
        DbConnection connection = StorageRegistry.TryGet(logicalPath, out var target)
            ? new MySqlRelationalConnection(target) : new SqliteConnection(sqliteConnectionString);
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    public static bool TryGetTarget(DbConnection connection, [NotNullWhen(true)] out MySqlTarget? target)
    { target = (connection as MySqlRelationalConnection)?.Target; return target != null; }
    public static bool IsMySqlConnection(DbConnection connection) => connection is MySqlRelationalConnection;
    public static DbConnection Unwrap(DbConnection connection) => connection is MySqlRelationalConnection wrapped ? wrapped.Inner : connection;
}

internal sealed class MySqlRelationalConnection : DbConnection
{
    internal MySqlConnection Inner { get; }
    internal MySqlTarget Target { get; }
    internal QueryBudget? Budget { get; set; }
    private readonly string _writerLock;

    public MySqlRelationalConnection(MySqlTarget target)
    {
        Target = target;
        var options = new MySqlConnectionStringBuilder(target.ConnectionString)
        {
            Database = target.DatabaseName, AllowUserVariables = true, UseAffectedRows = true,
            IgnoreCommandTransaction = false, ConnectionReset = true
        };
        Inner = new(options.ConnectionString);
        _writerLock = "usdtobs:writer:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.DatabaseName)))[..40];
    }
    [AllowNull] public override string ConnectionString { get => Inner.ConnectionString; set => Inner.ConnectionString = value; }
    public override string Database => Inner.Database;
    public override string DataSource => Inner.DataSource;
    public override string ServerVersion => Inner.ServerVersion;
    public override ConnectionState State => Inner.State;
    public override int ConnectionTimeout => Inner.ConnectionTimeout;
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException("A storage connection has a fixed database role.");
    public override void Open() { Inner.Open(); ConfigureSession(); }
    public override async Task OpenAsync(CancellationToken cancellationToken)
    { await Inner.OpenAsync(cancellationToken).ConfigureAwait(false); ConfigureSession(); }
    public override void Close() => Inner.Close();
    protected override DbCommand CreateDbCommand() => new RelationalCommand(this, Inner.CreateCommand());
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => Begin(deferred: false, isolationLevel);

    internal DbTransaction Begin(bool deferred, IsolationLevel isolation = IsolationLevel.Unspecified)
    {
        if (deferred) return new RelationalTransaction(this, Inner.BeginTransaction(IsolationLevel.RepeatableRead, isReadOnly: true), ownsWriter: false);
        return TryBeginWriter(5, isolation) ?? throw new TimeoutException("Database writer lock timed out.");
    }

    internal DbTransaction? TryBeginWriter(int waitSeconds, IsolationLevel isolation = IsolationLevel.Unspecified)
    {
        using (var command = Inner.CreateCommand())
        {
            command.CommandText = "SELECT GET_LOCK(@name,@wait)"; command.Parameters.AddWithValue("@name", _writerLock);
            command.Parameters.AddWithValue("@wait", waitSeconds);
            if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 1) return null;
        }
        try { return new RelationalTransaction(this, Inner.BeginTransaction(isolation == IsolationLevel.Unspecified ? IsolationLevel.RepeatableRead : isolation), ownsWriter: true); }
        catch { ReleaseWriter(); throw; }
    }

    internal void ReleaseWriter()
    {
        try
        {
            if (Inner.State != ConnectionState.Open) return;
            using var command = Inner.CreateCommand(); command.CommandText = "SELECT RELEASE_LOCK(@name)";
            command.Parameters.AddWithValue("@name", _writerLock); command.ExecuteScalar();
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // A connection whose lock state is unknown must not return to the pool.
            try { MySqlConnection.ClearPool(Inner); Inner.Close(); }
            catch (Exception cleanup) when (cleanup is DbException or InvalidOperationException) { }
        }
    }

    private void ConfigureSession()
    {
        using var command = Inner.CreateCommand();
        command.CommandText = "SET SESSION sql_mode=IF(FIND_IN_SET('PIPES_AS_CONCAT',@@SESSION.sql_mode),@@SESSION.sql_mode,CONCAT(@@SESSION.sql_mode,',PIPES_AS_CONCAT')); SET SESSION time_zone='+00:00'";
        command.ExecuteNonQuery();
    }
    protected override void Dispose(bool disposing) { if (disposing) Inner.Dispose(); base.Dispose(disposing); }
    public override async ValueTask DisposeAsync() { await Inner.DisposeAsync().ConfigureAwait(false); GC.SuppressFinalize(this); }
}

internal sealed class RelationalTransaction(MySqlRelationalConnection connection, MySqlTransaction inner, bool ownsWriter) : DbTransaction
{
    private bool _finished;
    internal MySqlTransaction Inner { get; } = inner;
    protected override DbConnection DbConnection => connection;
    public override IsolationLevel IsolationLevel => Inner.IsolationLevel;
    public override void Commit() { try { Inner.Commit(); } finally { Finish(); } }
    public override void Rollback() { try { Inner.Rollback(); } finally { Finish(); } }
    private void Finish() { if (_finished) return; _finished = true; if (ownsWriter) connection.ReleaseWriter(); }
    protected override void Dispose(bool disposing)
    { if (disposing) { try { Inner.Dispose(); } finally { Finish(); } } base.Dispose(disposing); }
    public override async ValueTask DisposeAsync()
    { try { await Inner.DisposeAsync().ConfigureAwait(false); } finally { Finish(); } GC.SuppressFinalize(this); }
}
