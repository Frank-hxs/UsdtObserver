using System.Globalization;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>静默代付引擎的桌面侧依赖。密钥以字节数组返回，引擎用完立即清零。</summary>
public sealed record DisbursementDependencies(
    Func<string, CancellationToken, Task<DisbursementCandidate?>> MatchAsync,
    Func<CancellationToken, Task<string?>> MainWalletAddressAsync,
    Func<string, CancellationToken, Task<byte[]?>> MainWalletKeyAsync,
    Func<string, string, CancellationToken, Task<byte[]?>> OwnWalletKeyAsync)
{
    public static DisbursementDependencies Unavailable { get; } = new(
        (_, _) => Task.FromResult<DisbursementCandidate?>(null),
        _ => Task.FromResult<string?>(null),
        (_, _) => Task.FromResult<byte[]?>(null),
        (_, _, _) => Task.FromResult<byte[]?>(null));
}

/// <summary>
/// 静默代付引擎：独立于 MonitorEngine 运行，只读观察库、只写独立台账。
/// 扫描循环的所有异常都落入引擎状态文本，绝不影响监控引擎的运行或重启退避。
/// </summary>
public sealed class DisbursementEngine : IDisposable
{
    private readonly ObserverStore _observations;
    private readonly DisbursementStore _ledger;
    private readonly TronTransferClient _transfers;
    private readonly DisbursementDependencies _dependencies;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _singleExecution = new(1, 1);
    private Task? _loop;
    private int _scanFailures;
    public event Action? Changed;

