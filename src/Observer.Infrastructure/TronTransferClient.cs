using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>
/// TRON 写路径客户端：查询 TRC20 余额、构造转账、广播已签名交易、等待确认。
/// 与 ChainReader 的只读路径完全隔离：不进 ReadOnlyRequestDispatcher 缓存，广播永不重发。
/// </summary>
public sealed class TronTransferClient(HttpClient http)
{
    private const int MaximumResponseBytes = 32 * 1024 * 1024;

    /// <summary>查询 TRC20 余额（最小单位）。失败抛 IOException/InvalidDataException，由调用方转为任务错误。</summary>
    public async Task<long> GetTrc20BalanceAsync(NodeConnection node, string contract, string ownerAddress, CancellationToken token = default)
    {
        var owner = TronAddress.ToHex(ownerAddress);
        var parameter = TronTransferEncoding.BalanceOfParameter(owner);
        var root = await PostAsync(node, "wallet/triggerconstantcontract", new
        {
            owner_address = owner,
            contract_address = TronAddress.ToHex(contract),
            function_selector = "balanceOf(address)",
            parameter,
            visible = false
        }, token);
        return TronBalanceResponse.ReadUsdt(root);
    }

    /// <summary>查询账户 TRX 余额（sun）。节点确认账户尚未激活（空账户资料）时返回 0：未激活即无任何余额。</summary>
    public async Task<long> GetTrxBalanceAsync(NodeConnection node, string address, CancellationToken token = default) =>
        (await ReadAccountSnapshotAsync(node, address, token).ConfigureAwait(false)).TrxSun;

    /// <summary>读取账户快照：TRX 余额 + 是否已在链上激活。未激活账户的余额为 0 且没有能量，可确定地按「零资源」处理。</summary>
    public async Task<TronAccountSnapshot> ReadAccountSnapshotAsync(NodeConnection node, string address, CancellationToken token = default)
    {
        var root = await PostAsync(node, "wallet/getaccount", new { address = TronAddress.ToHex(address), visible = false }, token);
        if (root.ValueKind == JsonValueKind.Object && !root.EnumerateObject().Any()) return new(0, false);
        return new(TronBalanceResponse.ReadTrx(root, address), true);
    }

