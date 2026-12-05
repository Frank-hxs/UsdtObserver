using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private readonly string _connection;
    public string DatabasePath => Path.GetFullPath(new SqliteConnectionStringBuilder(_connection).DataSource);
    public long SessionStartUtc { get; private set; }
    public void BeginLiveSession(long startedUtc)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(startedUtc);
        SessionStartUtc = Math.Max(SessionStartUtc, startedUtc);
    }
    private readonly SemaphoreSlim _writer = new(1, 1);
    public ObserverStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connection = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 5 }.ToString();
    }
    private DbConnection Open()
    {
        if (StorageRegistry.IsMySql(DatabasePath)) return RelationalConnection.Open(DatabasePath, _connection);
        var c = new SqliteConnection(_connection);
        try
        {
            c.Open();
            using var cmd = c.CreateCommand(); cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA synchronous=FULL;"; cmd.ExecuteNonQuery();
            return c;
        }
        catch
        {
            // A connection that failed setup must not remain alive in the pool.
            SqliteConnection.ClearPool(c); c.Dispose(); throw;
        }
    }
    public void ValidateIntegrity()
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        if (RelationalConnection.IsMySqlConnection(c))
        {
            MySqlSchema.VerifyManagedStructure((MySqlConnector.MySqlConnection)RelationalConnection.Unwrap(c), RelationalStoreRole.Monitor);
            return;
        }
        cmd.CommandText = "PRAGMA quick_check";
        using (var rows = cmd.ExecuteReader())
        {
            if (!rows.Read() || rows.GetString(0) != "ok" || rows.Read())
                throw new InvalidDataException("本地数据库一致性检查未通过，已停止启动；请保留数据与备份");
        }
        cmd.CommandText = "PRAGMA foreign_key_check";
        using var foreignKeys = cmd.ExecuteReader();
        if (foreignKeys.Read()) throw new InvalidDataException("本地数据库关联检查未通过，已停止启动；请保留数据与备份");
    }
    public void Initialize()
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        if (RelationalConnection.IsMySqlConnection(c))
        {
            MySqlSchema.Initialize((MySqlConnector.MySqlConnection)RelationalConnection.Unwrap(c), RelationalStoreRole.Monitor);
            cmd.CommandText = "INSERT INTO Settings VALUES('CanonicalRevision','0') ON CONFLICT(Key) DO NOTHING";
            cmd.ExecuteNonQuery();
            return;
        }
        cmd.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version > 13) throw new InvalidDataException("数据库版本比当前程序新，禁止写入");
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS Monitors(Id TEXT PRIMARY KEY, Config TEXT NOT NULL, Height INTEGER NOT NULL DEFAULT -1, Hash TEXT NOT NULL DEFAULT '', TimeUtc INTEGER NOT NULL DEFAULT 0, AnchorUtc INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS Events(Id INTEGER PRIMARY KEY, EventKey TEXT NOT NULL UNIQUE, MonitorId TEXT NOT NULL REFERENCES Monitors(Id), Height INTEGER NOT NULL, BlockHash TEXT NOT NULL, TxHash TEXT NOT NULL, Ordinal INTEGER NOT NULL, Sender TEXT NOT NULL, Recipient TEXT NOT NULL, Amount TEXT NOT NULL, TimeUtc INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_events_sender ON Events(MonitorId,Sender,Height,Ordinal,Id);
            CREATE INDEX IF NOT EXISTS ix_events_recipient ON Events(MonitorId,Recipient,Height,Ordinal,Id);
            CREATE INDEX IF NOT EXISTS ix_events_page ON Events(Id DESC);
            CREATE INDEX IF NOT EXISTS ix_events_sender_time ON Events(MonitorId,Sender,TimeUtc,Height);
            CREATE TABLE IF NOT EXISTS ObservedAddresses(MonitorId TEXT NOT NULL, Address TEXT NOT NULL, Suffix4 TEXT NOT NULL, PRIMARY KEY(MonitorId,Address));
            CREATE INDEX IF NOT EXISTS ix_observed_suffix ON ObservedAddresses(MonitorId,Suffix4,Address);
            CREATE TABLE IF NOT EXISTS ReorgAudit(Id INTEGER PRIMARY KEY,MonitorId TEXT NOT NULL,OldHeight INTEGER NOT NULL,OldHash TEXT NOT NULL,ChangedUtc INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS Notifications(DedupKey TEXT PRIMARY KEY, MonitorId TEXT NOT NULL, CreatedUtc INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS Settings(Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
        MigrateVersion2(c, version);
        MigrateVersion3(c, version);
        MigrateVersion4(c, version);
        MigrateVersion5(c, version);
        MigrateVersion6(c, version);
        MigrateVersion7(c, version);
        MigrateVersion8(c, version);
        MigrateVersion9(c, version);
        MigrateVersion10(c, version);
        MigrateVersion11(c, version);
        MigrateVersion12(c, version);
        MigrateVersion13(c, version);
    }
    public IReadOnlyList<MonitorConfig> Configs()
    {
        return ReadConfigurations(false);
    }
    public async Task AddAsync(MonitorConfig config)
    {
        await AddWatchAsync(config);
    }
    public async Task UpdateWatchAsync(MonitorConfig config)
    {
        await _writer.WaitAsync();
        try
        {
            using var c = Open(); using var transaction = c.BeginTransaction(); using var cmd = c.CreateCommand(); cmd.Transaction = transaction;
            cmd.CommandText = "SELECT m.Config FROM Monitors m JOIN CaptureBindings b ON b.WatchId=m.Id WHERE m.Id=$id"; cmd.Parameters.AddWithValue("$id", config.Id);
            var serialized = (string?)cmd.ExecuteScalar() ?? throw new InvalidOperationException("监控不存在");
            var original = JsonSerializer.Deserialize<MonitorConfig>(ConfigProtection.Unprotect(serialized))!;
            if (!SameObservation(original, config) && HasHistory(c, transaction, config.Id))
                throw new InvalidOperationException("已有扫描证据的任务不能更换观察范围，请新建监控任务");
            cmd.CommandText = "UPDATE Monitors SET Config=$config WHERE Id=$id";
            cmd.Parameters.AddWithValue("$config", ConfigJson(config)); cmd.ExecuteNonQuery();
            var captureId = EnsureCapture(c, transaction, config);
            using var binding = c.CreateCommand(); binding.Transaction = transaction; binding.CommandText = "UPDATE CaptureBindings SET CaptureId=$capture WHERE WatchId=$watch";
            binding.Parameters.AddWithValue("$capture", captureId); binding.Parameters.AddWithValue("$watch", config.Id); binding.ExecuteNonQuery();
            transaction.Commit();
        }
        finally { _writer.Release(); }
    }
    public ScanPosition Position(string id)
        => WatchPosition(id);

    private ScanPosition RawPosition(string id)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT Height,Hash,TimeUtc,AnchorUtc FROM Monitors WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id); using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("监控不存在");
        return new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3));
    }
    public Task CommitAsync(MonitorConfig config, BlockBatch block, CancellationToken ct) => CommitSharedAsync(config, block, ct);

    internal async Task<ScanPosition> SetSessionBlockParentAsync(string captureId, ScanPosition prior, BlockHeader parent, CancellationToken token)
    {
        if (SessionStartUtc <= 0 || parent.TimeUtc >= SessionStartUtc || parent.Height < prior.Height)
            throw new InvalidOperationException("会话起点不属于跳过的区间");
        await _writer.WaitAsync(token);
        try
        {
            using var db = Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = """
                UPDATE Monitors SET Height=$height,Hash=$hash,TimeUtc=$time,AnchorUtc=0
                WHERE Id=$id AND Height=$oldHeight AND Hash=$oldHash AND TimeUtc<$start
                """;
            cmd.Parameters.AddWithValue("$height", parent.Height); cmd.Parameters.AddWithValue("$hash", parent.Hash);
            cmd.Parameters.AddWithValue("$time", parent.TimeUtc); cmd.Parameters.AddWithValue("$id", captureId);
            cmd.Parameters.AddWithValue("$oldHeight", prior.Height); cmd.Parameters.AddWithValue("$oldHash", prior.Hash);
            cmd.Parameters.AddWithValue("$start", SessionStartUtc); token.ThrowIfCancellationRequested();
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("扫描位置已改变，请重新读取");
            return new(parent.Height, parent.Hash, parent.TimeUtc, 0);
        }
        finally { _writer.Release(); }
    }

    private async Task CommitRawAsync(MonitorConfig config, BlockBatch block, CancellationToken ct)
    {
        if (block.TimeUtc < SessionStartUtc) throw new InvalidDataException("区块时间早于本次启动");
        await _writer.WaitAsync(ct);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            using var read = c.CreateCommand(); read.Transaction = tx;
            read.CommandText = "SELECT Height,Hash,TimeUtc,AnchorUtc,Config FROM Monitors WHERE Id=$id"; read.Parameters.AddWithValue("$id", config.Id);
            ScanPosition pos;
            using (var r = read.ExecuteReader())
            {
                if (!r.Read()) throw new InvalidOperationException();
                pos = new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetInt64(3));
                var current = JsonSerializer.Deserialize<MonitorConfig>(ConfigProtection.Unprotect(r.GetString(4)))!;
                if (!SameObservation(current, config)) throw new InvalidOperationException("观察配置已改变，丢弃旧配置的在途批次");
            }
            if (block.Height != (pos.Height < 0 ? config.StartBlock : pos.Height + 1)) throw new InvalidDataException("非连续区块，禁止推进进度");
            if (pos.Height >= 0 && (!string.Equals(pos.Hash, block.ParentHash, StringComparison.OrdinalIgnoreCase) || block.TimeUtc < pos.TimeUtc)) throw new InvalidDataException("区块父哈希或时间异常，需要重验");
            var anchor = pos.AnchorUtc == 0 ? block.TimeUtc : pos.AnchorUtc;
            using var insert = c.CreateCommand(); insert.Transaction = tx;
            insert.CommandText = "INSERT INTO Events(EventKey,MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex) VALUES($key,$monitor,$height,$hash,$tx,$ordinal,$from,$to,$amount,$time,$txIndex) ON CONFLICT(EventKey) DO NOTHING";
            foreach (var name in new[] { "$key", "$monitor", "$height", "$hash", "$tx", "$ordinal", "$from", "$to", "$amount", "$time", "$txIndex" }) insert.Parameters.Add(new SqliteParameter(name, ""));
            insert.Prepare();
            foreach (var e in block.Events)
            {
                ct.ThrowIfCancellationRequested();
                if (e.MonitorId != config.Id || e.Height != block.Height || e.BlockHash != block.Hash || e.TimeUtc != block.TimeUtc || e.Ordinal < 0 || e.TxIndex < -1) throw new InvalidDataException("事件区块或顺序不匹配");
                var amount = Amount.Parse(e.RawAmount);
                object[] values = [e.Key, config.Id, e.Height, e.BlockHash, e.TxHash, e.Ordinal, e.From, e.To, amount.ToString(CultureInfo.InvariantCulture), e.TimeUtc, e.TxIndex];
                for (var i = 0; i < values.Length; i++) insert.Parameters[i].Value = values[i];
                if (insert.ExecuteNonQuery() == 0) VerifyDuplicate(c, tx, e, amount.ToString(CultureInfo.InvariantCulture));
                using var addressInsert = c.CreateCommand(); addressInsert.Transaction = tx;
                addressInsert.CommandText = "INSERT OR IGNORE INTO ObservedAddresses VALUES($m,$a,$s); INSERT OR IGNORE INTO ObservedAddresses VALUES($m,$b,$t);";
                addressInsert.Parameters.AddWithValue("$m", config.Id); addressInsert.Parameters.AddWithValue("$a", e.From); addressInsert.Parameters.AddWithValue("$s", e.From[^4..]); addressInsert.Parameters.AddWithValue("$b", e.To); addressInsert.Parameters.AddWithValue("$t", e.To[^4..]); addressInsert.ExecuteNonQuery();
                if (e.From == config.Address && amount > 0) anchor = Math.Max(anchor, e.TimeUtc);
            }
            using var update = c.CreateCommand(); update.Transaction = tx;
            update.CommandText = "UPDATE Monitors SET Height=$height,Hash=$hash,TimeUtc=$time,AnchorUtc=$anchor WHERE Id=$id";
            update.Parameters.AddWithValue("$height", block.Height); update.Parameters.AddWithValue("$hash", block.Hash); update.Parameters.AddWithValue("$time", block.TimeUtc); update.Parameters.AddWithValue("$anchor", anchor); update.Parameters.AddWithValue("$id", config.Id); update.ExecuteNonQuery();
            using var header = c.CreateCommand(); header.Transaction = tx;
            header.CommandText = "INSERT INTO ScannedBlocks(MonitorId,Height,Hash,ParentHash,TimeUtc,AnchorUtc) VALUES($m,$h,$hash,$parent,$time,$anchor) ON CONFLICT(MonitorId,Height) DO UPDATE SET AnchorUtc=excluded.AnchorUtc WHERE ScannedBlocks.Hash=excluded.Hash AND ScannedBlocks.ParentHash=excluded.ParentHash AND ScannedBlocks.TimeUtc=excluded.TimeUtc";
            header.Parameters.AddWithValue("$m", config.Id); header.Parameters.AddWithValue("$h", block.Height); header.Parameters.AddWithValue("$hash", block.Hash); header.Parameters.AddWithValue("$parent", block.ParentHash); header.Parameters.AddWithValue("$time", block.TimeUtc); header.Parameters.AddWithValue("$anchor", anchor);
            if (header.ExecuteNonQuery() != 1) throw new InvalidDataException("缓存区块与重新校验的区块不一致");
            QueueTransferAlerts(c, tx, config.Id, block.TimeUtc, block.TimeUtc, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            tx.Commit();
        }
        finally { _writer.Release(); }
    }
    public async Task ResetAsync(string id, CancellationToken ct)
    {
        await RollbackAsync(id, null, Position(id).Hash, ct);
    }
    public bool AutoStart
    {
        get { using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT Value FROM Settings WHERE Key='AutoStart'"; return (string?)cmd.ExecuteScalar() == "true"; }
    }
    public async Task SetAutoStartAsync(bool value)
    {
        await _writer.WaitAsync();
        try { using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "INSERT INTO Settings VALUES('AutoStart',$v) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value"; cmd.Parameters.AddWithValue("$v", value ? "true" : "false"); cmd.ExecuteNonQuery(); }
        finally { _writer.Release(); }
    }
    public async Task BackupAsync(string path)
    {
        await _writer.WaitAsync();
        try { using var source = Open(); using var target = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()); target.Open(); source.BackupDatabase(target); }
        finally { _writer.Release(); }
    }
}
