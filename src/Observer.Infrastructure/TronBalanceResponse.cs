using System.Globalization;
using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

internal static class TronBalanceResponse
{
    public static long ReadUsdt(JsonElement reply)
    {
        EnsureSuccess(reply, "USDT");
        if (!reply.TryGetProperty("constant_result", out var values) || values.ValueKind != JsonValueKind.Array
            || values.GetArrayLength() != 1 || values[0].ValueKind != JsonValueKind.String)
            throw new InvalidDataException("USDT 余额未核实，节点缺少余额结果");
        return DecodeUsdt(values[0].GetString());
    }

    public static long DecodeUsdt(string? hex)
    {
        if (hex is not { Length: 64 } || hex.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("USDT 余额未核实，节点返回的数据格式无效");
        var significant = hex.AsSpan().TrimStart('0');
        if (significant.IsEmpty) return 0;
        if (!ulong.TryParse(significant, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var amount) || amount > long.MaxValue)
            throw new InvalidDataException("USDT 余额超出显示范围");
        return (long)amount;
    }

    public static long ReadTrx(JsonElement reply, string expectedAddress)
    {
        EnsureSuccess(reply, "TRX");
        var identified = reply.TryGetProperty("address", out var address);
        if (identified && (address.ValueKind != JsonValueKind.String
            || (address.GetString() != expectedAddress && !string.Equals(address.GetString(), TronAddress.ToHex(expectedAddress), StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("TRX 余额未核实，节点返回的账户与所查钱包不符");
        if (reply.TryGetProperty("balance", out var balance))
        {
            // 有余额数字也必须确认它属于哪个账户：只返回 balance 而无地址的响应一律视为未核实。
            if (!identified)
                throw new InvalidDataException("TRX 余额未核实，节点返回了余额但没有对应的钱包地址");
            if (balance.ValueKind == JsonValueKind.Number && balance.TryGetInt64(out long value) && value >= 0) return value;
            throw new InvalidDataException("TRX 余额未核实，节点返回的数据格式无效");
        }
        // Protobuf JSON can omit a zero-valued scalar on an identified account.
        if (identified) return 0;
        throw new InvalidDataException("TRX 余额未核实，节点没有返回账户资料");
    }

    private static void EnsureSuccess(JsonElement reply, string currency)
    {
        if (reply.ValueKind != JsonValueKind.Object || reply.TryGetProperty("Error", out _) || reply.TryGetProperty("error", out _)
            || HasFailureCode(reply) || reply.TryGetProperty("success", out var ok) && ok.ValueKind != JsonValueKind.True
            || reply.TryGetProperty("statusCode", out var status) && status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var statusCode) && statusCode >= 400
            || reply.TryGetProperty("result", out var result) && (result.ValueKind != JsonValueKind.Object
                || !result.TryGetProperty("result", out var success) || success.ValueKind != JsonValueKind.True || HasFailureCode(result)))
            throw new InvalidDataException(currency + " 余额未核实，节点未确认本次查询成功");
    }
    private static bool HasFailureCode(JsonElement reply) => reply.TryGetProperty("code", out var code)
        && !(code.ValueKind == JsonValueKind.String && code.GetString() == "SUCCESS"
            || code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var value) && value == 0);
}
