using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

[method: JsonConstructor]
public sealed record TaskRentalCharge(string OrderId, string Owner, long PaidSun)
{
    public long QuotedSun { get; init; }
    // The old JSON format wrote zero for an absent quote. Preserve an explicitly confirmed zero separately.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ConfirmedZeroQuote { get; init; }

    public TaskRentalCharge(string OrderId, string Owner, long PaidSun, long QuotedSun) : this(OrderId, Owner, PaidSun)
    {
        this.QuotedSun = QuotedSun;
        ConfirmedZeroQuote = QuotedSun == 0;
    }
}
public sealed record TaskChainCharge(string Leg, TronHistoryReceipt Receipt);

public sealed class TaskExpenseEvidence
{
    public Dictionary<string, TaskChainCharge> Chain { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, TaskRentalCharge> Rentals { get; } = new(StringComparer.Ordinal);
    public long CreatedUtc { get; internal set; }
}

/// <summary>Financial evidence for history only. Opening a history page never creates a ledger.</summary>
public sealed partial class TaskExpenseJournal(string databasePath)
{
    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = mode, Pooling = false, ForeignKeys = true, DefaultTimeout = 1
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    public TaskExpenseEvidence Read(long taskId, CancellationToken token)
    {
        var evidence = new TaskExpenseEvidence();
        using var db = Open(SqliteOpenMode.ReadOnly);
        using var budget = new QueryBudget(db, token);
        using var cmd = db.CreateCommand();
        cmd.Parameters.AddWithValue("$id", taskId);
        cmd.CommandText = "SELECT CreatedUtc FROM Disbursements WHERE Id=$id";
        if (cmd.ExecuteScalar() is not long created) return evidence;
        evidence.CreatedUtc = created;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='TaskExpenseEvidence'";
        if (cmd.ExecuteScalar() == null) return evidence;
        cmd.CommandText = "SELECT Kind,Reference,Detail FROM TaskExpenseEvidence WHERE TaskId=$id ORDER BY rowid";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var kind = reader.GetString(0);
            var reference = reader.GetString(1);
            if (kind == "rent")
            {
                var item = JsonSerializer.Deserialize<TaskRentalCharge>(reader.GetString(2));
                if (item?.OrderId == reference) evidence.Rentals.TryAdd(reference, item);
            }
            else
            {
                var item = JsonSerializer.Deserialize<TronHistoryReceipt>(reader.GetString(2));
                if (item != null && item.Hash.Equals(reference, StringComparison.OrdinalIgnoreCase))
                    evidence.Chain.TryAdd(reference, new(kind, item));
            }
        }
        return evidence;
    }

    public void SaveReceipt(long taskId, string leg, TronHistoryReceipt receipt) =>
        Save(taskId, leg, receipt.Hash, JsonSerializer.Serialize(receipt));

    public void SaveRental(long taskId, TaskRentalCharge charge) =>
        Save(taskId, "rent", charge.OrderId, JsonSerializer.Serialize(charge));

    public void SaveLoggedRental(long taskId, TaskRentalCharge charge) =>
        Save(taskId, "rent", charge.OrderId, JsonSerializer.Serialize(charge), fromActivityLog: true);

