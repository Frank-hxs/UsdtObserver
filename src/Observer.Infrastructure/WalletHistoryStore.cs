using System.Data.Common;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

internal sealed record WalletHistoryCursor(long FromUtc, long ToUtc, string Fingerprint, string SourceStamp, long Revision);

/// <summary>Public, confirmed TRON USDT transfers. A cursor advances in the same transaction as its receipt events.</summary>
public sealed partial class WalletHistoryStore
{
    private readonly RelationalStoreRole _role;
    private WalletHistoryStore? _directJournal;
    private WalletHistoryStore Journal => _directJournal ?? throw new InvalidOperationException();
    public string DirectDatabaseName => Journal.DatabaseName;
    private readonly string? _mysql;
    private readonly string? _sqlite;
    private readonly bool _nameConflict;
    private readonly SemaphoreSlim _setup = new(1, 1);
    private volatile bool _ready;
    public string DatabaseName { get; }

    public static WalletHistoryStore? ForMainWallets(string vaultPath)
    {
        if (!StorageRegistry.TryGet(vaultPath, out var target) || target.Role != RelationalStoreRole.PlainVault
            || !WalletShardRegistry.TryGetByVault(vaultPath, out var registration)) return null;
        var options = registration.Options;
        var name = MySqlWalletLayout.GetWalletHistoryDatabase(options);
        bool conflict = MySqlWalletLayout.EnumerateTargets(options).Any(t => string.Equals(t.Database, name, StringComparison.OrdinalIgnoreCase))
            || string.Equals(name, MySqlWalletLayout.GetMainWalletDatabase(options), StringComparison.OrdinalIgnoreCase);
        var direct = MySqlWalletLayout.GetDirectPaymentsDatabase(options);
        bool directConflict = MySqlWalletLayout.EnumerateTargets(options).Any(t => string.Equals(t.Database, direct, StringComparison.OrdinalIgnoreCase))
            || string.Equals(direct, MySqlWalletLayout.GetMainWalletDatabase(options), StringComparison.OrdinalIgnoreCase)
            || string.Equals(direct, name, StringComparison.OrdinalIgnoreCase);
        return new WalletHistoryStore(target.ConnectionString, name, conflict, RelationalStoreRole.WalletHistory)
        {
            _directJournal = new WalletHistoryStore(target.ConnectionString, direct, directConflict, RelationalStoreRole.DirectPayments)
        };
    }

    private WalletHistoryStore(string connection, string database, bool conflict, RelationalStoreRole role)
    {
        DatabaseName = database;
        _nameConflict = conflict;
        _role = role;
        _mysql = new MySqlConnectionStringBuilder(connection)
        {
            Database = database, DefaultCommandTimeout = 15, ConnectionTimeout = 5, UseAffectedRows = true
        }.ConnectionString;
    }

    // Explicit SQLite fixture for offline tests. Production uses the configured MySQL connection.
    internal WalletHistoryStore(string fixtureFile) : this(fixtureFile, RelationalStoreRole.WalletHistory)
    {
        _directJournal = new WalletHistoryStore(fixtureFile + ".payments", RelationalStoreRole.DirectPayments);
    }

    private WalletHistoryStore(string fixtureFile, RelationalStoreRole role)
    {
        _role = role;
        DatabaseName = Path.GetFileName(fixtureFile);
        _sqlite = new SqliteConnectionStringBuilder { DataSource = fixtureFile, Pooling = false }.ToString();
    }

