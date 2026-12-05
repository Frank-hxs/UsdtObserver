using System.Data.Common;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private readonly ConcurrentDictionary<Chain, (long Head, long CheckedUtc)> _heads = new();
    private static string CaptureIdentity(MonitorConfig config) => "s_" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes($"{config.Chain}:{config.Contract}")), 0, 12).Replace('+', '-').Replace('/', '_');
    private static string ConfigJson(MonitorConfig config) => JsonSerializer.Serialize(config with { Endpoint = "", ApiKey = "" });
    private static MonitorConfig DecodeConfig(string json) => JsonSerializer.Deserialize<MonitorConfig>(ConfigProtection.Unprotect(json))!;

    public NodeConnection? Connection(Chain chain)
    {
        using var c = Open();
        return ReadConnection(c, null, chain);
    }

    public string? FirstWatchContract(Chain chain, CancellationToken token = default)
    {
        using var c = Open(); using var budget = new QueryBudget(c, token); using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT s.Contract FROM CaptureBindings b JOIN CaptureStreams s ON s.Id=b.CaptureId
            WHERE s.Chain=$chain ORDER BY b.WatchId LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$chain", (int)chain);
        return cmd.ExecuteScalar() as string;
    }

    private static NodeConnection? ReadConnection(DbConnection c, DbTransaction? tx, Chain chain)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT ProtectedConfig FROM NodeConnections WHERE Chain=$chain";
        cmd.Parameters.AddWithValue("$chain", (int)chain);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<NodeConnection>(ConfigProtection.Unprotect(json)) : null;
    }

    public async Task SaveConnectionAsync(NodeConnection connection)
    {
        await _writer.WaitAsync();
        try { using var c = Open(); SaveConnection(c, null, connection); _heads[connection.Chain] = (connection.LastHead, connection.CheckedUtc); }
        finally { _writer.Release(); }
    }
    private static void SaveConnection(DbConnection c, DbTransaction? tx, NodeConnection connection)
    {
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO NodeConnections VALUES($chain,$config) ON CONFLICT(Chain) DO UPDATE SET ProtectedConfig=excluded.ProtectedConfig";
        cmd.Parameters.AddWithValue("$chain", (int)connection.Chain); cmd.Parameters.AddWithValue("$config", ConfigProtection.Protect(JsonSerializer.Serialize(connection))); cmd.ExecuteNonQuery();
    }
    public void RememberHead(Chain chain, long head) => _heads[chain] = (head, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    public long? RecentHead(Chain chain)
    {
        if (_heads.TryGetValue(chain, out var cached) && cached.CheckedUtc >= DateTimeOffset.UtcNow.AddSeconds(-60).ToUnixTimeMilliseconds()) return cached.Head;
        var connection = Connection(chain);
        return connection is { CheckedUtc: > 0 } && connection.CheckedUtc >= DateTimeOffset.UtcNow.AddSeconds(-60).ToUnixTimeMilliseconds() ? connection.LastHead : null;
    }
    private IReadOnlyList<MonitorConfig> ReadConfigurations(bool captures)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = captures ? "SELECT m.Config FROM Monitors m JOIN CaptureStreams s ON s.Id=m.Id" : "SELECT m.Config FROM Monitors m JOIN CaptureBindings b ON b.WatchId=m.Id";
        using var r = cmd.ExecuteReader(); List<MonitorConfig> configs = [];
        while (r.Read()) configs.Add(DecodeConfig(r.GetString(0)));
        var sources = configs.Select(x => x.Chain).Distinct().ToDictionary(x => x, Connection);
        return configs.Select(x => sources[x.Chain] is { } node ? x with { Endpoint = node.Endpoint, ApiKey = node.ApiKey } : x).ToArray();
    }
    public IReadOnlyList<MonitorConfig> CaptureConfigs()
    {
        var watches = Configs().Where(x => x.Enabled).ToArray();
        var active = watches.Select(w => DataId(w.Id)).ToHashSet();
        return ReadConfigurations(true).Where(x => active.Contains(x.Id)).ToArray();
    }
    public IReadOnlyList<MonitorConfig> WatchesForCapture(string captureId) => Configs().Where(w => w.Enabled && DataId(w.Id) == captureId).ToArray();
    public string DataId(string id)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT CaptureId FROM CaptureBindings WHERE WatchId=$id"; cmd.Parameters.AddWithValue("$id", id);
        return (string?)cmd.ExecuteScalar() ?? id;
    }
    private MonitorConfig StoredConfiguration(string id)
    {
        using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT Config FROM Monitors WHERE Id=$id"; cmd.Parameters.AddWithValue("$id", id);
        return DecodeConfig((string?)cmd.ExecuteScalar() ?? throw new InvalidOperationException("任务不存在"));
    }
    private ScanPosition WatchPosition(string id)
    {
        var indexed = IndexedWatchPosition(id);
        if (indexed != null) return indexed;
        var dataId = DataId(id); var raw = RawPosition(dataId);
        if (dataId == id) return raw;
        var config = StoredConfiguration(id);
        if (raw.Height < config.StartBlock) return raw with { AnchorUtc = 0 };
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT TimeUtc FROM Events WHERE MonitorId=$m AND Sender=$a AND Height>=$start AND Height<=$end AND Amount<>'0' ORDER BY TimeUtc DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$m", dataId); cmd.Parameters.AddWithValue("$a", config.Address); cmd.Parameters.AddWithValue("$start", config.StartBlock); cmd.Parameters.AddWithValue("$end", raw.Height);
        var lastOut = cmd.ExecuteScalar();
        cmd.CommandText = "SELECT TimeUtc FROM ScannedBlocks WHERE MonitorId=$m AND Height=$start";
        var boundary = cmd.ExecuteScalar();
        var fallback = RawPosition(id).AnchorUtc;
        var anchor = Math.Max(lastOut is long time ? time : 0, boundary is long start ? start : fallback);
        return raw with { AnchorUtc = raw.TimeUtc < SessionStartUtc ? 0 : Math.Max(anchor, SessionStartUtc) };
    }

    private async Task AddWatchAsync(MonitorConfig config)
    {
        await _writer.WaitAsync();
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction();
            using var check = c.CreateCommand(); check.Transaction = tx; check.CommandText = "SELECT COUNT(*) FROM NodeConnections WHERE Chain=$chain"; check.Parameters.AddWithValue("$chain", (int)config.Chain);
            if ((long)check.ExecuteScalar()! == 0 && config.Endpoint.Length > 0) SaveConnection(c, tx, new(config.Chain, config.Endpoint, config.ApiKey));
            var dataId = EnsureCapture(c, tx, config);
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO Monitors(Id,Config) VALUES($id,$config); INSERT INTO CaptureBindings VALUES($id,$capture); INSERT INTO WatchNotificationStarts VALUES($id,$now); INSERT INTO WatchSelections VALUES($id,$checked);";
            cmd.Parameters.AddWithValue("$checked", config.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", config.Id); cmd.Parameters.AddWithValue("$config", ConfigJson(config)); cmd.Parameters.AddWithValue("$capture", dataId); cmd.ExecuteNonQuery(); tx.Commit();
        }
        finally { _writer.Release(); }
    }

    private static string EnsureCapture(DbConnection c, DbTransaction tx, MonitorConfig watch)
    {
        var id = CaptureIdentity(watch); using var lookup = c.CreateCommand(); lookup.Transaction = tx;
        lookup.CommandText = "SELECT Id FROM CaptureStreams WHERE Chain=$chain AND Contract=$contract";
        lookup.Parameters.AddWithValue("$chain", (int)watch.Chain); lookup.Parameters.AddWithValue("$contract", watch.Contract);
        if (lookup.ExecuteScalar() is string existingId) id = existingId;
        using var cmd = c.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT Config FROM Monitors WHERE Id=$id"; cmd.Parameters.AddWithValue("$id", id);
        if (cmd.ExecuteScalar() is string json)
        {
            var original = DecodeConfig(json);
            if (original.Chain != watch.Chain || original.Contract != watch.Contract) throw new InvalidDataException("采集标识冲突，禁止合并不同网络或合约");
            if (original.Decimals != watch.Decimals) throw new InvalidOperationException("同一合约的精度不能配置成不同数值");
            var updated = original with { StartBlock = Math.Min(original.StartBlock, watch.StartBlock), Confirmations = Math.Max(original.Confirmations, watch.Confirmations) };
            cmd.CommandText = "UPDATE Monitors SET Config=$config WHERE Id=$id"; cmd.Parameters.AddWithValue("$config", ConfigJson(updated)); cmd.ExecuteNonQuery();
            if (updated.StartBlock < original.StartBlock)
            {
                // Keep cached blocks/events. Fill the earlier gap, then reuse verified cached blocks without fetching them again.
                cmd.CommandText = "UPDATE Monitors SET Height=-1,Hash='',TimeUtc=0,AnchorUtc=0 WHERE Id=$id; INSERT INTO Settings VALUES('CanonicalRevision','1') ON CONFLICT(Key) DO UPDATE SET Value=CAST(Value AS INTEGER)+1;";
                cmd.ExecuteNonQuery();
            }
            return id;
        }
        var capture = watch with { Id = id, Label = "共享采集", Address = "", SilenceSeconds = 300 };
        cmd.CommandText = "INSERT INTO Monitors(Id,Config) VALUES($id,$config); INSERT INTO CaptureStreams VALUES($id,$chain,$contract);";
        cmd.Parameters.AddWithValue("$config", ConfigJson(capture)); cmd.Parameters.AddWithValue("$chain", (int)watch.Chain); cmd.Parameters.AddWithValue("$contract", watch.Contract); cmd.ExecuteNonQuery();
        return id;
    }

    private async Task CommitSharedAsync(MonitorConfig config, BlockBatch batch, CancellationToken token)
    {
        var dataId = DataId(config.Id);
        if (dataId == config.Id) { await CommitRawAsync(config, batch, token); return; }
        if (!SameObservation(StoredConfiguration(config.Id), config with { Endpoint = "", ApiKey = "" })) throw new InvalidOperationException("观察配置已改变，丢弃旧批次");
        var capture = StoredConfiguration(dataId);
        var mapped = batch with { Events = batch.Events.Select(e => e with { Key = $"{dataId}:{e.TxHash}:{e.Ordinal}", MonitorId = dataId }).ToArray() };
        await CommitRawAsync(capture, mapped, token);
    }

    public BlockBatch? CachedBlock(string captureId, long height)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Hash,ParentHash,TimeUtc FROM ScannedBlocks WHERE MonitorId=$m AND Height=$h";
        cmd.Parameters.AddWithValue("$m", captureId); cmd.Parameters.AddWithValue("$h", height);
        string hash, parent; long time;
        using (var r = cmd.ExecuteReader()) { if (!r.Read()) return null; hash = r.GetString(0); parent = r.GetString(1); time = r.GetInt64(2); }
        cmd.CommandText = "SELECT EventKey,TxHash,Ordinal,Sender,Recipient,Amount,TxIndex FROM Events WHERE MonitorId=$m AND Height=$h ORDER BY TxIndex,Ordinal";
        using var events = cmd.ExecuteReader(); List<Transfer> list = [];
        while (events.Read()) list.Add(new(events.GetString(0), captureId, height, hash, events.GetString(1), events.GetInt32(2), events.GetString(3), events.GetString(4), events.GetString(5), time, events.GetInt32(6)));
        return new(height, hash, parent, time, list);
    }
}