    private void Save(long taskId, string kind, string reference, string json, bool fromActivityLog = false)
    {
        using var db = Open(SqliteOpenMode.ReadWrite);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS TaskExpenseEvidence(
                TaskId INTEGER NOT NULL REFERENCES Disbursements(Id), Kind TEXT NOT NULL,
                Reference TEXT NOT NULL, Detail TEXT NOT NULL, PRIMARY KEY(TaskId,Kind,Reference));
            INSERT INTO TaskExpenseEvidence(TaskId,Kind,Reference,Detail) VALUES($id,$kind,$ref,$detail)
            ON CONFLICT(TaskId,Kind,Reference) DO UPDATE SET
            """ + (fromActivityLog ? """

                Detail=json_patch(TaskExpenseEvidence.Detail,excluded.Detail)
                WHERE COALESCE(json_extract(TaskExpenseEvidence.Detail,'$.QuotedSun'),0)=0
                  AND COALESCE(json_extract(TaskExpenseEvidence.Detail,'$.ConfirmedZeroQuote'),0)=0
                  AND (json_extract(excluded.Detail,'$.QuotedSun')>0 OR json_extract(excluded.Detail,'$.ConfirmedZeroQuote')=1)
                  AND json_extract(TaskExpenseEvidence.Detail,'$.PaidSun')=json_extract(excluded.Detail,'$.PaidSun')
                  AND json_extract(TaskExpenseEvidence.Detail,'$.Owner')=json_extract(excluded.Detail,'$.Owner');
                """ : " Detail=excluded.Detail;");
        cmd.Parameters.AddWithValue("$id", taskId);
        cmd.Parameters.AddWithValue("$kind", kind);
        cmd.Parameters.AddWithValue("$ref", reference);
        cmd.Parameters.AddWithValue("$detail", json);
        cmd.ExecuteNonQuery();
    }

    // Only the post-receipt event contains this prefix. A quote, pending order or a reused address is not payment evidence.
    [GeneratedRegex(@"^代付任务 #([0-9]+) · 租赁下单成功 · ([1-9A-HJ-NP-Za-km-z]{34}) · 订单 ([^\s\p{C}]{1,128}) · [\d,.\s\u2019']+ 能量（租金 ([0-9]+(?:[.,][0-9]{1,6})?) TRX）$", RegexOptions.CultureInvariant)]
    private static partial Regex SettledOrder();

    /// <summary>新版日志：写明「实付 X TRX，确认报价 Y TRX」，入账取实付；台账以结构化凭据为主，这里只做兜底。</summary>
    [GeneratedRegex(@"^代付任务 #([0-9]+) · 租赁下单成功 · ([1-9A-HJ-NP-Za-km-z]{34}) · 订单 ([^\s\p{C}]{1,128}) · [\d,.\s\u2019']+ 能量（实付 ([0-9]+(?:[.,][0-9]{1,6})?) TRX，确认报价 ([0-9]+(?:[.,][0-9]{1,6})?) TRX）$", RegexOptions.CultureInvariant)]
    private static partial Regex SettledOrderWithActual();

    public static bool TryReadRentalEntry(string line, out long taskId, out TaskRentalCharge charge)
    {
        taskId = 0;
        charge = null!;
        if (line.Length > 512 || !line.StartsWith("代付任务 #", StringComparison.Ordinal)
            || !line.Contains(" · 租赁下单成功 · ", StringComparison.Ordinal)) return false;
        var match = SettledOrderWithActual().Match(line);
        var hasQuote = match.Success;
        if (!hasQuote) match = SettledOrder().Match(line);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out taskId)
            || taskId <= 0 || !TryReadSun(match.Groups[4].Value, out var paid) || (!hasQuote && paid == 0)) return false;
        long quoted = 0;
        if (hasQuote && !TryReadSun(match.Groups[5].Value, out quoted)) return false;
        try { _ = TronAddress.ToHex(match.Groups[2].Value); }
        catch (FormatException) { return false; }
        var id = match.Groups[3].Value;
        var owner = match.Groups[2].Value;
        charge = hasQuote ? new(id, owner, paid, quoted) : new(id, owner, paid);
        return true;
    }

    private static bool TryReadSun(string value, out long sun)
    {
        sun = 0;
        if (!decimal.TryParse(value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var trx)
            || trx > UsdtAmount.FromSun(long.MaxValue)) return false;
        sun = UsdtAmount.ToSun(trx);
        return true;
    }

    public static IEnumerable<TaskRentalCharge> ReadEarlierRentalEntries(string directory, long taskId,
        long createdUtc, long updatedUtc, CancellationToken token)
    {
        if (createdUtc <= 0 || updatedUtc < createdUtc) yield break;
        var prefix = $"代付任务 #{taskId} · 租赁下单成功 · ";
        foreach (var file in new[] { "activity.log.1", "activity.log" })
        {
            var path = Path.Combine(directory, file);
            FileStream stream;
            try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            using (stream)
            using (var lines = new StreamReader(stream))
            {
                while (lines.ReadLine() is { } line)
                {
                    token.ThrowIfCancellationRequested();
                    const int stampLength = 30; // yyyy-MM-dd HH:mm:ss.fff zzzzz (offset e.g. +08:00)
                    if (line.Length <= stampLength + 1 || line[stampLength] != ' '
                        || !line.AsSpan(stampLength + 1).StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (!DateTimeOffset.TryParseExact(line.AsSpan(0, stampLength), "yyyy-MM-dd HH:mm:ss.fff zzz",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;
                    var instant = time.ToUnixTimeMilliseconds();
                    if (instant >= createdUtc && instant <= updatedUtc &&
                        TryReadRentalEntry(line[(stampLength + 1)..], out _, out var item)) yield return item;
                }
            }
        }
    }
}