    public DisbursementEngine(ObserverStore observations, DisbursementStore ledger, HttpClient http,
        DisbursementDependencies dependencies, TronTransferClient? transfers = null)
    {
        _observations = observations;
        _ledger = ledger;
        _http = http;
        _dependencies = dependencies;
        _transfers = transfers ?? new(http);
    }

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        if (_loop != null) { try { await _loop; } catch (OperationCanceledException) { } }
        try { await _singleExecution.WaitAsync(TimeSpan.FromSeconds(30)); _singleExecution.Release(); }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { /* 执行中的转账必须走完，不强行中断 */ }
    }

    private async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var pollSeconds = 10;
            try
            {
                await ScanOnceAsync(token);
                // 主动预检：让界面在人工确认前就显示「主钱包余额不足」。失败只记录，不影响扫描。
                await PrecheckAwaitingAsync(token);
                _scanFailures = 0;
                // 每轮扫描后通知界面刷新；台账读取是轻量本地查询，界面不亮时不会自动重绘。
                BroadcastState();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _scanFailures = Math.Min(_scanFailures + 1, 6);
                await SafeStatusAsync("扫描未完成：" + ex.GetType().Name + " · 自动重试中");
                pollSeconds = Math.Clamp(10 << _scanFailures, 10, 600);
                BroadcastState();
            }
            // 退避期外使用设置的扫描间隔；停用状态下也按设置间隔醒来检查启用状态。
            try { pollSeconds = Math.Clamp(_ledger.Settings().PollSeconds, 5, 3600); } catch (Exception) { }
            try { await Task.Delay(TimeSpan.FromSeconds(pollSeconds), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        }
    }

    /// <summary>一次扫描：登记新的静默触发、执行匹配、对等待确认的行做余额预检。</summary>
    private async Task ScanOnceAsync(CancellationToken token)
    {
        var options = _ledger.Settings();
        if (!options.Enabled) { await SafeStatusAsync("已停用 · 仅在启用后扫描静默触发"); return; }
        var page = await Task.Run(() => _observations.StrictQuietPage(watchId: "", windowMinutes: options.WindowMinutes, token: token), token);
        if (page.Rows.Count == 0) { await SafeStatusAsync("运行中 · 暂无新的静默触发"); return; }
        var missing = await _ledger.MissingObservationsAsync(page.Rows.Select(row => row.ObservationId).ToArray(), token);
        if (missing.Count == 0) { await SafeStatusAsync("运行中 · 无新增触发"); return; }

        var missingById = page.Rows.Where(row => missing.Contains(row.ObservationId)).ToDictionary(row => row.ObservationId);
        foreach (var observationId in missing)
        {
            token.ThrowIfCancellationRequested();
            if (!missingById.TryGetValue(observationId, out var quiet)) continue;
            var amount = ComputeAmount(options, quiet.Amount);
            var recorded = await _ledger.RecordAsync(quiet.ObservationId, quiet.Label, quiet.C, quiet.B,
                UsdtAmount.ToSun(ParseObserved(quiet.Amount)), UsdtAmount.ToSun(amount), options.AmountMode, token);
            if (!recorded) continue;
            await MatchRowAsync(observationId, quiet, options, token);
        }
        await SafeStatusAsync($"运行中 · 本轮新增 {missing.Count} 条触发");
    }

    /// <summary>匹配一条新登记的触发：后 4 位门槛 + 最长连续后缀优先，同长取注册最早。</summary>
    private async Task MatchRowAsync(long observationId, StrictQuietRow quiet, DisbursementOptions options, CancellationToken token)
    {
        DisbursementCandidate? candidate = null;
        try { candidate = await _dependencies.MatchAsync(quiet.C, token); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var row = await FindByObservationAsync(observationId, token);
            if (row != null) await _ledger.ApplyMatchAsync(row.Id, "", "", 0, 0, DisbursementState.Unmatched,
                "匹配查询未完成：" + ex.GetType().Name, token);
            return;
        }
        var rowId = (await FindByObservationAsync(observationId, token))!.Id;
        if (candidate == null || candidate.Suffix < 4)
        {
            await _ledger.ApplyMatchAsync(rowId, "", "", 0, 0, DisbursementState.Unmatched,
                "未在自有地址目录中找到后 4 位一致的地址", token);
            return;
        }
        var state = options switch
        {
            { FixedAmount: <= 0m } or { SingleLimit: <= 0m } => DisbursementState.Unmatched,
            _ => DisbursementState.AwaitingConfirmation
        };
        await _ledger.ApplyMatchAsync(rowId, candidate.Address, candidate.KeyReference, candidate.Suffix,
            candidate.RegisteredUtc, state, state == DisbursementState.AwaitingConfirmation ? "" : "金额设置无效，请修正设置", token);
    }

    public static decimal ComputeAmount(DisbursementOptions options, string observedAmount)
    {
        var observed = ParseObserved(observedAmount);
        var raw = options.AmountMode == DisbursementAmountMode.FollowC
            ? observed * options.FollowPercent / 100m
            : options.FixedAmount;
        return decimal.Round(raw, 6, MidpointRounding.AwayFromZero);
    }

    private static decimal ParseObserved(string text) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : 0m;

    /// <summary>人工确认后的执行入口。广播前失败可安全重试；广播后异常一律转人工核实。</summary>
    public async Task ExecuteAsync(long taskId, decimal? amountOverride, CancellationToken token = default)
    {
        await _singleExecution.WaitAsync(token);
        try
        {
            var row = await _ledger.FindAsync(taskId, token) ?? throw new InvalidOperationException("代付任务不存在");
            if (row.State is not (DisbursementState.AwaitingConfirmation or DisbursementState.InsufficientFunds
                or DisbursementState.FeeShortage or DisbursementState.Failed))
                throw new InvalidOperationException("任务状态不允许执行：" + row.StateText);
            var options = _ledger.Settings();
            var amount = decimal.Round(amountOverride ?? row.Amount, 6, MidpointRounding.AwayFromZero);
            if (amount <= 0m) throw new FormatException("金额必须大于 0");
            if (amount > options.SingleLimit) throw new InvalidOperationException($"金额超过单笔上限 {options.SingleLimit}");
            var daily = await _ledger.DailyCompletedSunAsync(token);
            if (UsdtAmount.ToSun(amount) + daily > UsdtAmount.ToSun(options.DailyLimit))
                throw new InvalidOperationException($"今日已完成 {UsdtAmount.SunText(daily)}，本笔将超过每日上限 {options.DailyLimit}");

            var node = _observations.Connection(Chain.Tron) ?? throw new InvalidOperationException("请先在节点设置中配置 TRON 节点");
            var config = _observations.Configs().FirstOrDefault(c => c.Chain == Chain.Tron)
                ?? throw new InvalidOperationException("没有 TRON 监控任务，无法确定 USDT 合约");
            var contract = config.Contract;
            var mainAddress = await _dependencies.MainWalletAddressAsync(token)
                ?? throw new InvalidOperationException("主钱包不可用：请在设置页导入或选择主钱包");

            await _ledger.ConfirmAsync(taskId, UsdtAmount.ToSun(amount), token: token);
            BroadcastState();
            var amountSun = UsdtAmount.ToSun(amount);

            byte[]? mainKey = null;
            byte[]? ownKey = null;
            try
            {
                mainKey = await _dependencies.MainWalletKeyAsync(mainAddress, token);
                if (mainKey == null) { await _ledger.FailAsync(taskId, "主钱包私钥不可用", token); return; }
                await _ledger.RecordWalletCheckAsync(taskId, mainAddress, token);
                var usdtBalance = await _transfers.GetTrc20BalanceAsync(node, contract, mainAddress, token);
                if (usdtBalance < amountSun)
                {
                    await _ledger.FailAsync(taskId,
                        $"当次查询的主钱包余额为 {UsdtAmount.SunText(usdtBalance)} USDT，任务需要 {amount:0.######} USDT", token);
                    BroadcastState(); return;
                }
                var trxBalance = await _transfers.GetTrxBalanceAsync(node, mainAddress, token);
                if (trxBalance < options.FeeLimitSun)
                {
                    await _ledger.FailAsync(taskId,
                        $"主钱包 TRX 不足：费用上限需 {UsdtAmount.SunText(options.FeeLimitSun)} TRX，现有 {UsdtAmount.SunText(trxBalance)} TRX", token);
                    BroadcastState(); return;
                }

                // 第二跳的前提在第一笔广播前全部核验：私钥可用、中转地址费用充足，避免资金滞留在中转地址。
                ownKey = await _dependencies.OwnWalletKeyAsync(row.MatchedAddress, row.KeyReference, token);
                if (ownKey == null)
                {
                    await _ledger.FailAsync(taskId, "匹配的自有地址私钥不可用（加密库未解锁或引用失效），已停止在广播前", token);
                    BroadcastState(); return;
                }
                var trxBalanceOwn = await _transfers.GetTrxBalanceAsync(node, row.MatchedAddress, token);
                if (trxBalanceOwn < options.FeeLimitSun)
                {
                    await _ledger.FailAsync(taskId,
                        $"中转地址 TRX 不足：费用上限需 {UsdtAmount.SunText(options.FeeLimitSun)} TRX，现有 {UsdtAmount.SunText(trxBalanceOwn)} TRX；请先补充费用", token);
                    BroadcastState(); return;
                }

                var first = await HopAsync(node, contract, mainAddress, row.MatchedAddress, amountSun, options, mainKey, token);
                await _ledger.FirstBroadcastAsync(taskId, first, token: token);
                BroadcastState();
                var confirmedAt = await _transfers.WaitConfirmationAsync(node, first,
                    TimeSpan.FromSeconds(options.ConfirmTimeoutSeconds), token);
                await _ledger.FirstConfirmedAsync(taskId, confirmedAt, token: token);

                var second = await HopAsync(node, contract, row.MatchedAddress, row.CAddress, amountSun, options, ownKey, token);
                await _ledger.SecondBroadcastAsync(taskId, second, token: token);
                await _transfers.WaitConfirmationAsync(node, second, TimeSpan.FromSeconds(options.ConfirmTimeoutSeconds), token);
                await _ledger.CompleteAsync(taskId, token: token);
            }
            catch (TimeoutException ex)
            {
                // 交易已广播但未在期限内固化；绝不自动重试，交人工按哈希核实。
                await _ledger.MarkManualReviewAsync(taskId, ex.Message + "；请按交易哈希人工核实", CancellationToken.None);
            }
            catch (IOException ex)
            {
                // 广播请求结果未知：请求可能已到达节点，重试有双花风险，一律转人工核实。
                await MarkByProgressAsync(taskId, "广播结果未知：" + ex.Message, CancellationToken.None);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException or FormatException)
            {
                await MarkByProgressAsync(taskId, ex.Message, CancellationToken.None);
            }
            finally
            {
                if (mainKey != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(mainKey);
                if (ownKey != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(ownKey);
            }
        }
        finally { _singleExecution.Release(); BroadcastState(); }
    }

    /// <summary>构造、签名并广播一笔 TRC20 转账，返回交易哈希。签名自校验失败会在此处抛出而不会上链。</summary>
    private async Task<string> HopAsync(NodeConnection node, string contract, string from, string to,
        long amountSun, DisbursementOptions options, byte[] privateKey, CancellationToken token)
    {
        var unsigned = await _transfers.BuildTransferAsync(node, contract, from, to, amountSun, options.FeeLimitSun, token);
        SignedTronTransaction signed;
        try { signed = TronTransferEncoding.SignTransfer(privateKey, unsigned.RawDataHex, unsigned.TxId); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException("签名未完成：" + ex.Message);
        }
        await _transfers.BroadcastAsync(node, signed, token);
        return signed.TxId;
    }

    /// <summary>对等待确认的行做主动余额预检，让界面提前显示「余额不足」。</summary>
    public async Task PrecheckAwaitingAsync(CancellationToken token = default)
    {
        try
        {
            var options = _ledger.Settings();
            if (!options.Enabled) return;
            var node = _observations.Connection(Chain.Tron);
            var config = _observations.Configs().FirstOrDefault(c => c.Chain == Chain.Tron);
            var mainAddress = await _dependencies.MainWalletAddressAsync(token);
            if (node == null || config == null || mainAddress == null) return;
            var page = await _ledger.ReadPageAsync(DisbursementState.AwaitingConfirmation, token: token);
            foreach (var row in page.Rows)
            {
                token.ThrowIfCancellationRequested();
                await _ledger.RecordWalletCheckAsync(row.Id, mainAddress, token);
                var usdtBalance = await _transfers.GetTrc20BalanceAsync(node, config.Contract, mainAddress, token);
                if (usdtBalance < UsdtAmount.ToSun(row.Amount))
                {
                    await _ledger.ApplyInsufficientFundsAsync(row.Id,
                        $"当次查询的主钱包余额为 {UsdtAmount.SunText(usdtBalance)} USDT，任务需要 {row.Amount:0.######} USDT", token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (InvalidDataException) { await SafeStatusAsync("余额预检未完成，节点返回的余额未核实"); }
        catch (Exception) { await SafeStatusAsync("余额预检未完成，本次未取得可核实的余额"); }
    }

    /// <summary>
    /// 按任务当前进度落盘错误：任何交易已广播（FirstPending/SecondPending）→ 人工核实（不可重试）；
    /// 尚未广播 → 失败（可人工重新确认）。附带已知哈希便于追溯。
    /// </summary>
    private async Task MarkByProgressAsync(long taskId, string message, CancellationToken token)
    {
        var row = await _ledger.FindAsync(taskId, CancellationToken.None);
        if (row == null) return;
        var hashes = row.FirstHash.Length > 0
            ? "；第一笔哈希 " + row.FirstHash + (row.SecondHash.Length > 0 ? "；第二笔哈希 " + row.SecondHash : "")
            : "";
        if (row.State is DisbursementState.FirstPending or DisbursementState.SecondPending)
            await _ledger.MarkManualReviewAsync(taskId, message + hashes, token);
        else
            await _ledger.FailAsync(taskId, message, token);
    }

    /// <summary>查询一个地址的 USDT 与 TRX 余额（只读）。节点或合约未配置、查询失败时返回 null。</summary>
    public async Task<WalletBalances?> TryGetBalancesAsync(string address, CancellationToken token = default)
    {
        try
        {
            var node = _observations.Connection(Chain.Tron);
            var config = _observations.Configs().FirstOrDefault(candidate => candidate.Chain == Chain.Tron);
            if (node == null || config == null) return null;
            var usdt = await _transfers.GetTrc20BalanceAsync(node, config.Contract, address, token);
            var trx = await _transfers.GetTrxBalanceAsync(node, address, token);
            return new WalletBalances(usdt, trx);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    private async Task<DisbursementRow?> FindByObservationAsync(long observationId, CancellationToken token)
        => await Task.Run(() => _ledger.FindByObservation(observationId), token);

    private async Task SafeStatusAsync(string status)
    {
        try { await _ledger.SetEngineStatusAsync(status, CancellationToken.None); }
        catch (Exception) { }
    }

    private void BroadcastState()
    {
        try { Changed?.Invoke(); }
        catch (Exception) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        _singleExecution.Dispose();
    }
}

/// <summary>链上余额快照（最小单位 sun）。</summary>
public sealed record WalletBalances(long UsdtSun, long TrxSun);
