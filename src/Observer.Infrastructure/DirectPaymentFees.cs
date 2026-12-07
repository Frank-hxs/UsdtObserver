using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record DirectPaymentFees(long? EnergyUsed, int Bandwidth, decimal? EnergyTrx, decimal? BandwidthTrx,
    decimal? GrossEnergyTrx, decimal? GrossBandwidthTrx, string Notice, long? AvailableEnergy = null)
{
    public decimal? TotalTrx => EnergyTrx + BandwidthTrx;
    internal string ReadIssue { get; init; } = "";
    /// <summary>合约模拟结果：Ok = 取得有效能量值；Failed = 节点明确否决模拟（REVERT、失败标记、错误码等）；Incomplete = 模拟成功但未返回有效能量值（费用待核实）；Unknown = 查询失败或响应不可用。</summary>
    internal FeeSimulationStatus SimulationStatus { get; init; } = FeeSimulationStatus.Unknown;

    internal static DirectPaymentFees Unavailable(Exception error)
    {
        var issue = OperationDiagnostics.FeeReadFailure(error);
        return new(null, 0, null, null, null, null, issue) { ReadIssue = issue, SimulationStatus = FeeSimulationStatus.Unknown };
    }
}

internal enum FeeSimulationStatus { Ok, Failed, Incomplete, Unknown }

public sealed partial class DirectPaymentService
{
    private sealed record FeeRead(JsonElement Data, string Notice = "");

    public async Task<DirectPaymentFees> EstimateFeesAsync(DirectPayment payment, CancellationToken token)
    {
        var node = await GetNodeAsync(token).ConfigureAwait(false);
        return await EstimateFeesAsync(node, payment, token).ConfigureAwait(false);
    }

    private async Task<DirectPaymentFees> EstimateFeesAsync(NodeConnection node, DirectPayment payment, CancellationToken token, bool fresh = false)
    {
        var parameter = Convert.ToHexStringLower(DirectPaymentTransaction.CallData(payment).AsSpan(4));
        var simulation = ReadFeeDataAsync(node, "wallet/triggerconstantcontract", new
        {
            owner_address = TronAddress.ToHex(payment.Owner), contract_address = TronAddress.ToHex(MainWalletAsset.TronUsdt),
            function_selector = "transfer(address,uint256)", parameter, visible = false
        }, TimeSpan.FromSeconds(5), token, fresh);
        var prices = ReadFeeDataAsync(node, "wallet/getchainparameters", new { }, TimeSpan.FromMinutes(5), token);
        var resources = ReadFeeDataAsync(node, "wallet/getaccountresource",
            new { address = TronAddress.ToHex(payment.Owner), visible = false }, TimeSpan.FromSeconds(5), token, fresh);
        await Task.WhenAll(simulation, prices, resources).ConfigureAwait(false);
        var contract = await simulation.ConfigureAwait(false);
        var chain = await prices.ConfigureAwait(false);
        var wallet = await resources.ConfigureAwait(false);
        return CalculateFees(payment, contract.Data, chain.Data, wallet.Data, contract.Notice, chain.Notice, wallet.Notice);
    }