    private async Task<DbConnection> OpenAsync(CancellationToken token)
    {
        if (_nameConflict) throw new InvalidDataException("转账记录库与现有数据库重名");
        if (!_ready)
        {
            await _setup.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!_ready)
                {
                    if (_mysql != null) await InitializeMySqlAsync(_mysql, token).ConfigureAwait(false);
                    else
                    {
                        using var local = new SqliteConnection(_sqlite);
                        local.Open();
                        using var check = local.CreateCommand(); check.CommandText = "PRAGMA user_version";
                        if (Convert.ToInt64(check.ExecuteScalar()) == 0)
                        {
                            using var tx = local.BeginTransaction();
                            MySqlSchema.CreateLegacySchema(local, tx, _role);
                            tx.Commit();
                        }
                    }
                    _ready = true;
                }
            }
            finally { _setup.Release(); }
        }
        DbConnection db = _mysql != null ? new MySqlConnection(_mysql) : new SqliteConnection(_sqlite);
        try { await db.OpenAsync(token).ConfigureAwait(false); return db; }
        catch { await db.DisposeAsync(); throw; }
    }

    private async Task InitializeMySqlAsync(string connectionString, CancellationToken token)
    {
        using var db = new MySqlConnection(connectionString);
        try { await db.OpenAsync(token).ConfigureAwait(false); }
        catch (MySqlException ex) when (ex.Number == 1049)
        {
            using var server = new MySqlConnection(new MySqlConnectionStringBuilder(connectionString) { Database = "" }.ConnectionString);
            await server.OpenAsync(token).ConfigureAwait(false);
            using var create = server.CreateCommand();
            create.CommandText = "CREATE DATABASE IF NOT EXISTS " + MySqlSchema.Quote(DatabaseName) + " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
            await create.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            await db.OpenAsync(token).ConfigureAwait(false);
        }
        MySqlSchema.Initialize(db, _role, token);
    }

    public async Task<IReadOnlyList<WalletTransferEntry>> ReadPageAsync(WalletTransferKey before, int take, CancellationToken token)
    {
        await using var db = await OpenAsync(token).ConfigureAwait(false);
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT Id,TimeUtc,OwnerAddress,Recipient,RawAmount,TxHash,LogIndex,Height FROM WalletOutgoings
            WHERE TimeUtc < @time OR (TimeUtc = @time AND Id < @id)
            ORDER BY TimeUtc DESC,Id DESC LIMIT @take
            """;
        query.Parameters.AddWithValue("@time", before.TimeUtc); query.Parameters.AddWithValue("@id", before.Id);
        query.Parameters.AddWithValue("@take", Math.Clamp(take, 1, 101));
        using var reader = await query.ExecuteReaderAsync(token).ConfigureAwait(false);
        List<WalletTransferEntry> rows = [];
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            rows.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), checked((int)reader.GetInt64(6)), reader.GetInt64(7)));
        return rows;
    }

    internal async Task<WalletHistoryCursor> ReadCursorAsync(MainWalletEntry wallet, CancellationToken token)
    {
        await using var db = await OpenAsync(token).ConfigureAwait(false);
        using var query = db.CreateCommand();
        query.CommandText = "SELECT FromUtc,ToUtc,Fingerprint,SourceStamp,Revision FROM WalletHistoryCursors WHERE OwnerAddress=@owner";
        query.Parameters.AddWithValue("@owner", wallet.Address);
        using var reader = await query.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await reader.ReadAsync(token).ConfigureAwait(false)
            ? new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4))
            : new(wallet.ImportedUtc, 0, "", "", 0);
    }

    internal async Task<bool> CommitPageAsync(MainWalletEntry wallet, WalletHistoryCursor expected, WalletHistoryCursor next,
        IReadOnlyList<Transfer> events, CancellationToken token)
    {
        await using var db = await OpenAsync(token).ConfigureAwait(false);
        await using var tx = await db.BeginTransactionAsync(token).ConfigureAwait(false);
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "INSERT INTO WalletHistoryCursors(OwnerAddress,FromUtc,ToUtc,Fingerprint,SourceStamp,Revision) VALUES(@owner,@start,0,'','',0)"
            + (_mysql != null ? " ON DUPLICATE KEY UPDATE OwnerAddress=OwnerAddress" : " ON CONFLICT(OwnerAddress) DO NOTHING");
        command.Parameters.AddWithValue("@owner", wallet.Address);
        command.Parameters.AddWithValue("@start", wallet.ImportedUtc);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        command.Parameters.Clear();
        command.CommandText = """
            UPDATE WalletHistoryCursors SET FromUtc=@fromTime,ToUtc=@toTime,Fingerprint=@fp,SourceStamp=@source,Revision=Revision+1
            WHERE OwnerAddress=@owner AND Revision=@revision
            """;
        command.Parameters.AddWithValue("@fromTime", next.FromUtc); command.Parameters.AddWithValue("@toTime", next.ToUtc);
        command.Parameters.AddWithValue("@fp", next.Fingerprint); command.Parameters.AddWithValue("@source", next.SourceStamp);
        command.Parameters.AddWithValue("@owner", wallet.Address); command.Parameters.AddWithValue("@revision", expected.Revision);
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1) return false;

        command.CommandText = """
            INSERT INTO WalletOutgoings(OwnerAddress,Recipient,TxHash,LogIndex,RawAmount,Height,BlockHash,TimeUtc)
            VALUES(@owner,@recipient,@hash,@idx,@amount,@height,@block,@time)
            """ + (_mysql != null ? " ON DUPLICATE KEY UPDATE Id=Id" : " ON CONFLICT(TxHash,LogIndex) DO NOTHING");
        foreach (var item in events)
        {
            if (item.From != wallet.Address || item.TimeUtc < wallet.ImportedUtc || item.Ordinal < 0)
                throw new InvalidDataException("回执与主钱包转出记录不一致");
            command.Parameters.Clear();
            command.Parameters.AddWithValue("@owner", item.From); command.Parameters.AddWithValue("@recipient", item.To);
            command.Parameters.AddWithValue("@hash", item.TxHash.ToLowerInvariant()); command.Parameters.AddWithValue("@idx", item.Ordinal);
            command.Parameters.AddWithValue("@amount", item.RawAmount); command.Parameters.AddWithValue("@height", item.Height);
            command.Parameters.AddWithValue("@block", item.BlockHash); command.Parameters.AddWithValue("@time", item.TimeUtc);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        await tx.CommitAsync(token).ConfigureAwait(false);
        return true;
    }
}
