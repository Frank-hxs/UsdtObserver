using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace Observer.Infrastructure;

public static class OperationDiagnostics
{
    private static readonly object NodeDetailKey = new();

    internal static T WithNodeDetail<T>(T error, string? detail) where T : Exception
    {
        if (!string.IsNullOrEmpty(detail)) error.Data[NodeDetailKey] = detail;
        return error;
    }

    internal static string FeeReadFailure(Exception error)
    {
        var reason = error switch
        {
            SourceRequestException { IsCooldown: true } cached =>
                $"本地处于冷却期，本次请求未发送。上次节点答复 · {cached.ResponseIssue}",
            SourceRequestException { ResponseIssue: { } reported } => reported,
            SourceRequestException { QuotaExhausted: true } quota => $"节点 API 额度已耗尽（HTTP {(int)quota.StatusCode!.Value}）",
            HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.NameResolutionError } => "节点域名解析失败",
            HttpRequestException { StatusCode: null, HttpRequestError: HttpRequestError.SecureConnectionError } => "与节点建立 TLS 连接失败",
            HttpRequestException http => ReadOnlyWalletBalances.HttpIssue(http),
            OperationCanceledException or TimeoutException => "只读查询超时，未取得节点答复",
            JsonException => "节点响应不是有效的 JSON",
            InvalidDataException invalid when invalid.Data.Contains(NodeDetailKey) => "节点返回了错误响应",
            InvalidDataException invalid when invalid.Message.Contains("32MB", StringComparison.Ordinal) => "节点响应超过 32MB 上限",
            InvalidDataException => "节点返回的数据格式无效",
            IOException { InnerException: HttpRequestException http } => ReadOnlyWalletBalances.HttpIssue(http),
            IOException io when io.Message == "请求排队超时" => "本地等候发送请求超时",
            IOException io when io.Message == "请求队列已满，等待下一个调度周期" => "本地请求队列已满，本次未访问节点",
            IOException => "读取节点响应时连接中断",
            InvalidOperationException invalid when invalid.Message == "请在节点设置中配置 TRON 主网" => "TRON 节点未配置",
            _ => $"费用查询未完成（{error.GetType().Name}）"
        };
        return error.Data[NodeDetailKey] is string detail ? $"{reason} · {detail}" : reason;
    }

    internal static void CheckNodeResponse(JsonElement reply)
    {
        if (reply.ValueKind != JsonValueKind.Object) return;
        if (reply.TryGetProperty("Error", out _) || reply.TryGetProperty("error", out _) ||
            reply.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False ||
            reply.TryGetProperty("statusCode", out var status) && status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var code) && code >= 400)
            throw WithNodeDetail(new InvalidDataException("接口返回应用级错误，不能视为查询完成"),
                NodeReplyDetail(reply) ?? "节点未提供具体原因");
    }

    // Only copy known protocol codes and classified messages out of an untrusted response.
    internal static string? NodeReplyDetail(JsonElement reply)
    {
        if (reply.ValueKind == JsonValueKind.String) return NodeReason(reply.GetString() ?? "");
        if (reply.ValueKind != JsonValueKind.Object) return null;
        var details = new List<string>();
        var hasMessage = false;
        void ReadFields(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                if (value.GetString() is { Length: > 0 } text) { details.Add(NodeReason(text)); hasMessage = true; }
                return;
            }
            if (value.ValueKind != JsonValueKind.Object) return;
            if (value.TryGetProperty("statusCode", out var status) && status.ValueKind == JsonValueKind.Number &&
                status.TryGetInt32(out var number) && number is >= 400 and <= 599) details.Add($"响应内状态码 {number}");
            foreach (var name in new[] { "code", "contractRet", "ret" })
            {
                if (!value.TryGetProperty(name, out var code)) continue;
                if (code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var numeric) && numeric != 0)
                    details.Add($"节点错误码 {numeric}");
                if (code.ValueKind != JsonValueKind.String) continue;
                var symbol = code.GetString();
                if (symbol is "CONTRACT_VALIDATE_ERROR" or "CONTRACT_EXE_ERROR" or "CONTRACT_EXECUTION_ERROR" or
                    "REVERT" or "OUT_OF_ENERGY" or "OUT_OF_TIME" or "FAILED" or "SIGERROR" or "BANDWIDTH_ERROR" or
                    "BANDWITH_ERROR" or "TRANSFER_FAILED" or "ILLEGAL_OPERATION" or "TAPOS_ERROR" or
                    "TRANSACTION_EXPIRATION_ERROR" or "SERVER_BUSY" or "OTHER_ERROR" or "UNKNOWN" or "BAD_REQUEST")
                    details.Add(symbol);
                else if (symbol is not (null or "" or "SUCCESS" or "DEFAULT")) details.Add("节点返回了未识别的错误码");
            }
            foreach (var name in new[] { "message", "resMessage" })
                if (value.TryGetProperty(name, out var message) && message.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(message.GetString())) { details.Add(NodeReason(message.GetString()!)); hasMessage = true; }
        }
        ReadFields(reply);
        foreach (var name in new[] { "error", "Error", "result" })
            if (reply.TryGetProperty(name, out var nested)) ReadFields(nested);
        if (reply.TryGetProperty("transaction", out var tx) && tx.ValueKind == JsonValueKind.Object &&
            tx.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Array && ret.GetArrayLength() > 0)
            ReadFields(ret[0]);
        if (details.Count > 0 && !hasMessage) details.Add("节点未附原因文本");
        return details.Count == 0 ? null : string.Join(" · ", details.Distinct());
    }
    private static readonly string[] BalanceResponseIssues = ["节点未确认本次查询成功", "节点缺少余额结果",
        "节点没有返回账户资料", "节点返回了余额但没有对应的钱包地址", "节点返回的账户与所查钱包不符",
        "节点返回的数据格式无效", "余额超出显示范围", "接口响应超过 32MB 上限"];

    internal static string BalanceReadFailure(Exception error) => error switch
    {
        HttpRequestException http => ReadOnlyWalletBalances.HttpIssue(http),
        IOException { InnerException: HttpRequestException http } => ReadOnlyWalletBalances.HttpIssue(http),
        OperationCanceledException or TimeoutException => "节点查询超时",
        System.Text.Json.JsonException => "节点响应不是有效的 JSON",
        InvalidDataException invalid => BalanceResponseIssues.FirstOrDefault(issue => invalid.Message.EndsWith(issue, StringComparison.Ordinal))
            ?? "节点返回的数据未通过余额校验",
        FormatException => "查询数据格式无效",
        IOException => "节点连接中断或读取未完成",
        _ => $"余额读取未完成（{error.GetType().Name}）"
    };

    public static string PaymentContext(string message)
    {
        string[] stages = ["费用补充被节点拒绝", "费用补充链上失败", "第一笔广播被节点拒绝", "第二笔广播被节点拒绝",
            "第一笔 USDT 转账模拟未通过", "第一笔链上执行失败", "第二笔链上执行失败", "两跳转账已完成",
            "未取得匹配地址的 TRX 余额和第二跳网络费估算",
            "第二跳网络费估算不完整", "未取得匹配地址的 TRX 余额", "未取得主钱包的 TRX 余额", "无法核实补款缺口",
            "已有 TRX 补款记录", "超出本次确认范围", "租赁待核对", "主钱包 USDT 不足", "第一笔能量估算未取得", "主钱包 TRX 未达到本地预留", "主钱包 TRX 不足",
            "主钱包 USDT 余额不足", "私钥不可用", "未在期限内确认", "金额超过单笔上限"];
        return stages.FirstOrDefault(message.Contains) ?? "详细说明见任务记录";
    }

    public static string DatabaseFailure(Exception error)
    {
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
        {
            if (cause is MySqlException mysql)
            {
                var reason = mysql.Number switch
                {
                    1045 => "账号认证失败", 1044 or 1142 or 1143 => "数据库权限不足", 1130 => "数据库拒绝此主机连接",
                    1049 => "数据库不存在", 1146 => "表不存在", 1054 => "字段不存在", 1064 => "SQL 语法错误",
                    1040 => "数据库连接数已达上限", 1205 => "等待数据库锁超时", 1213 => "数据库检测到死锁",
                    1158 or 1160 or 2006 or 2013 => "连接中断",
                    _ when mysql.InnerException is TimeoutException => "等待数据库响应超时",
                    _ => "驱动报告数据库请求失败"
                };
                var inner = mysql.GetBaseException() switch
                {
                    SocketException net => $"，网络错误 {net.SocketErrorCode}",
                    TimeoutException => "，底层请求超时",
                    _ => ""
                };
                return $"{reason}（MySQL {mysql.Number}，SQLSTATE {mysql.SqlState ?? "未提供"}{inner}）";
            }
            if (cause is SqliteException sqlite)
                return $"本地数据库出错（SQLite {sqlite.SqliteErrorCode}，扩展码 {sqlite.SqliteExtendedErrorCode}）";
            if (cause is TimeoutException) return "查询超时（TimeoutException）";
            if (cause is SocketException socket) return $"网络连接出错（{socket.SocketErrorCode}）";
        }
        return $"操作未完成（{error.GetType().Name}）";
    }

    // Return a classified node response. Never copy arbitrary RPC output, signed data, or credentials into a log.
    internal static string NodeReason(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "节点未提供具体原因";
        if (message.Length > 2048) return "节点附有超长说明，未保存原文";
        if (message.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && message.Length > 2 &&
            message.Length % 2 == 0 && message[2..].All(Uri.IsHexDigit)) message = message[2..];
        if (message.Length % 2 == 0 && message.All(Uri.IsHexDigit))
            message = Encoding.UTF8.GetString(Convert.FromHexString(message));
        else if (message.Length % 4 == 0 && !message.Any(char.IsWhiteSpace))
        {
            Span<byte> buffer = stackalloc byte[message.Length / 4 * 3];
            if (Convert.TryFromBase64String(message, buffer, out var count))
            {
                var decoded = Encoding.UTF8.GetString(buffer[..count]);
                if (!decoded.Contains('\uFFFD') && !decoded.Any(char.IsControl)) message = decoded;
            }
        }
        var text = message.ToLowerInvariant();
        if (ProviderUsage.Exhausted(text)) return "节点报告 API 额度耗尽";
        if (ProviderUsage.FrequencyLimited(text)) return "节点报告请求频率超限";
        if (text.Contains("balance") && (text.Contains("insufficient") || text.Contains("not sufficient") ||
            text.Contains("not enough") || text.Contains("less than") || text.Contains("exceeds balance")))
            return "节点报告账户可用余额不足";
        if (text.Contains("bandwidth") || text.Contains("bandwith")) return "节点报告带宽校验未通过";
        if (text.Contains("out_of_energy") || text.Contains("not enough energy")) return "节点报告能量不足";
        if (text.Contains("not a valid smart contract") || text.Contains("no contract")) return "节点报告找不到有效合约";
        if (text.Contains("invalid address") || text.Contains("invalid hex")) return "节点报告地址或十六进制参数无效";
        if (text.Contains("out_of_time") || text.Contains("cpu timeout")) return "节点报告合约模拟超时";
        if (text.Contains("constant") && (text.Contains("not support") || text.Contains("doesn't support") || text.Contains("don't support") || text.Contains("disabled")))
            return "节点报告只读合约模拟不可用";
        if (text.Contains("does not exist") || text.Contains("not exist") || text.Contains("no owneraccount"))
            return "节点报告账户或合约不存在";
        if (text.Contains("permission") || text.Contains("signature")) return "节点报告账户权限或签名校验未通过";
        if (text.Contains("expire")) return "节点报告交易有效期校验未通过";
        if (text.Contains("amount") && (text.Contains("positive") || text.Contains("invalid")))
            return "节点报告转账金额无效";
        if (text.Contains("revert")) return "节点报告合约回退";
        return "节点附有其他说明，未识别出具体原因";
    }
}
