using System.Globalization;
using Observer.Core;

namespace Observer.Infrastructure;

public static class TaskExpenseStatement
{
    public static string FormatRentalSummary(string evidence)
    {
        if (evidence.Length == 0) return "";
        decimal quoted = 0, paid = 0;
        int count = 0, missingQuote = 0, missingPaid = 0;
        foreach (var entry in evidence.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = entry.Split(':');
            if (fields.Length != 2) continue;
            count++;
            if (long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quote)) quoted += quote;
            else missingQuote++;
            if (long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var actual)) paid += actual;
            else missingPaid++;
        }
        if (count == 0) return "";
        var quoteText = missingQuote == count ? "报价未记录" : $"预计 {Trx(quoted)} TRX";
        if (missingQuote > 0 && missingQuote < count) quoteText = $"已知报价 {Trx(quoted)} TRX（另有 {missingQuote} 单报价未记录）";
        var paidText = missingPaid == count ? "实付待核实" : $"实付 {Trx(paid)} TRX";
        if (missingPaid > 0 && missingPaid < count) paidText = $"已核实实付 {Trx(paid)} TRX（另有 {missingPaid} 单实付待核实）";
        return $"{quoteText}，{paidText}（{count} 单凭据）";
    }

    public static string Format(TaskExpenseEvidence evidence, string firstHash, string secondHash, string feeHash, string destination)
    {
        var lines = new List<string>();
        evidence.Chain.TryGetValue(firstHash, out var first);
        evidence.Chain.TryGetValue(secondHash, out var second);
        if (first?.Receipt is { Transferred: true, Asset: "USDT" } a && second?.Receipt is { Transferred: true, Asset: "USDT" } b)
        {
            lines.Add(a.Recipient == b.Owner && b.Recipient == destination && a.Hash != b.Hash
                ? $"已确认路径　主钱包 {a.Owner} → 中间钱包 {a.Recipient} → 收款地址 {b.Recipient}"
                : "两笔回执与登记路径未能逐项对应，请按各笔实际地址核对。");
        }

        var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (kind, hash) in new[] { ("第一笔", firstHash), ("第二笔", secondHash), ("费用交易", feeHash) })
        {
            if (hash.Length == 0)
            {
                if (kind != "费用交易") lines.Add($"{kind}　未记录交易哈希");
                continue;
            }
            if (!current.Add(hash)) { lines.Add($"{kind}　与另一笔共用同一台账哈希，费用只计一次"); continue; }
            if (evidence.Chain.TryGetValue(hash, out var entry)) AppendReceipt(lines, kind, entry.Receipt);
            else lines.Add($"{kind}　尚无已核实的链上账单");
        }
        foreach (var old in evidence.Chain.Values.Where(x => !current.Contains(x.Receipt.Hash)))
            AppendReceipt(lines, $"此前已核对的{old.Leg}", old.Receipt);

        var receipts = evidence.Chain.Values.Select(x => x.Receipt).ToArray();
        var knownFees = receipts.Where(x => x.FeeSun.HasValue).ToArray();
        var missing = current.Count(hash => !evidence.Chain.ContainsKey(hash)) + receipts.Length - knownFees.Length;
        if (knownFees.Length > 0)
            lines.Add($"钱包已核实网络费合计　{Trx(knownFees.Sum(x => (decimal)x.FeeSun!.Value))} TRX（{knownFees.Length} 笔）" +
                (missing > 0 ? $"，另有 {missing} 笔费用待核实" : ""));
        else if (current.Count > 0)
            lines.Add("钱包实付网络费　待核实");

        if (evidence.Rentals.Count == 0) lines.Add("平台租金　未取得关联到本任务的已核实订单");
        else
        {
            lines.Add($"有订单凭据的平台租金　{Trx(evidence.Rentals.Values.Sum(x => (decimal)x.PaidSun))} TRX（{evidence.Rentals.Count} 单）");
            foreach (var rent in evidence.Rentals.Values)
                lines.Add($"  能量租赁订单 {rent.OrderId}　受益地址 {rent.Owner}　租金 {UsdtAmount.SunText(rent.PaidSun)} TRX");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static void AppendReceipt(List<string> lines, string label, TronHistoryReceipt r)
    {
        lines.Add($"{label}　{r.Result}　{r.Owner} → {r.Recipient}");
        lines.Add($"  {(r.Transferred ? "实际转出" : "指令金额")} {UsdtAmount.SunText(r.AmountSun)} {r.Asset}　" +
            $"钱包网络费 {Money(r.FeeSun)}");
        var parts = new List<string> { r.BandwidthPoints is { } points ? $"带宽 {points} 点" : "带宽点数未列" };
        if (r.BandwidthFeeSun is { } net) parts.Add("带宽费 " + Money(net));
        if (r.EnergyUsed is { } used) parts.Add($"能量 {used} 单位");
        if (r.EnergyFeeSun is { } energy) parts.Add("能量费 " + Money(energy));
        lines.Add("  " + string.Join("　", parts));
    }

    private static string Money(long? sun) => sun.HasValue ? UsdtAmount.SunText(sun.Value) + " TRX" : "回执未列";
    private static string Trx(decimal sun) => (sun / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture);
}
