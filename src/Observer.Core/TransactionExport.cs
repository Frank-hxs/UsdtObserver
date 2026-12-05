using System.Text;

namespace Observer.Core;

public static class TransactionExport
{
    public static string Csv(IReadOnlyList<TransactionRow> rows)
    {
        static string Cell(string value)
        {
            if (value.Length > 0 && "=+-@\t\r\n".Contains(value[0])) value = "'" + value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        var csv = new StringBuilder("网络,时间,方向,任务,发送地址,接收地址,金额,交易哈希,区块高度,合约\r\n");
        foreach (var row in rows) csv.AppendLine(string.Join(',', new[] { row.Chain.ToString(), row.Time, row.Direction, row.WatchLabels, row.From, row.To, row.Amount, row.Hash, row.Height.ToString(System.Globalization.CultureInfo.InvariantCulture), row.Contract }.Select(Cell)));
        return csv.ToString();
    }
    public static Uri Explorer(Chain chain, string hash)
    {
        var value = hash.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? hash[2..] : hash;
        if (value.Length != 64 || value.Any(c => !Uri.IsHexDigit(c))) throw new FormatException("交易哈希格式无效");
        return new Uri(chain switch
        {
            Chain.Tron => "https://tronscan.org/#/transaction/" + value,
            Chain.Ethereum => "https://etherscan.io/tx/0x" + value,
            Chain.Bsc => "https://bscscan.com/tx/0x" + value,
            _ => throw new FormatException("网络无效")
        });
    }
}