    /// <summary>读取账户当前可用能量（EnergyLimit − EnergyUsed）。直连节点、不经过只读缓存：租赁委托到账核验必须读实时值。</summary>
    public async Task<long?> ReadEnergyLimitAsync(NodeConnection node, string address, CancellationToken token = default)
    {
        try
        {
            var root = await PostAsync(node, "wallet/getaccountresource", new { address = TronAddress.ToHex(address), visible = false }, token);
            long? limit = Read(root, "EnergyLimit"), used = Read(root, "EnergyUsed");
            if (limit == null && (Read(root, "TotalEnergyLimit") is not > 0 || root.TryGetProperty("EnergyLimit", out _))) return null;
            if (used == null && root.TryGetProperty("EnergyUsed", out _)) return null;
            return Math.Max(0, limit.GetValueOrDefault() - used.GetValueOrDefault());
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    private static long? Read(JsonElement root, string key) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) && number >= 0 ? number : null;

    /// <summary>构造一笔未签名 TRC20 转账（raw_data_hex + txID）。构造不是广播，失败不会上链。</summary>
    public async Task<UnsignedTronTransfer> BuildTransferAsync(NodeConnection node, string contract, string from,
        string to, long amount, long feeLimitSun, CancellationToken token)
    {
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount));
        var toHex = TronAddress.ToHex(to);
        var parameter = TronTransferEncoding.TransferParameter(toHex, amount);
        var root = await PostAsync(node, "wallet/triggersmartcontract", new
        {
            owner_address = from,
            contract_address = contract,
            function_selector = "transfer(address,uint256)",
            parameter,
            fee_limit = feeLimitSun,
            call_value = 0,
            visible = false
        }, token);
        if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("result", out var ok) && ok.ValueKind == JsonValueKind.False)
            throw new InvalidDataException(DescribeBuildFailure(root));
        if (root.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.String)
            throw new InvalidDataException("节点拒绝构造转账：" + error.GetString());
        if (!root.TryGetProperty("transaction", out var transaction) || transaction.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("节点未返回可签名的交易");
        var raw = transaction.GetProperty("raw_data_hex").GetString()
            ?? throw new InvalidDataException("节点返回的交易缺少原始数据");
        var txId = transaction.GetProperty("txID").GetString()
            ?? throw new InvalidDataException("节点返回的交易缺少哈希");
        return new(raw, txId);
    }

    /// <summary>广播已签名交易。网络类异常抛 IOException：调用方绝不能自动重试（可能双花）。</summary>
    public async Task BroadcastAsync(NodeConnection node, SignedTronTransaction signed, CancellationToken token)
    {
        var root = await PostAsync(node, "wallet/broadcasttransaction", JsonSerializer.Deserialize<JsonElement>(
            $$"""{"raw_data_hex":"{{signed.RawDataHex}}","txID":"{{signed.TxId}}","signature":["{{signed.SignatureHex}}"]}"""), token);
        if (root.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.String)
            throw new IOException("广播被节点拒绝：" + error.GetString());
        if (root.TryGetProperty("result", out var result))
        {
            var code = result.ValueKind == JsonValueKind.True ? "" : result.GetString() ?? "";
            if (result.ValueKind == JsonValueKind.False || code.Length > 0)
                throw new IOException("广播未成功：" + (code.Length == 0 ? "节点返回失败" : code));
            if (root.TryGetProperty("code", out var detail) && detail.ValueKind != JsonValueKind.Null)
                throw new IOException("广播返回错误代码：" + (detail.ValueKind == JsonValueKind.String ? detail.GetString() : "未知"));
            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String && message.GetString()!.Length > 0)
                throw new IOException("广播返回错误：" + DecodeTronMessage(message.GetString()!));
        }
        else if (root.TryGetProperty("txid", out var echoed) && echoed.GetString() != signed.TxId)
            throw new IOException("广播返回的交易哈希与提交不一致");
    }

    /// <summary>轮询 solidity 端直到交易出现（已固化）。返回区块高度；超时抛 TimeoutException。</summary>
    public async Task<long> WaitConfirmationAsync(NodeConnection node, string txId, TimeSpan timeout, CancellationToken token)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var root = await PostAsync(node, "walletsolidity/gettransactioninfobyid", new { value = txId }, token);
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("blockNumber", out var block)
                && block.ValueKind == JsonValueKind.Number && block.GetInt64() > 0)
                return block.GetInt64();
            token.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException("交易未在期限内于 solidified 节点出现");
            await Task.Delay(TimeSpan.FromSeconds(3), token);
        }
    }

    /// <summary>查询交易当前状态（供人工核实页使用）。返回 (区块高度, 0=未知)。</summary>
    public async Task<long> GetTransactionBlockAsync(NodeConnection node, string txId, CancellationToken token)
    {
        try
        {
            var root = await PostAsync(node, "walletsolidity/gettransactioninfobyid", new { value = txId }, token);
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("blockNumber", out var block)
                && block.ValueKind == JsonValueKind.Number ? block.GetInt64() : 0;
        }
        catch (HttpRequestException) { return 0; }
        catch (IOException) { return 0; }
    }

    private static string DescribeBuildFailure(JsonElement root)
    {
        if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object)
        {
            if (result.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                return "节点拒绝构造转账：" + DecodeTronMessage(message.GetString()!);
            if (result.TryGetProperty("energy_required", out var energy) && energy.ValueKind == JsonValueKind.Number)
                return $"节点要求能量 {energy.GetInt64()}，费用上限不足以覆盖";
        }
        return "节点拒绝构造转账：未知原因";
    }

    private static string DecodeTronMessage(string base64OrText) =>
        base64OrText.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase) ? base64OrText : base64OrText;

    private async Task<JsonElement> PostAsync(NodeConnection node, string route, object body, CancellationToken token)
    {
        var baseUri = new Uri(node.Endpoint.TrimEnd('/') + "/");
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, route))
        {
            Content = JsonContent.Create(body)
        };
        if (node.ApiKey.Length > 0) request.Headers.Add("TRON-PRO-API-KEY", node.ApiKey);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(http.Timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromSeconds(20) : http.Timeout);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            var retry = response.Headers.RetryAfter?.Delta;
            var message = retry is { } delay ? $"节点返回 {response.StatusCode}，请在 {Math.Ceiling(delay.TotalSeconds)} 秒后重试" : "节点返回 " + response.StatusCode;
            throw new IOException(message, new HttpRequestException(null, null, response.StatusCode));
        }
        if (response.Content.Headers.ContentLength > MaximumResponseBytes) throw new InvalidDataException("接口响应超过 32MB 上限");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[65536];
        int read;
        while ((read = await stream.ReadAsync(chunk, timeout.Token)) != 0)
        {
            if (buffer.Length + read > MaximumResponseBytes) throw new InvalidDataException("接口响应超过 32MB 上限");
            buffer.Write(chunk, 0, read);
        }
        using var doc = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length)));
        return doc.RootElement.Clone();
    }
}

public sealed record UnsignedTronTransfer(string RawDataHex, string TxId);

/// <summary>账户快照：未激活（Activated=false）意味着余额为 0 且没有能量，可确定地按零资源处理。</summary>
public sealed record TronAccountSnapshot(long TrxSun, bool Activated);