    private async Task<FeeRead> ReadFeeDataAsync(NodeConnection node, string route, object payload, TimeSpan cacheFor, CancellationToken token, bool fresh = false)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            using var request = Request(node, route, payload);
            var result = _reads == null ? await ReadUncachedFeesAsync(request, timeout.Token).ConfigureAwait(false)
                : await _reads.SendAsync(request, timeout.Token, cacheFor, node.RequestsPerSecond,
                    forceFresh: fresh, dailyWarningBudget: node.EffectiveDailyWarningBudget).ConfigureAwait(false);
            return new(result);
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested)
        { return new(default, OperationDiagnostics.FeeReadFailure(e)); }
        catch (Exception e) when (e is HttpRequestException or JsonException or IOException or InvalidDataException or TimeoutException)
        { return new(default, OperationDiagnostics.FeeReadFailure(e)); }
    }

    private async Task<JsonElement> ReadUncachedFeesAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            (bool Exhausted, bool Frequency, string? Detail) reason = default;
            try { reason = await ProviderUsage.ReadErrorAsync(response.Content, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or IOException) { }
            throw OperationDiagnostics.WithNodeDetail(new SourceRequestException(response.StatusCode, null, reason.Exhausted)
                { FrequencyLimited = reason.Frequency }, reason.Detail);
        }
        var reply = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: token).ConfigureAwait(false);
        OperationDiagnostics.CheckNodeResponse(reply);
        return reply;
    }

    internal static DirectPaymentFees CalculateFees(DirectPayment payment, JsonElement simulation, JsonElement prices,
        JsonElement resources, string simulationReadIssue = "", string priceReadIssue = "", string resourceReadIssue = "")
    {
        var status = FeeSimulationStatus.Ok;
        long? energy;
        string issue;
        if (simulationReadIssue.Length > 0)
        {
            // 查询失败/超时：费用未知，等待节点读取。
            (energy, issue, status) = (null, simulationReadIssue, FeeSimulationStatus.Unknown);
        }
        else
        {
            var (value, text, vetoed) = SimulatedEnergy(simulation);
            // Tether TRON 版 USDT 等合约：转账成功时日志里会出现 Transfer 事件，constant_result 却可能返回 false。
            // 以日志为准（与链上回执核验同一标准），避免把可转的钱误判为「合约返回 false」。
            if (text.StartsWith("USDT 合约模拟返回 false", StringComparison.Ordinal) && TransferLogged(payment, simulation))
            {
                var logged = NonNegative(simulation, "energy_used");
                if (logged is > 0) (value, text, vetoed) = (logged, "", false);
            }
            (energy, issue) = (value, text);
            if (issue.Length > 0) status = vetoed ? FeeSimulationStatus.Failed : FeeSimulationStatus.Incomplete;
        }
        var bytes = DirectPaymentTransaction.EstimateBandwidth(payment, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var energyPrice = ChainPrice(prices, "getEnergyFee");
        var bandwidthPrice = ChainPrice(prices, "getTransactionFee");
        var available = Remaining(resources, "EnergyLimit", "EnergyUsed");
        var staked = Remaining(resources, "NetLimit", "NetUsed");
        var free = Remaining(resources, "freeNetLimit", "freeNetUsed");
        var energyBurn = energy.HasValue && available.HasValue ? Math.Max(0, energy.Value - available.Value) : (long?)null;
        // Each bandwidth source has to cover the whole transaction. The two allowances cannot be combined.
        long? bandwidthBurn = staked >= bytes || free >= bytes ? 0 : staked.HasValue && free.HasValue ? bytes : null;
        var grossEnergy = Cost(energy, energyPrice);
        var notices = new List<string>();
        var energyIssue = issue.Length == 0 ? "" : $"合约模拟（wallet/triggerconstantcontract）· {issue}";
        if (energyIssue.Length > 0) notices.Add(energyIssue);
        if (priceReadIssue.Length > 0) notices.Add("链上费率查询 · " + priceReadIssue);
        else if ((energyBurn is not 0 && energyPrice == null) || (bandwidthBurn is not 0 && bandwidthPrice == null))
            notices.Add("节点未返回完整的链上费率");
        if (resourceReadIssue.Length > 0) notices.Add("钱包资源查询 · " + resourceReadIssue);
        else if (available == null || bandwidthBurn == null) notices.Add("节点未返回完整的钱包资源数据");
        var readIssue = string.Join("。", notices);
        if (grossEnergy > payment.FeeLimitSun / 1_000_000m) notices.Add("预计所需能量超过所填上限，交易可能因能量不足而失败");
        return new(energy, bytes, Cost(energyBurn, energyPrice), Cost(bandwidthBurn, bandwidthPrice),
            grossEnergy, Cost(bytes, bandwidthPrice), string.Join("。", notices), available)
        { ReadIssue = readIssue, SimulationStatus = status };
    }

    private static bool HasObject(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        !value.TryGetProperty("Error", out _) && !value.TryGetProperty("error", out _);

    /// <summary>模拟响应日志里是否包含本次转账的完整 Transfer 事件（合约地址、转出方、收款方、金额逐项一致）。
    /// 与链上回执核验同一标准：有该事件即转账实际发生，constant_result 的 false 不采信。</summary>
    private static bool TransferLogged(DirectPayment payment, JsonElement simulation)
    {
        if (!simulation.TryGetProperty("logs", out var logs) || logs.ValueKind != JsonValueKind.Array) return false;
        var contract = TronAddress.ToHex(MainWalletAsset.TronUsdt)[2..];
        var from = TronAddress.ToHex(payment.Owner)[2..].PadLeft(64, '0');
        var to = TronAddress.ToHex(payment.Recipient)[2..].PadLeft(64, '0');
        var amount = payment.AmountSun.ToString("x64", CultureInfo.InvariantCulture);
        const string transfer = "ddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
        foreach (var log in logs.EnumerateArray())
        {
            if (!log.TryGetProperty("topics", out var topics) || topics.ValueKind != JsonValueKind.Array || topics.GetArrayLength() != 3)
                continue;
            var t = topics.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : "").ToArray();
            if (string.Equals(Field(log, "address"), contract, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t[0], transfer, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t[1], from, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t[2], to, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Field(log, "data"), amount, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static long? NonNegative(JsonElement value, string key) =>
        HasObject(value) && value.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number &&
        n.TryGetInt64(out var number) && number >= 0 ? number : null;

    private static (long? Energy, string Issue, bool Vetoed) SimulatedEnergy(JsonElement simulation)
    {
        if (!HasObject(simulation))
            return (null, OperationDiagnostics.NodeReplyDetail(simulation) ?? "未收到有效的节点模拟响应", true);
        if (!simulation.TryGetProperty("result", out var result) || !HasObject(result) ||
            !result.TryGetProperty("result", out var ok) || ok.ValueKind != JsonValueKind.True ||
            Field(result, "message").Length > 0 || Field(result, "code") is not ("" or "SUCCESS") ||
            result.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number &&
                (!code.TryGetInt32(out var numeric) || numeric != 0))
        {
            var reason = OperationDiagnostics.NodeReplyDetail(simulation);
            var flag = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("result", out var raw) ? raw.ValueKind : JsonValueKind.Undefined;
            var status = flag switch
            {
                JsonValueKind.False => "节点报告模拟失败（result.result=false）",
                JsonValueKind.True => "模拟标记为成功，但节点同时返回了错误码或说明，未采用能量数值",
                _ => "节点未确认模拟成功"
            };
            return (null, $"{status} · {reason ?? "节点未提供具体原因"}", true);
        }
        if (simulation.TryGetProperty("transaction", out var tx) && HasObject(tx) &&
            tx.TryGetProperty("ret", out var ret) && ret.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in ret.EnumerateArray())
                if (Field(item, "ret") == "FAILED" || Field(item, "contractRet") is not ("" or "SUCCESS" or "DEFAULT"))
                    return (null, "模拟执行失败 · " + (OperationDiagnostics.NodeReplyDetail(item) ?? "节点未提供具体原因"), true);
        }
        if (simulation.TryGetProperty("constant_result", out var outputs) && outputs.ValueKind == JsonValueKind.Array &&
            outputs.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == new string('0', 64)))
            return (null, "USDT 合约模拟返回 false（constant_result），该返回值未说明失败原因", true);
        // 模拟标记为成功但未给出有效能量值：不是否决，但费用无法核实。
        if (!simulation.TryGetProperty("energy_used", out _))
            return (null, "节点未返回能量值，费用待核实", false);
        var energy = NonNegative(simulation, "energy_used");
        return energy > 0 ? (energy, "", false) : (null, "节点未返回有效的能量数值，费用待核实", false);
    }

    private static long? ChainPrice(JsonElement prices, string key)
    {
        if (HasObject(prices) && prices.TryGetProperty("chainParameter", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
                if (Field(item, "key") == key) return NonNegative(item, "value");
        return null;
    }

    private static long? Remaining(JsonElement resources, string limitKey, string usedKey)
    {
        if (!HasObject(resources)) return null;
        // In an identified AccountResourceMessage, protobuf omits zero-valued counters.
        var complete = NonNegative(resources, "TotalNetLimit") > 0 && NonNegative(resources, "TotalEnergyLimit") > 0;
        var limit = NonNegative(resources, limitKey);
        if (limit == null && (!complete || resources.TryGetProperty(limitKey, out _))) return null;
        var used = NonNegative(resources, usedKey);
        if (used == null && resources.TryGetProperty(usedKey, out _)) return null;
        return Math.Max(0, limit.GetValueOrDefault() - used.GetValueOrDefault());
    }

    private static decimal? Cost(long? units, long? price)
    {
        if (units == null) return null;
        if (units == 0 || price == 0) return 0m;
        if (price == null || units > long.MaxValue / price) return null;
        return units.Value * price.Value / 1_000_000m;
    }
}
