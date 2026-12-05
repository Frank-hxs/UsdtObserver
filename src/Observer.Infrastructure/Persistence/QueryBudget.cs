using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace Observer.Infrastructure;

/// <summary>A total query/read deadline. Registrations are joined before a connection can be reused.</summary>
public sealed class QueryBudget : IDisposable
{
    private readonly CancellationToken _caller;
    private readonly CancellationTokenSource _deadline;
    private readonly SqliteConnection? _sqlite;
    private readonly MySqlRelationalConnection? _mysql;
    private readonly QueryBudget? _previous;
    private readonly Stopwatch _timer = Stopwatch.StartNew();
    private readonly TimeSpan _readLimit;
    private bool _disposed;

    public QueryBudget(DbConnection connection, CancellationToken token, bool enforceReadLimit = true)
        : this(connection, token, enforceReadLimit ? TimeSpan.FromSeconds(3) : TimeSpan.Zero)
    {
    }

    /// <summary>A total query/read deadline; TimeSpan.Zero disables the wall-clock limit (caller token still applies).</summary>
    public QueryBudget(DbConnection connection, CancellationToken token, TimeSpan readLimit)
    {
        token.ThrowIfCancellationRequested();
        if (readLimit < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(readLimit));
        _readLimit = readLimit;
        _caller = token; _deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (readLimit > TimeSpan.Zero) _deadline.CancelAfter(readLimit);
        if (connection is SqliteConnection sqlite)
        {
            _sqlite = sqlite;
            SQLitePCL.raw.sqlite3_progress_handler(sqlite.Handle, 1000, _ => _deadline.IsCancellationRequested ||
                (_readLimit > TimeSpan.Zero && _timer.Elapsed >= _readLimit) ? 1 : 0, null);
        }
        else if (connection is MySqlRelationalConnection mysql)
        { _mysql = mysql; _previous = mysql.Budget; mysql.Budget = this; }
        else { _deadline.Dispose(); throw new NotSupportedException("Unsupported database connection."); }
    }

    internal IDisposable Track(DbCommand command)
    {
        ThrowIfInterrupted();
        return _deadline.Token.Register(static state =>
        {
            try { ((DbCommand)state!).Cancel(); }
            catch (Exception ex) when (ex is DbException or InvalidOperationException or ObjectDisposedException) { }
        }, command);
    }

    internal void ThrowIfInterrupted(Exception? inner = null)
    {
        if (_caller.IsCancellationRequested) throw new OperationCanceledException("Database query was cancelled.", inner, _caller);
        if (_deadline.IsCancellationRequested || (_readLimit > TimeSpan.Zero && _timer.Elapsed >= _readLimit))
            throw new TimeoutException("Database query exceeded its time limit.", inner);
    }

    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        if (_sqlite != null) SQLitePCL.raw.sqlite3_progress_handler(_sqlite.Handle, 0, null, null);
        if (_mysql != null && ReferenceEquals(_mysql.Budget, this)) _mysql.Budget = _previous;
        _deadline.Dispose();
    }
}
