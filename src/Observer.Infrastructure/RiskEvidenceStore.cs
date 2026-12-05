using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private sealed record EvidenceEvent(string Hash, string To, string Amount, long TimeUtc, int Ordinal, long Height, string BlockHash, int TxIndex);
    private sealed record Finding(string Reference, string Observed, int Suffix, string Level, string Explanation, string Json);
    private const string RiskRuleVersion = "observed-b-context-v1";

    public async Task AnalyzeRisksAsync(MonitorConfig config, CancellationToken token)
    {
        var snapshot = Position(config.Id);
        if (snapshot.Height < config.StartBlock) return;
        var dataId = DataId(config.Id);
        using var c = Open();
        using var check = c.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM AnalysisStatus WHERE MonitorId=$id AND Height=$h AND Hash=$hash";
        check.Parameters.AddWithValue("$id", config.Id); check.Parameters.AddWithValue("$h", snapshot.Height); check.Parameters.AddWithValue("$hash", snapshot.Hash);
        if ((long)check.ExecuteScalar()! > 0) return;
        var clearedBefore = SettingNumber(c, null, "RiskClearedBeforeUtc");
        List<(string Reference, string Observed)> pairs = [];
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                WITH recent AS (SELECT Recipient FROM Events WHERE MonitorId=$m AND Sender=$a AND Amount<>'0' AND Sender<>Recipient AND Recipient<>$zero AND Height>=$start AND Height<=$end AND TimeUtc<=$time AND TimeUtc>$cleared ORDER BY Height DESC LIMIT 1000),
                refs AS (SELECT DISTINCT Recipient FROM recent LIMIT 100)
                SELECT r.Recipient,a.Address FROM refs r JOIN ObservedAddresses a
                ON a.MonitorId=$m AND a.Suffix4=substr(r.Recipient,-4) AND a.Address<>r.Recipient
                WHERE EXISTS(SELECT 1 FROM Events e WHERE e.MonitorId=$m AND e.Sender=a.Address AND e.Height>=$start AND e.Height<=$end)
                   OR EXISTS(SELECT 1 FROM Events e WHERE e.MonitorId=$m AND e.Recipient=a.Address AND e.Height>=$start AND e.Height<=$end)
                LIMIT 101
                """;
            cmd.Parameters.AddWithValue("$m", dataId); cmd.Parameters.AddWithValue("$a", config.Address); cmd.Parameters.AddWithValue("$start", config.StartBlock); cmd.Parameters.AddWithValue("$end", snapshot.Height);
            cmd.Parameters.AddWithValue("$time", snapshot.TimeUtc); cmd.Parameters.AddWithValue("$cleared", clearedBefore);
            cmd.Parameters.AddWithValue("$zero", config.Chain == Chain.Tron ? TronAddress.FromHex("41" + new string('0', 40)) : "0x" + new string('0', 40));
            using var r = cmd.ExecuteReader(); while (r.Read()) pairs.Add((r.GetString(0), r.GetString(1)));
        }
        List<Finding> findings = [];
        Dictionary<string, IReadOnlyList<EvidenceEvent>> cache = [];
        foreach (var pair in pairs.Take(100))
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<EvidenceEvent> Events(string address)
            {
                if (cache.TryGetValue(address, out var cached)) return cached;
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT TxHash,Recipient,Amount,TimeUtc,Ordinal,Height,BlockHash,TxIndex FROM Events WHERE MonitorId=$m AND Sender=$a AND Height>=$start AND Height<=$end AND TimeUtc<=$time ORDER BY Height DESC,Ordinal DESC LIMIT 100";
                cmd.Parameters.AddWithValue("$m", dataId); cmd.Parameters.AddWithValue("$a", address); cmd.Parameters.AddWithValue("$start", config.StartBlock); cmd.Parameters.AddWithValue("$end", snapshot.Height);
                cmd.Parameters.AddWithValue("$time", snapshot.TimeUtc); cmd.Parameters.AddWithValue("$cleared", clearedBefore);
                using var r = cmd.ExecuteReader(); List<EvidenceEvent> events = [];
                while (r.Read()) events.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt32(4), r.GetInt64(5), r.GetString(6), r.GetInt32(7)));
                cache[address] = events; return events;
            }
            var reference = Events(pair.Reference); var observed = Events(pair.Observed);
            var context = (from a in reference
                           from b in observed
                           where a.To == b.To && (a.Hash != b.Hash || a.Ordinal != b.Ordinal) && Math.Abs(a.TimeUtc - b.TimeUtc) <= 600000
                           orderby b.TimeUtc descending
                           select (A: a, B: b)).FirstOrDefault();
            var shared = context.A != null;
            var sameAmount = shared && context.A!.Amount == context.B!.Amount && Amount.Parse(context.A.Amount) > 0;
            var lowAmount = shared && Amount.Parse(context.B!.Amount) <= System.Numerics.BigInteger.Pow(10, config.Decimals);
            var level = shared ? (sameAmount && lowAmount ? "较高关注" : "关注") : "信息";
            var explanation = shared ? "相似地址与参考 B 在 10 分钟内向同一接收地址出账；请人工核对完整地址" : "已观察地址与中间地址 B 字符相似；有限样本中未发现共同出账上下文";
            var suffix = AddressRules.CommonSuffix(pair.Reference, pair.Observed);
            var evidence = JsonSerializer.Serialize(new
            {
                RuleVersion = RiskRuleVersion,
                Level = level,
                Explanation = explanation,
                Monitor = config.Id,
                Chain = config.Chain.ToString(),
                config.Contract,
                ReferenceB = pair.Reference,
                ObservedAddress = pair.Observed,
                SuffixLength = suffix,
                NearbySharedRecipient = shared,
                SamePositiveAmount = sameAmount,
                LowOrZeroAmount = lowAmount,
                ReferenceEvent = context.A,
                ObservedEvent = context.B,
                SnapshotHeight = snapshot.Height,
                SnapshotHash = snapshot.Hash,
                ReferenceEventSample = reference.Count,
                ObservedEventSample = observed.Count,
                Scope = "最近1000条首跳中的最多100个B；最多100组地址对；各地址最近100条出账。非全历史风险结论。"
            });
            findings.Add(new(pair.Reference, pair.Observed, suffix, level, explanation, evidence));
        }
        await _writer.WaitAsync(token);
        try
        {
            using var tx = c.BeginTransaction();
            if (!IsActiveWatch(c, tx, config.Id) || SettingNumber(c, tx, "RiskClearedBeforeUtc") != clearedBefore) return;
            if (Position(config.Id) != snapshot) return;
            foreach (var f in findings)
            {
                token.ThrowIfCancellationRequested();
                using var current = c.CreateCommand(); current.Transaction = tx;
                current.CommandText = "SELECT EvidenceJson FROM RiskEvidence WHERE MonitorId=$m AND ReferenceAddress=$r AND ObservedAddress=$o AND RuleVersion=$v AND State='Active'";
                current.Parameters.AddWithValue("$m", config.Id); current.Parameters.AddWithValue("$r", f.Reference); current.Parameters.AddWithValue("$o", f.Observed); current.Parameters.AddWithValue("$v", RiskRuleVersion);
                var oldJson = (string?)current.ExecuteScalar();
                if (oldJson != null && SameProof(oldJson, f.Json)) continue;
                current.CommandText = "UPDATE RiskEvidence SET State='Superseded' WHERE MonitorId=$m AND ReferenceAddress=$r AND ObservedAddress=$o AND RuleVersion=$v AND State='Active'";
                current.ExecuteNonQuery();
                using var cmd = c.CreateCommand(); cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO RiskEvidence(MonitorId,ReferenceAddress,ObservedAddress,RuleVersion,SuffixLength,Level,Explanation,EvidenceJson,CoveredHeight,State,UpdatedUtc)
                    VALUES($m,$r,$o,$v,$s,$l,$e,$j,$h,'Active',$now)
                    ;
                    """;
                cmd.Parameters.AddWithValue("$m", config.Id); cmd.Parameters.AddWithValue("$r", f.Reference); cmd.Parameters.AddWithValue("$o", f.Observed);
                cmd.Parameters.AddWithValue("$v", RiskRuleVersion); cmd.Parameters.AddWithValue("$s", f.Suffix); cmd.Parameters.AddWithValue("$l", f.Level);
                cmd.Parameters.AddWithValue("$e", f.Explanation); cmd.Parameters.AddWithValue("$j", f.Json); cmd.Parameters.AddWithValue("$h", snapshot.Height);
                cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); cmd.ExecuteNonQuery();
            }
            using var status = c.CreateCommand(); status.Transaction = tx;
            status.CommandText = "INSERT INTO AnalysisStatus VALUES($m,$h,$hash,$state,$detail) ON CONFLICT(MonitorId) DO UPDATE SET Height=excluded.Height,Hash=excluded.Hash,State=excluded.State,Detail=excluded.Detail";
            status.Parameters.AddWithValue("$m", config.Id); status.Parameters.AddWithValue("$h", snapshot.Height); status.Parameters.AddWithValue("$hash", snapshot.Hash);
            status.Parameters.AddWithValue("$state", pairs.Count > 100 ? "Truncated" : "BoundedPreview");
            status.Parameters.AddWithValue("$detail", "仅为有界观察样本；不能将空结果解释为全历史无风险"); status.ExecuteNonQuery(); tx.Commit();
        }
        finally { _writer.Release(); }
    }

    public IReadOnlyList<RiskRow> RiskEvidenceRows() => RiskEvidencePage(long.MaxValue, 100);
    public IReadOnlyList<RiskRow> RiskEvidencePage(long before, int take, CancellationToken token = default)
    {
        using var c = Open(); using var cmd = c.CreateCommand();
        using var budget = new QueryBudget(c, token);
        cmd.CommandText = "SELECT ReferenceAddress,ObservedAddress,SuffixLength,Explanation,Id,Level,State,EvidenceJson FROM RiskEvidence WHERE Id<$before ORDER BY Id DESC LIMIT $take";
        cmd.Parameters.AddWithValue("$before", before); cmd.Parameters.AddWithValue("$take", Math.Clamp(take, 1, 501));
        using var r = cmd.ExecuteReader(); List<RiskRow> rows = [];
        while (r.Read()) rows.Add(new(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetInt64(4), r.GetString(5),
            r.GetString(6) switch { "Active" => "有效", "Superseded" => "已更新 · 历史证据", _ => "已失效 · 链回滚" }, r.GetString(7)));
        return rows;
    }

    private static bool SameProof(string oldJson, string newJson)
    {
        using var oldDoc = JsonDocument.Parse(oldJson); using var newDoc = JsonDocument.Parse(newJson);
        foreach (var property in new[] { "RuleVersion", "ReferenceB", "ObservedAddress", "SuffixLength", "NearbySharedRecipient", "SamePositiveAmount", "LowOrZeroAmount", "ReferenceEvent", "ObservedEvent" })
            if (!JsonElement.DeepEquals(oldDoc.RootElement.GetProperty(property), newDoc.RootElement.GetProperty(property))) return false;
        return true;
    }
}
