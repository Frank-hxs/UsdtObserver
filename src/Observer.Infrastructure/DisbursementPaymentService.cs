using System.Globalization;
using System.Security.Cryptography;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed record DisbursementPaymentOutcome(DisbursementState State, string Message, string FirstHash, string SecondHash);

/// <summary>
/// 静默代付的两跳连贯执行：默认转出主钱包 → 匹配的自有地址 → C。
/// 完全复用已验证的 DirectPaymentService 转账实现（本地 protobuf 签名、broadcasthex 单次广播、
/// solidified 回执逐项核验转账事件），仅把「手输收款方」换成选中任务的两跳地址。
/// 每一跳的费用按「现有能量够用 → 不租；不够 → 租金与燃烧费取更低」自动决策：
/// 平台租金受确认窗口的报价约束。订单结果待核对时暂停后续支出。
/// 匹配地址燃烧费用不足时，先从主钱包补足一笔 TRX（费用补充），再连贯完成两跳 USDT。
/// 台账推进与链上广播同步：第一笔确认后才发第二笔；任何广播后失败都按进度落盘、绝不重试。
/// 第一笔回执证实链上失败或第二笔证实失败时落盘为可恢复失败，重新确认执行会自动跳过已完成的跳。
/// </summary>
public sealed class DisbursementPaymentService(
    DirectPaymentService direct,
    MySqlMainWalletStore wallets,
    DisbursementStore ledger,
    Func<CancellationToken, Task<byte[]?>> matchedKeyAsync,
    TronTransferClient transfers,
    Func<CancellationToken, Task<EnergyRentalOffer?>>? rentalQuoteAsync,
    Func<string, int, long, decimal, CancellationToken, Task<EnergyRentalOutcome?>>? rentAsync,
    Func<string, CancellationToken, Task>? checkRentalJournalAsync)
{
    public DisbursementPaymentService(DirectPaymentService direct, MySqlMainWalletStore wallets, DisbursementStore ledger,
        Func<CancellationToken, Task<byte[]?>> matchedKeyAsync, TronTransferClient transfers,
        Func<CancellationToken, Task<EnergyRentalOffer?>>? rentalQuoteAsync = null,
        Func<string, int, long, decimal, CancellationToken, Task<EnergyRentalOutcome?>>? rentAsync = null)
        : this(direct, wallets, ledger, matchedKeyAsync, transfers, rentalQuoteAsync, rentAsync, null) { }

    /// <summary>决策与订单留痕：租赁下单、委托到账、广播前的费用方案都写入活动日志，供事后对账。</summary>
    public Action<string>? ActivityLog { get; init; }

    private const decimal UnknownFeeFallbackTrx = 30m;
    private const decimal FeeMargin = 1.5m;

    /// <summary>执行前预检（只读）：核对两把私钥、双方余额与两跳费用，给出费用补充与租赁方案。不改变台账状态。</summary>
    public async Task<DisbursementPreflight> PreflightAsync(DisbursementRow row, decimal amountUsdt, long feeLimitSun,
        CancellationToken token)
    {
        var amountSun = UsdtAmount.ToSun(decimal.Round(amountUsdt, 6, MidpointRounding.AwayFromZero));
        if (amountSun <= 0) throw new FormatException("转账金额必须大于 0");
        if (string.IsNullOrWhiteSpace(row.MatchedAddress) || row.MatchedSuffix < 4)
            throw new InvalidOperationException("匹配地址无效，无法执行两跳转账");
        var preference = await direct.CurrentWalletAsync(token).ConfigureAwait(false);
        var main = preference.Wallet?.Address
            ?? throw new InvalidOperationException(preference.Selection == OutgoingWalletSelection.ChooseWallet
                ? "请先在「主钱包」页指定默认转出主钱包" : "暂无可转出的主钱包，请先在「主钱包」页导入");

        var empty = new DisbursementPreflight(main, row.MatchedAddress, row.CAddress, amountUsdt, null, null, null,
            DisbursementHopPreview.FromFees(null), DisbursementHopPreview.FromFees(null), null, "",
            DisbursementHopEnergyPlan.From(null), DisbursementHopEnergyPlan.From(null)) { TaskId = row.Id };
        try { await CheckOpenBillsAsync(main, row.MatchedAddress, token).ConfigureAwait(false); }
        catch (RentalBillingHoldException hold) { return empty with { Error = hold.Message }; }
        byte[]? mainKey = null, matchedKey = null;
        try
        {
            mainKey = await wallets.ReadPrivateKeyAsync(main, token).ConfigureAwait(false);
            if (mainKey == null) return empty with { Error = "默认转出主钱包的私钥不可用" };
            matchedKey = await matchedKeyAsync(token).ConfigureAwait(false);
            if (matchedKey == null) return empty with { Error = "匹配的自有地址私钥不可用（明文库中未找到该地址）" };

            var node = await direct.CurrentNodeAsync(token).ConfigureAwait(false);
            async Task<(decimal? Amount, string? Issue)> ReadBalance(string asset, Func<Task<long>> read)
            {
                try { return (UsdtAmount.FromSun(await read().ConfigureAwait(false)), null); }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                { return (null, asset + " · " + OperationDiagnostics.BalanceReadFailure(ex)); }
            }
            async Task<decimal?> ReadMatchedUsdt(Func<Task<long>> read)
            {
                try { return UsdtAmount.FromSun(await read().ConfigureAwait(false)); }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested) { return null; }
            }
            // 先读匹配地址（账户 + 合约 USDT 余额）：留存金额决定首笔实际扣款，模拟必须用最终扣款金额。
            var matchedAccountTask = ReadMatchedAccountAsync(node, row.MatchedAddress, token);
            var matchedUsdtTask = ReadMatchedUsdt(() => transfers.GetTrc20BalanceAsync(node, MainWalletAsset.TronUsdt, row.MatchedAddress, token));
            await Task.WhenAll(matchedAccountTask, matchedUsdtTask).ConfigureAwait(false);
            var matchedAccount = matchedAccountTask.Result;
            var matchedTrx = matchedAccount.Amount;
            // 未激活只说明链上没有 TRX/能量账户；代币合约可能仍记有余额，余额一律以合约 balanceOf 为准。
            var matchedUsdt = matchedUsdtTask.Result;
            var fresh = matchedAccount.ConfirmedUnactivated == true || matchedUsdt is < ReserveUsdtAmount;
            var reserveUsdt = fresh ? Math.Max(0m, ReserveUsdtAmount - matchedUsdt.GetValueOrDefault()) : 0m;
            var firstDebitSun = amountSun + UsdtAmount.ToSun(reserveUsdt);

            var usdtTask = ReadBalance("主钱包 USDT", () => transfers.GetTrc20BalanceAsync(node, MainWalletAsset.TronUsdt, main, token));
            var trxTask = ReadBalance("主钱包 TRX", () => transfers.GetTrxBalanceAsync(node, main, token));
            var firstTask = ReadFeesAsync(token, () => direct.EstimateFeesAsync(
                DirectPayment.FromSun(main, row.MatchedAddress, firstDebitSun, feeLimitSun), token));
            var secondTask = ReadFeesAsync(token, async () =>
            {
                // 节点确认匹配地址尚未激活时，链上无法模拟其转出；按标准 USDT 转账能量估算，
                // 第一笔到账会激活该地址，第二笔前会重新读取真实估算。
                return matchedAccount.ConfirmedUnactivated == true
                    ? UnactivatedFees(feeLimitSun)
                    : await direct.EstimateFeesAsync(DirectPayment.FromSun(row.MatchedAddress, row.CAddress, amountSun, feeLimitSun), token).ConfigureAwait(false);
            });
            await Task.WhenAll(usdtTask, trxTask, firstTask, secondTask).ConfigureAwait(false);
            var (mainUsdt, usdtIssue) = usdtTask.Result;
            var (mainTrx, trxIssue) = trxTask.Result;
            empty = empty with { BalanceReadIssues = new[] { usdtIssue, trxIssue, matchedAccount.Issue }.OfType<string>().ToArray() };
            var firstFees = firstTask.Result;
            var secondFees = secondTask.Result;
            var first = DisbursementHopPreview.FromFees(firstFees);
            var second = DisbursementHopPreview.FromFees(secondFees);
            var firstDecision = await DecideAsync(firstFees, token).ConfigureAwait(false);
            // 匹配地址首次使用：优先按「激活 → 租能量 → 首笔多转 0.01 留存」准备；租赁不便宜或报价不可用时退回燃烧补款。
            var (prepareRentLots, prepareRentEnergy, prepareRentTrx) = fresh
                ? await PlanFreshRentalAsync(UnactivatedBurnTrx(feeLimitSun), token).ConfigureAwait(false)
                : default;
            var secondDecision = prepareRentLots > 0
                ? new EnergyPaymentDecision(EnergyPaymentAction.Rent, UnactivatedEnergyNeed, 0,
                    prepareRentLots, prepareRentEnergy, prepareRentTrx, UnactivatedBurnTrx(feeLimitSun),
                    $"匹配地址首次使用：自动租赁 {prepareRentEnergy:N0} 能量（{prepareRentLots} 份 · 租金 {prepareRentTrx:0.######} TRX）")
                : matchedAccount.ConfirmedUnactivated == true
                    ? EnergyPaymentDecision.Burn(UnactivatedEnergyNeed, 0, UnactivatedBurnTrx(feeLimitSun),
                        "匹配地址尚未在链上激活，按标准 USDT 转账能量燃烧处理；第一笔到账后第二笔前会重新核实")
                    : await DecideAsync(secondFees, token).ConfigureAwait(false);

            var supplement = TrxFeeSupplement.Review(secondDecision, secondFees, BurnNeed(secondDecision, feeLimitSun),
                matchedTrx, mainTrx, row.FeeHash.Length > 0);
            var errors = new List<string>();
            if (supplement.HoldReason.Length > 0) errors.Add(supplement.HoldReason);
            if (firstDecision?.RequiresCostReview == true || secondDecision?.RequiresCostReview == true)
                errors.Add("费用估算不足以确认租赁更省，请核对平台租金和带宽费。");
            // 首笔必然从主钱包扣 USDT：余额读不到就是未核实，必须停下（缺哪项说哪项）。
            if (mainUsdt is not { } availableUsdt)
                errors.Add($"首笔将转出 {UsdtAmount.SunText(firstDebitSun)}（含 0.01 USDT 留存），但未取得主钱包 USDT 余额，无法核实，已暂停执行。");
            else if (availableUsdt < UsdtAmount.FromSun(firstDebitSun))
                errors.Add($"主钱包 USDT 不足以覆盖首笔转出{((reserveUsdt > 0m) ? "与 0.01 USDT 留存" : "")}：现有 {availableUsdt:0.######}，需要 {UsdtAmount.SunText(firstDebitSun)}");
            var firstReserveIssue = "";
            // 第一笔链上费用与平台租金、激活支出分别核算（租金不覆盖带宽费；激活转账本身也要付带宽费）。
            var (firstReserve, firstMissing) = FirstHopReserve(firstDecision, firstFees, feeLimitSun,
                prepareRentLots > 0 ? UsdtAmount.FromSun(ActivationDustSun) + (firstFees?.BandwidthTrx ?? 0m) : 0m);
            if (firstMissing.Length > 0)
            {
                errors.Add(firstMissing);
            }
            else if (firstReserve is { } reserve && reserve > 0m)
            {
                // 第一笔确有支出：费用已核实，付款余额也必须核实，缺哪项说哪项。
                var fund = supplement.AmountTrx ?? 0m;
                if (mainTrx is not { } trx)
                {
                    firstReserveIssue = $"第一笔费用约 {reserve:0.######} TRX，但未取得主钱包 TRX 余额，无法核实付款能力，已暂停执行。";
                    errors.Add(firstReserveIssue);
                }
                else if (trx < reserve + fund)
                {
                    firstReserveIssue = DescribeFirstReserve(firstFees, reserve, fund, trx);
                    errors.Add(firstReserveIssue);
                }
            }
            // 第一笔模拟被节点明确否决（REVERT 等）或读取失败：都不得产生任何支出（激活款、租金、广播一律不发生）。
            if (firstFees is not { EnergyUsed: > 0 })
                errors.Add(firstFees == null
                    ? "第一笔网络费未知，等待节点读取（未取得费用估算）。"
                    : firstFees.SimulationStatus == FeeSimulationStatus.Unknown
                        ? "第一笔网络费未知，等待节点读取：" +
                          (firstFees.ReadIssue.Length > 0 ? firstFees.ReadIssue : "未取得费用估算")
                        : "第一笔网络费" + (firstFees.SimulationStatus == FeeSimulationStatus.Incomplete ? "待核实" : "未能取得节点估算") +
                          "，已暂停执行（不会发生任何支出）：" +
                          (firstFees.ReadIssue.Length > 0 ? firstFees.ReadIssue : "节点未提供模拟结果"));
            return new(main, row.MatchedAddress, row.CAddress, amountUsdt, mainUsdt, mainTrx, matchedTrx,
                first, second, supplement.AmountTrx, string.Join("；", errors),
                DisbursementHopEnergyPlan.From(firstDecision), DisbursementHopEnergyPlan.From(secondDecision))
                {
                    TaskId = row.Id,
                    BalanceReadIssues = empty.BalanceReadIssues,
                    FirstReserveIssue = firstReserveIssue,
                    BurnReserveTrx = secondDecision?.Action == EnergyPaymentAction.Rent ? 0m : BurnNeedTrx(secondDecision, feeLimitSun),
                    MatchedUsdt = matchedUsdt,
                    PrepareActivation = matchedAccount.ConfirmedUnactivated == true,
                    PrepareRentLots = prepareRentLots,
                    PrepareRentEnergy = prepareRentEnergy,
                    PrepareRentTrx = prepareRentTrx,
                    ReserveUsdt = reserveUsdt
                };
        }
        catch (RentalBillingHoldException hold) { return empty with { Error = hold.Message }; }
        finally
        {
            if (mainKey != null) CryptographicOperations.ZeroMemory(mainKey);
            if (matchedKey != null) CryptographicOperations.ZeroMemory(matchedKey);
        }
    }

    public Task<DisbursementPaymentOutcome> ExecuteAsync(DisbursementRow row, decimal amountUsdt,
        long feeLimitSun, CancellationToken token) => ExecuteAsync(row, amountUsdt, feeLimitSun, token, null);

    public async Task<DisbursementPaymentOutcome> ExecuteAsync(DisbursementRow row, decimal amountUsdt,
        long feeLimitSun, CancellationToken token, DisbursementPreflight? approvedFees)
    {
        if (row.State is not (DisbursementState.AwaitingConfirmation or DisbursementState.InsufficientFunds
            or DisbursementState.FeeShortage or DisbursementState.Failed or DisbursementState.FirstPending))
            throw new InvalidOperationException("任务状态不允许执行：" + row.StateText);
        // 第一笔已广播时金额不可再改：恢复执行必须与已广播的第一笔金额一致，否则回执核验对不上。
        var amount = row.FirstHash.Length > 0 ? row.Amount : amountUsdt;
        var amountSun = UsdtAmount.ToSun(decimal.Round(amount, 6, MidpointRounding.AwayFromZero));
        if (amountSun <= 0) throw new FormatException("转账金额必须大于 0");
        if (string.IsNullOrWhiteSpace(row.MatchedAddress) || row.MatchedSuffix < 4)
            throw new InvalidOperationException("匹配地址无效，无法执行两跳转账");

        var preference = await direct.CurrentWalletAsync(token).ConfigureAwait(false);
        if (preference.Wallet == null)
            throw new InvalidOperationException(preference.Selection == OutgoingWalletSelection.ChooseWallet
                ? "请先在「主钱包」页指定默认转出主钱包" : "暂无可转出的主钱包，请先在「主钱包」页导入");
        var main = preference.Wallet.Address;
        // 确认哪个钱包、多少钱，就只能按那份确认扣款：默认钱包或金额变化时，本次确认立即失效，绝不静默换钱包/换金额签名。
        if (approvedFees is { } reviewed)
        {
            if (!string.Equals(reviewed.MainAddress, main, StringComparison.Ordinal))
                throw new RentalQuoteChangedException(
                    $"付款钱包已变更：本次确认对应 {reviewed.MainAddress}，当前默认 {main}。请关闭窗口重新预检确认。");
            if (reviewed.AmountUsdt != decimal.Round(amount, 6, MidpointRounding.AwayFromZero))
                throw new RentalQuoteChangedException(
                    $"金额已变更：本次确认对应 {reviewed.AmountUsdt:0.######} USDT。请重新预检确认，不能沿用旧报价。");
        }

        var mainKey = await wallets.ReadPrivateKeyAsync(main, token).ConfigureAwait(false);
        if (mainKey == null)
        {
            await FailQuietlyAsync(row.Id, "默认转出主钱包的私钥不可用", token).ConfigureAwait(false);
            throw new InvalidOperationException("默认转出主钱包的私钥不可用");
        }
        byte[]? matchedKey = null;
        try
        {
            // 两把私钥都在广播前取齐：第二跳缺钥绝不能发生在第一笔已上链之后（会把资金困在中转地址）。
            matchedKey = await matchedKeyAsync(token).ConfigureAwait(false);
            if (matchedKey == null)
            {
                await FailQuietlyAsync(row.Id, "匹配的自有地址私钥不可用（明文库中未找到该地址）", token).ConfigureAwait(false);
                throw new InvalidOperationException("匹配的自有地址私钥不可用（明文库中未找到该地址）");
            }

            var options = ledger.Settings();
            var singleSun = UsdtAmount.ToSun(options.SingleLimit);
            if (amountSun > singleSun) throw new FormatException($"金额超过单笔上限 {options.SingleLimit:0.######} USDT");
            var day = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var spent = await ledger.DailyCompletedSunAsync(token).ConfigureAwait(false);
            if (amountSun + spent > UsdtAmount.ToSun(options.DailyLimit))
                throw new FormatException($"今日已完成 {UsdtAmount.SunText(spent)} USDT，本笔将超过每日上限 {options.DailyLimit:0.######} USDT");

            var firstConfirmed = row.FirstConfirmedUtc > 0 && row.FirstHash.Length > 0;
            var resumeFirstPending = row.FirstHash.Length > 0 && !firstConfirmed;
            // 恢复第一笔待确认时不重写确认金额（第一笔已按原金额广播）。
            if (row.State != DisbursementState.FirstPending && !resumeFirstPending)
                await ledger.ConfirmAsync(row.Id, amountSun, token).ConfigureAwait(false);

            await CheckOpenBillsAsync(main, row.MatchedAddress, token).ConfigureAwait(false);
            var node = await direct.CurrentNodeAsync(token).ConfigureAwait(false);
            var deadline = TimeSpan.FromSeconds(options.ConfirmTimeoutSeconds);
            var firstHashNow = row.FirstHash;
            var rentalNotes = new List<string>();
            EnergyPaymentDecision? matchedRentedPlan = null;
            var alreadyFunded = row.FeeHash.Length > 0;

            long ApprovedSupplement(ChainFacts facts, EnergyPaymentDecision? decision)
            {
                var supplement = TrxFeeSupplement.Review(decision, facts.SecondFees, BurnNeed(decision, feeLimitSun),
                    facts.MatchedTrx, facts.MainTrxSun is { } payer ? UsdtAmount.FromSun(payer) : null, alreadyFunded);
                return supplement.ApprovedSun(approvedFees, row, main, amount);
            }

            // ── 第一笔：主钱包 → 匹配地址 ──
            if (!firstConfirmed)
            {
                if (firstHashNow.Length > 0)
                {
                    // 恢复：先核对已广播的第一笔回执（首笔金额按台账记录，含 0.01 USDT 留存时为金额+0.01），
                    // 回执证实失败才允许换新交易重发，绝不盲目重试。
                    var firstHopAmount = row.FirstAmountSun > 0 ? row.FirstAmountSun : amountSun;
                    var (height, failure) = await PollUsdtAsync(node, firstHashNow, main, row.MatchedAddress, firstHopAmount, deadline, token).ConfigureAwait(false);
                    if (height != null)
                    {
                        // 回执已验证（height 为区块高度，只用于核验），确认时间记真实 UTC 时间。
                        await ledger.FirstConfirmedAsync(row.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), token).ConfigureAwait(false);
                        firstConfirmed = true;
                    }
                    else if (failure != null)
                    {
                        await ledger.ResetFirstAsync(row.Id, token).ConfigureAwait(false);
                        firstHashNow = "";
                    }
                    else
                    {
                        throw new TimeoutException("第一笔交易仍未出现已固化回执；请稍后按哈希核实 " + firstHashNow);
                    }
                }
                if (!firstConfirmed)
                {
                    var facts = await ReadChainFactsAsync(node, main, row.MatchedAddress, row.CAddress, amountSun, feeLimitSun, token).ConfigureAwait(false);
                    // 首笔模拟与首笔实际扣款同用 facts.FirstDebitSun（金额 + 0.01 留存）。
                    var fresh = facts.MatchedConfirmedUnactivated == true || facts.MatchedUsdt is < ReserveUsdtAmount;
                    var firstAmountSun = facts.FirstDebitSun;
                    var reserveSun = facts.ReserveSun;
                    // 首笔必然从主钱包扣 USDT：余额读不到就是未核实，必须停下。
                    if (facts.MainUsdtSun is not { } availableUsdt)
                    {
                        var message = $"首笔将转出 {UsdtAmount.SunText(firstAmountSun)}" + (reserveSun > 0 ? "（含 0.01 USDT 留存）" : "") + "，但未取得主钱包 USDT 余额，无法核实，已停止执行。";
                        await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                        return new(DisbursementState.Failed, message, "", "");
                    }
                    if (availableUsdt < firstAmountSun)
                    {
                        var message = $"主钱包 USDT 不足：现有 {UsdtAmount.SunText(availableUsdt)}，需要 {UsdtAmount.SunText(firstAmountSun)}" +
                                      (reserveSun > 0 ? "（含 0.01 USDT 留存）" : "");
                        await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                        return new(DisbursementState.Failed, message, "", "");
                    }
                    // 第一笔模拟被节点明确否决（REVERT 等）、模拟成功但缺能量值、或读取失败：
                    // 先于一切外部支出停止——激活款、租赁订单、TRX 补款、USDT 广播统统不发生。
                    if (facts.FirstFees is not { EnergyUsed: > 0 })
                    {
                        var message = facts.FirstFees == null
                            ? "第一笔网络费未知，等待节点读取（未取得费用估算）。"
                            : facts.FirstFees.SimulationStatus == FeeSimulationStatus.Unknown
                                ? "第一笔网络费未知，等待节点读取：" +
                                  (facts.FirstFees.ReadIssue.Length > 0 ? facts.FirstFees.ReadIssue : "未取得费用估算")
                                : "第一笔网络费" + (facts.FirstFees.SimulationStatus == FeeSimulationStatus.Incomplete ? "待核实" : "未能取得节点估算") +
                                  "，已停止执行（未发生任何广播与租赁）：" +
                                  (facts.FirstFees.ReadIssue.Length > 0 ? facts.FirstFees.ReadIssue : "节点未提供模拟结果");
                        await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                        return new(DisbursementState.Failed, message, "", "");
                    }
                    var firstDecision = await DecideAsync(facts.FirstFees, token).ConfigureAwait(false);
                    var (rentLots, rentEnergy, rentTrx) = fresh ? await PlanFreshRentalAsync(UnactivatedBurnTrx(feeLimitSun), token).ConfigureAwait(false) : default;
                    // 与预检同一判断：有支出而费用未核实 → 立即停止（先于审批与一切外部支出），缺哪项说哪项。
                    // 平台租金、链上带宽费与激活支出（含激活转账自身的带宽费）分别核算。
                    var (firstReserve, firstMissing) = FirstHopReserve(firstDecision, facts.FirstFees, feeLimitSun,
                        rentLots > 0 ? UsdtAmount.FromSun(ActivationDustSun) + (facts.FirstFees?.BandwidthTrx ?? 0m) : 0m);
                    if (firstMissing.Length > 0)
                    {
                        await ledger.FailAsync(row.Id, firstMissing, token).ConfigureAwait(false);
                        return new(DisbursementState.Failed, firstMissing, "", "");
                    }
                    var secondPlan = rentLots > 0
                        ? new EnergyPaymentDecision(EnergyPaymentAction.Rent, UnactivatedEnergyNeed, 0, rentLots, rentEnergy, rentTrx,
                            UnactivatedBurnTrx(feeLimitSun), "匹配地址首次使用，已租赁能量")
                        : facts.MatchedConfirmedUnactivated == true
                            ? EnergyPaymentDecision.Burn(UnactivatedEnergyNeed, 0, UnactivatedBurnTrx(feeLimitSun),
                                "匹配地址尚未在链上激活，按标准 USDT 转账能量燃烧处理")
                            : await DecideAsync(facts.SecondFees, token).ConfigureAwait(false);
                    long fundSun;
                    try
                    {
                        // 先核对确认范围（租金不得超过确认价），全部通过后才允许任何外部支出。
                        EnergyPaymentDecision.CheckApproval(main, approvedFees?.MainAddress, approvedFees?.FirstEnergy.Decision, firstDecision);
                        EnergyPaymentDecision.CheckApproval(row.MatchedAddress, approvedFees?.MatchedAddress, approvedFees?.SecondEnergy.Decision, secondPlan);
                        fundSun = ApprovedSupplement(facts, secondPlan);
                    }
                    catch (RentalQuoteChangedException change) when (row.State == DisbursementState.AwaitingConfirmation &&
                        row.FeeHash.Length == 0 && row.FirstHash.Length == 0 && row.SecondHash.Length == 0 &&
                        row.FirstBroadcastUtc == 0 && row.FirstConfirmedUtc == 0 && row.SecondBroadcastUtc == 0 && row.CompletedUtc == 0)
                    {
                        await ledger.RequestFreshFeeConfirmationAsync(row.Id, change.Message, token).ConfigureAwait(false);
                        return new(DisbursementState.AwaitingConfirmation, change.Message, "", "");
                    }
                    // 留存 0.01 也是主钱包的真实出账：单笔与每日上限都按首笔实际金额核算。
                    if (firstAmountSun > singleSun)
                    {
                        var message = $"首笔转出 {UsdtAmount.SunText(firstAmountSun)}（含 0.01 USDT 留存）超过单笔上限 {options.SingleLimit:0.######} USDT";
                        await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                        return new(DisbursementState.Failed, message, "", "");
                    }
                    if (firstAmountSun + spent > UsdtAmount.ToSun(options.DailyLimit))
                    {
                        var message = $"今日已完成 {UsdtAmount.SunText(spent)} USDT，本笔首笔转出 {UsdtAmount.SunText(firstAmountSun)}（含 0.01 USDT 留存）将超过每日上限 {options.DailyLimit:0.######} USDT";
                        await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                        return new(DisbursementState.Failed, message, "", "");
                    }
                    // 先核对第一笔费用与主钱包付款余额（与预检同一判断），全部满足后才执行外部支出（激活、租赁、补款）。
                    var firstBurnNeed = firstReserve is { } reserve ? UsdtAmount.ToSun(reserve) : 0L;
                    var rentedFirst = firstDecision?.Action == EnergyPaymentAction.Rent;
                    var required = (rentedFirst ? 0 : firstBurnNeed) + fundSun;
                    if (required > 0 && facts.MainTrxSun is not { } mainTrx)
                    {
                        var message = $"本次有支出（第一笔费用与费用补充共约 {UsdtAmount.SunText(required)} TRX），但未取得主钱包 TRX 余额，无法核实付款能力，已停止执行。";
                        await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                        return new(DisbursementState.Failed, message, "", "");
                    }
                    if (facts.MainTrxSun is { } trx && trx < required)
                    {
                        var message = DescribeFirstReserve(facts.FirstFees, UsdtAmount.FromSun(required - fundSun),
                            UsdtAmount.FromSun(fundSun), UsdtAmount.FromSun(trx));
                        if (facts.FirstFees is { ReadIssue.Length: > 0 } fees) message += " · " + fees.ReadIssue;
                        await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                        return new(DisbursementState.Failed, message, "", "");
                    }
                    // 广播前的费用方案留痕：第一笔能量决策、预留、费用补充，与订单日志一起构成对账凭据。
                    Log($"第一笔能量方案 · {firstDecision?.Action.ToString() ?? "未知"} · {firstDecision?.Reason}");
                    Log($"第一笔预留 {UsdtAmount.SunText(required - fundSun)} TRX；费用补充 {UsdtAmount.SunText(fundSun)} TRX；主钱包可用 {UsdtAmount.SunText(facts.MainTrxSun.GetValueOrDefault())} TRX");
                    if (rentLots > 0)
                    {
                        // 匹配地址首次使用：先打 0.000001 TRX 激活（TRON4U 要求账户已激活），再租能量；
                        // 租赁未在期限内委托按「待核对」暂停支出（台账保留哈希），绝不退回燃烧继续花钱。
                        if (facts.MatchedConfirmedUnactivated == true)
                            await FundTrxAsync(row.Id, node, main, row.MatchedAddress, ActivationDustSun, mainKey, deadline, token).ConfigureAwait(false);
                        await RentForHopAsync(row.MatchedAddress, secondPlan!, rentalNotes, token).ConfigureAwait(false);
                        alreadyFunded = true;
                        matchedRentedPlan = secondPlan;
                    }
                    if (rentedFirst) await RentForHopAsync(main, firstDecision!, rentalNotes, token).ConfigureAwait(false);
                    if (fundSun > 0)
                    {
                        await FundTrxAsync(row.Id, node, main, row.MatchedAddress, fundSun, mainKey, deadline, token).ConfigureAwait(false);
                        alreadyFunded = true;
                    }

                    var firstPayment = DirectPayment.FromSun(main, row.MatchedAddress, firstAmountSun, feeLimitSun);
                    var firstSigned = await direct.SignAsync(firstPayment, mainKey, token).ConfigureAwait(false);
                    // 先落盘哈希再广播：节点一旦受理，台账必有记录；节点明确拒绝时回滚。
                    await ledger.FirstBroadcastAsync(row.Id, firstSigned.Hash, firstAmountSun, token).ConfigureAwait(false);
                    var (firstState, firstDetail) = await direct.BroadcastAsync(node, firstSigned, token, "第一笔 USDT").ConfigureAwait(false);
                    if (firstState == DirectPaymentState.NodeRejected)
                    {
                        await ledger.ResetFirstAsync(row.Id, token).ConfigureAwait(false);
                        var message = "第一笔广播被节点拒绝（未上链）：" + firstDetail;
                        await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                        return new(DisbursementState.Failed, message, "", "");
                    }
                    firstHashNow = firstSigned.Hash;
                    var (firstHeight, firstFailure) = await PollUsdtAsync(node, firstSigned.Hash, main, row.MatchedAddress, firstAmountSun, deadline, token).ConfigureAwait(false);
                    if (firstHeight != null)
                    {
                        await ledger.FirstConfirmedAsync(row.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), token).ConfigureAwait(false);
                        firstConfirmed = true;
                    }
                    else if (firstFailure != null)
                    {
                        var message = "第一笔链上执行失败：" + firstFailure + "；可重新确认执行";
                        await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                        return new(DisbursementState.Failed, message, firstSigned.Hash, "");
                    }
                    else
                    {
                        throw new TimeoutException("第一笔已广播但未在期限内确认；请按哈希人工核实 " + firstSigned.Hash);
                    }
                }
            }

            // ── 第二笔：匹配地址 → C ──
            {
                var facts = await ReadChainFactsAsync(node, main, row.MatchedAddress, row.CAddress, amountSun, feeLimitSun, token).ConfigureAwait(false);
                // 第一笔已确认：第二笔只按链上真实数据复核，绝不再采用固定估算继续支出。
                // 拿不到「已激活」的账户确认或拿不到真实能量估算，一律停止后续广播；已确认的转账与费用补充记录保留。
                if (facts.MatchedConfirmedUnactivated != false || facts.SecondFees is not { EnergyUsed: > 0 })
                    throw new RentalBillingHoldException(
                        "第二笔前未能核实匹配地址已激活及其真实网络费，已停止后续支出；已确认的转账与费用补充记录均保留，请人工核实后重新确认。");
                long fundSun;
                if (matchedRentedPlan is { } rentedPlan)
                {
                    // 首次准备已在第一笔前租好能量：沿用确认方案，不重复租赁、不重新决策。
                    EnergyPaymentDecision.CheckApproval(row.MatchedAddress, approvedFees?.MatchedAddress, approvedFees?.SecondEnergy.Decision, rentedPlan);
                    fundSun = ApprovedSupplement(facts, rentedPlan);
                }
                else
                {
                    var secondDecision = await DecideAsync(facts.SecondFees, token).ConfigureAwait(false);
                    EnergyPaymentDecision.CheckApproval(row.MatchedAddress, approvedFees?.MatchedAddress, approvedFees?.SecondEnergy.Decision, secondDecision);
                    fundSun = ApprovedSupplement(facts, secondDecision);
                    if (secondDecision?.Action == EnergyPaymentAction.Rent)
                    {
                        await RentForHopAsync(row.MatchedAddress, secondDecision, rentalNotes, token).ConfigureAwait(false);
                    }
                    else if (fundSun > 0)
                    {
                        await FundTrxAsync(row.Id, node, main, row.MatchedAddress, fundSun, mainKey, deadline, token).ConfigureAwait(false);
                    }
                }

                var secondPayment = DirectPayment.FromSun(row.MatchedAddress, row.CAddress, amountSun, feeLimitSun);
                var secondSigned = await direct.SignAsync(secondPayment, matchedKey, token).ConfigureAwait(false);
                // 先落盘哈希再广播：节点一旦受理，台账必有记录；节点明确拒绝时回滚第二笔哈希（首笔记录保留）。
                await ledger.SecondBroadcastAsync(row.Id, secondSigned.Hash, token).ConfigureAwait(false);
                var (secondState, secondDetail) = await direct.BroadcastAsync(node, secondSigned, token, "第二笔 USDT").ConfigureAwait(false);
                if (secondState == DirectPaymentState.NodeRejected)
                {
                    try { await ledger.ClearSecondHashAsync(row.Id, secondSigned.Hash, token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException) { }
                    var message = "第二笔广播被节点拒绝（未上链；首笔 USDT 已在匹配地址）：" + secondDetail + "；可重新确认执行，将自动跳过第一笔";
                    await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                    return new(DisbursementState.Failed, message, firstHashNow, "");
                }
                await ledger.SecondBroadcastAsync(row.Id, secondSigned.Hash, token).ConfigureAwait(false);
                var (secondHeight, secondFailure) = await PollUsdtAsync(node, secondSigned.Hash, row.MatchedAddress, row.CAddress, amountSun, deadline, token).ConfigureAwait(false);
                if (secondHeight != null)
                {
                    await ledger.CompleteAsync(row.Id, token).ConfigureAwait(false);
                    var feeNote = (await Task.Run(() => ledger.Find(row.Id)).ConfigureAwait(false))?.FeeHash is { Length: > 0 } feeHash
                        ? $"；费用补充 {feeHash}" : "";
                    var rentNote = rentalNotes.Count > 0 ? $"；自动租赁 {string.Join("、", rentalNotes)}" : "";
                    return new(DisbursementState.Completed,
                        $"两跳转账已完成：主钱包 → 匹配地址（{firstHashNow}）→ C（{secondSigned.Hash}）{feeNote}{rentNote}",
                        firstHashNow, secondSigned.Hash);
                }
                if (secondFailure != null)
                {
                    var message = "第二笔链上执行失败：" + secondFailure + "；首笔 USDT 已转入匹配地址，可重新确认执行（将自动跳过第一笔）";
                    await ledger.FailAsync(row.Id, message, token).ConfigureAwait(false);
                    return new(DisbursementState.Failed, message, firstHashNow, secondSigned.Hash);
                }
                throw new TimeoutException("第二笔已广播但未在期限内确认；请按哈希人工核实 " + secondSigned.Hash);
            }
        }
        catch (RentalBillingHoldException hold)
        {
            using var save = new CancellationTokenSource(TimeSpan.FromSeconds(7));
            try { await ledger.MarkManualReviewAsync(row.Id, hold.Message, save.Token).ConfigureAwait(false); }
            catch (Exception ex)
            {
                throw new RentalBillingHoldException(hold.Message + $" 本地任务状态写入失败（{ex.GetType().Name}），请核对租赁订单。");
            }
            var recorded = ledger.Find(row.Id);
            return new(DisbursementState.ManualReview, hold.Message, recorded?.FirstHash ?? "", recorded?.SecondHash ?? "");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mainKey);
            if (matchedKey != null) CryptographicOperations.ZeroMemory(matchedKey);
        }
    }

    private sealed record ChainFacts(long? MainUsdtSun, long? MainTrxSun, decimal? MatchedTrx, bool? MatchedConfirmedUnactivated,
        decimal? MatchedUsdt, DirectPaymentFees? FirstFees, DirectPaymentFees? SecondFees, long FirstDebitSun, long ReserveSun);

    private static async Task<DirectPaymentFees> ReadFeesAsync(CancellationToken token, Func<Task<DirectPaymentFees>> read)
    {
        DirectPaymentFees result;
        try { result = await read().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        { result = DirectPaymentFees.Unavailable(ex); }
        // 节点抖动、限流、模拟偶发失败都自动重读（最多再试两次，每次间隔 3 秒）：拿不到有效能量值就重试，不再一票否决。
        for (var attempt = 0; result.EnergyUsed is not > 0 && attempt < 2; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            try { result = await read().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            { result = DirectPaymentFees.Unavailable(ex); }
        }
        return result;
    }

    internal static string DescribeFirstReserve(DirectPaymentFees? fees, decimal firstReserve, decimal supplement, decimal available)
    {
        var source = fees?.EnergyUsed is not > 0 ? "第一笔能量估算未取得，实际网络费未知。"
            : fees.TotalTrx is { } total ? $"第一笔节点估算的直接网络费为 {total:0.######} TRX。" : "第一笔能量已取得，直接网络费尚不完整。";
        var extra = supplement > 0 ? $"，另需费用补充 {supplement:0.######} TRX" : "";
        return $"{source}主钱包 TRX 未达到本地预留条件。可用 {available:0.######} TRX，第一笔预留 {firstReserve:0.######} TRX{extra}。";
    }

    /// <summary>读取执行前双方余额与两跳费用，未取得的值保留为 null。匹配地址未激活时按零资源 + 标准能量估算处理。
    /// 首笔模拟与首笔实际扣款都用 FirstDebitSun（金额 + 0.01 留存），保证「模拟多少就扣多少」。</summary>
    private async Task<ChainFacts> ReadChainFactsAsync(NodeConnection node, string main, string matched, string cAddress,
        long amountSun, long feeLimitSun, CancellationToken token)
    {
        async Task<long?> Safe(Func<Task<long>> read)
        {
            try { return await read().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested) { return null; }
        }
        var matchedAccountTask = ReadMatchedAccountAsync(node, matched, token);
        var matchedUsdtTask = Safe(() => transfers.GetTrc20BalanceAsync(node, MainWalletAsset.TronUsdt, matched, token));
        await Task.WhenAll(matchedAccountTask, matchedUsdtTask).ConfigureAwait(false);
        var account = matchedAccountTask.Result;
        var matchedUsdtSun = matchedUsdtTask.Result;
        // 未激活只说明链上没有 TRX/能量账户；代币合约可能仍记有余额，余额一律以合约 balanceOf 为准。
        var matchedUsdt = matchedUsdtSun is { } sun ? UsdtAmount.FromSun(sun) : (decimal?)null;
        var fresh = account.ConfirmedUnactivated == true || matchedUsdt is < ReserveUsdtAmount;
        var reserveSun = fresh ? UsdtAmount.ToSun(Math.Max(0m, ReserveUsdtAmount - matchedUsdt.GetValueOrDefault())) : 0;
        var firstDebitSun = amountSun + reserveSun;

        var usdtTask = Safe(() => transfers.GetTrc20BalanceAsync(node, MainWalletAsset.TronUsdt, main, token));
        var trxTask = Safe(() => transfers.GetTrxBalanceAsync(node, main, token));
        var firstTask = ReadFeesAsync(token, () => direct.EstimateFeesAsync(DirectPayment.FromSun(main, matched, firstDebitSun, feeLimitSun), token));
        var secondTask = ReadFeesAsync(token, async () =>
            account.ConfirmedUnactivated == true
                ? UnactivatedFees(feeLimitSun)
                : await direct.EstimateFeesAsync(DirectPayment.FromSun(matched, cAddress, amountSun, feeLimitSun), token).ConfigureAwait(false));
        await Task.WhenAll(usdtTask, trxTask, firstTask, secondTask).ConfigureAwait(false);
        return new(usdtTask.Result, trxTask.Result, account.Amount, account.ConfirmedUnactivated,
            matchedUsdt, firstTask.Result, secondTask.Result, firstDebitSun, reserveSun);
    }

    /// <summary>读取匹配地址账户快照（三态）：已激活 → (余额, false)；确认未激活 → (0, true)；未读到 → (null, null)。</summary>
    private async Task<(decimal? Amount, bool? ConfirmedUnactivated, string? Issue)> ReadMatchedAccountAsync(
        NodeConnection node, string address, CancellationToken token)
    {
        try
        {
            var snapshot = await transfers.ReadAccountSnapshotAsync(node, address, token).ConfigureAwait(false);
            return snapshot.Activated ? (UsdtAmount.FromSun(snapshot.TrxSun), false, null) : (0m, true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            return (null, null, "中间钱包 TRX · " + OperationDiagnostics.BalanceReadFailure(ex));
        }
    }

    /// <summary>节点确认账户尚未激活时的标准估算：无法在链上模拟，按典型 USDT 转账能量与燃烧兜底值计。</summary>
    private const long UnactivatedEnergyNeed = 65_000;
    /// <summary>匹配地址首次使用的激活转账：0.000001 TRX（1 sun，仅带宽费）。</summary>
    private const long ActivationDustSun = 1;
    /// <summary>首笔多转并留存在匹配地址的 USDT：让地址保持非零余额，下次转 U 到该地址免双倍能量（新账户存储写入）。</summary>
    private const decimal ReserveUsdtAmount = 0.01m;

    private static decimal UnactivatedBurnTrx(long feeLimitSun) =>
        Math.Min(UsdtAmount.FromSun(feeLimitSun), UnknownFeeFallbackTrx);

    private static DirectPaymentFees UnactivatedFees(long feeLimitSun) => new(
        EnergyUsed: UnactivatedEnergyNeed, Bandwidth: 345,
        EnergyTrx: UnactivatedBurnTrx(feeLimitSun), BandwidthTrx: 0m,
        GrossEnergyTrx: UnactivatedBurnTrx(feeLimitSun), GrossBandwidthTrx: 0m,
        "匹配地址尚未在链上激活，按标准 USDT 转账能量估算；第一笔到账后第二笔前会重新核实。",
        AvailableEnergy: 0);

    /// <summary>匹配地址首次使用时的租赁方案：按标准能量缺口租 1–N 份。报价不可用、库存/平台余额不足、
    /// 或租金不低于直接燃烧（含带宽）时返回 (0,0,0) —— 不能只看报价就认定租赁更省。</summary>
    private async Task<(int Lots, long Energy, decimal Trx)> PlanFreshRentalAsync(decimal burnFallbackTrx, CancellationToken token)
    {
        if (rentalQuoteAsync == null) return default;
        EnergyRentalOffer? offer;
        try { offer = await rentalQuoteAsync(token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { offer = null; }
        if (offer is not { UnitEnergy: > 0, LotPrice: > 0 }) return default;
        var lots = (int)((UnactivatedEnergyNeed - 1) / offer.UnitEnergy + 1);
        var energy = checked(lots * offer.UnitEnergy);
        var trx = checked(lots * offer.LotPrice);
        if (offer.Stock < energy || offer.PlatformBalanceTrx < trx) return default;
        // 与直接燃烧对比：租赁不便宜就不租（燃烧兜底估算为本地参考值）。
        if (trx >= burnFallbackTrx) return default;
        return (lots, energy, trx);
    }

    /// <summary>一跳的能量付费决策：现有能量够用不租；缺口按租金 vs 燃烧取更低。租赁服务不可用时一律按燃烧。</summary>
    private async Task<EnergyPaymentDecision?> DecideAsync(DirectPaymentFees? fees, CancellationToken token)
    {
        if (fees?.EnergyUsed is not { } used || used <= 0) return null;
        var available = fees.AvailableEnergy ?? 0;
        var burn = (fees.EnergyTrx ?? fees.GrossEnergyTrx ?? 0m) + (fees.BandwidthTrx ?? fees.GrossBandwidthTrx ?? 0m);
        if (used <= available) return EnergyPaymentDecision.UseExisting(used, available);
        if (rentalQuoteAsync == null) return EnergyPaymentDecision.Burn(used - available, available, burn, "未配置能量租赁服务，按燃烧处理");
        EnergyRentalOffer? offer;
        try { offer = await rentalQuoteAsync(token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { offer = null; }
        if (offer == null) return EnergyPaymentDecision.Burn(used - available, available, burn, "能量租赁报价不可用，按燃烧处理");
        try
        {
            return EnergyPaymentDecision.Evaluate(used, available, burn, offer.UnitEnergy, offer.LotPrice, offer.PlatformBalanceTrx, offer.Stock)
                .ReviewRentalCosts(fees.EnergyTrx, fees.BandwidthTrx);
        }
        catch (OverflowException)
        {
            throw new RentalBillingHoldException("租赁报价数值超出范围，已暂停支出。");
        }
    }

    private async Task RentForHopAsync(string owner, EnergyPaymentDecision decision, List<string> notes, CancellationToken token)
    {
        if (rentAsync == null) throw new RentalBillingHoldException("本次确认的租赁服务不可用，已暂停支出。");
        EnergyRentalOutcome? rent;
        try
        {
            rent = await rentAsync(owner, decision.Lots, decision.RentEnergy, decision.RentTrx, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not RentalBillingHoldException)
        {
            throw new RentalBillingHoldException($"租赁请求结果待核对（{ex.GetType().Name}）。已暂停支出，请在设置中核对地址 {owner} 的租赁订单。");
        }
        // 订单失败/未核实一律停止，由用户核对后手动重试：绝不自动补单（可能重复扣费）。
        var receipt = decision.RequireReceipt(owner, rent);
        notes.Add($"{owner} 租 {receipt.Energy:N0} 能量（订单 {receipt.OrderId}）");
        Log($"租赁下单成功 · {owner} · 订单 {receipt.OrderId} · {receipt.Energy:N0} 能量（租金 {decision.RentTrx:0.######} TRX）");
        // 平台标记「已委托」不等于链上已到账：以链上实时可用能量为准，未到账前绝不继续广播。
        await EnsureDelegatedEnergyAsync(owner, decision.NeededEnergy, token).ConfigureAwait(false);
    }

    /// <summary>委托到账轮询次数（每 3 秒一次）：实测平台委托常在 60–90 秒后才到链上，等满再停。</summary>
    internal static int EnergyArrivalAttempts = 30;

    /// <summary>轮询链上可用能量直到覆盖本跳需要（3 秒一次，最多约 90 秒）。委托未到账即暂停支出，绝不带病广播。</summary>
    private async Task EnsureDelegatedEnergyAsync(string owner, long neededEnergy, CancellationToken token)
    {
        var node = await direct.CurrentNodeAsync(token).ConfigureAwait(false);
        for (var attempt = 0; attempt < EnergyArrivalAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var available = await transfers.ReadEnergyLimitAsync(node, owner, token).ConfigureAwait(false);
            if (available is { } energy && energy >= neededEnergy)
            {
                Log($"租赁委托已到账 · {owner} · 可用能量 {energy:N0} ≥ 需要 {neededEnergy:N0}");
                return;
            }
            if (attempt == EnergyArrivalAttempts - 1) break;
            await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
        }
        throw new RentalBillingHoldException(
            $"租赁订单已确认，但 {owner} 链上可用能量尚未覆盖需要 {neededEnergy:N0}，已暂停支出；请核对平台订单与委托交易后再继续。");
    }

    private void Log(string line) => ActivityLog?.Invoke(line);

    private async Task CheckOpenBillsAsync(string main, string other, CancellationToken token)
    {
        if (checkRentalJournalAsync == null)
        {
            if (rentAsync != null) throw new RentalBillingHoldException("租赁台账检查不可用，已暂停支出。");
            return;
        }
        await checkRentalJournalAsync(main, token).ConfigureAwait(false);
        if (other != main) await checkRentalJournalAsync(other, token).ConfigureAwait(false);
    }

    /// <summary>燃烧路径的费用需求（sun，含 1.5 倍余量并受费用上限约束）；无估算时按 30 TRX 兜底。</summary>
    private static long BurnNeed(EnergyPaymentDecision? decision, long feeLimitSun) =>
        UsdtAmount.ToSun(BurnNeedTrx(decision, feeLimitSun));

    /// <summary>燃烧路径的费用需求（TRX）。</summary>
    private static decimal BurnNeedTrx(EnergyPaymentDecision? decision, long feeLimitSun)
    {
        // 三态：未知（null，或燃烧费用未取得）→ 固定兜底（不冒充实际需求）；已知零燃烧（能量已够 / 已租）→ 0；
        // 已知正值 → ×1.5 余量、受每笔费用上限约束。
        if (decision == null) return Math.Min(UsdtAmount.FromSun(feeLimitSun), UnknownFeeFallbackTrx);
        if (decision.Action is EnergyPaymentAction.UseExisting or EnergyPaymentAction.Rent) return 0m;
        if (decision.BurnTrx > 0m) return Math.Min(UsdtAmount.FromSun(feeLimitSun), decision.BurnTrx * FeeMargin);
        return Math.Min(UsdtAmount.FromSun(feeLimitSun), UnknownFeeFallbackTrx);
    }

    /// <summary>第一笔的本地费用预留（TRX），预检与执行共用同一判断。能量、带宽、平台租金、激活支出分别核算；
    /// Missing 非空 = 有支出但费用未核实，必须停止。activationTrx 为本次计划的激活转账（含其费用）。</summary>
    private static (decimal? Reserve, string Missing) FirstHopReserve(EnergyPaymentDecision? decision,
        DirectPaymentFees? fees, long feeLimitSun, decimal activationTrx = 0m)
    {
        if (decision == null || fees is not { EnergyUsed: > 0 }) return (null, ""); // 模拟闸门单独负责（已停止）
        var cap = UsdtAmount.FromSun(feeLimitSun);
        decimal energyReserve;
        switch (decision.Action)
        {
            case EnergyPaymentAction.Rent:
                // 平台租金（确认价）＋链上仍需自付的带宽费：租金不覆盖带宽，两者分开核算。
                if (fees.BandwidthTrx is not { } rentBandwidth)
                    return (null, "第一笔网络费未知：已租能量，但缺少带宽费数值，已暂停执行。");
                energyReserve = decision.RentTrx + rentBandwidth;
                break;
            case EnergyPaymentAction.UseExisting:
                // 能量已够：唯一支出是带宽费，保留已算出的带宽费；读不到就是未核实。
                if (fees.BandwidthTrx is not { } bandwidth)
                    return (null, "第一笔网络费未知：能量已够用，但缺少带宽费数值，已暂停执行。");
                energyReserve = bandwidth;
                break;
            default: // Burn：能量与带宽分别计费，分别核实，缺哪项说哪项。
                if (fees.EnergyTrx == null)
                    return (null, "第一笔网络费未知：缺少能量单价，已暂停执行。");
                if (fees.BandwidthTrx == null)
                    return (null, "第一笔网络费未知：缺少带宽费数值，已暂停执行。");
                energyReserve = Math.Min(cap, fees.EnergyTrx.Value * (decimal)FeeMargin) + fees.BandwidthTrx.Value;
                break;
        }
        return (energyReserve + activationTrx, "");
    }

    /// <summary>落盘可恢复失败；状态不允许时静默忽略（例如第一笔待确认行缺钥，交由调用方决定）。</summary>
    private async Task FailQuietlyAsync(long taskId, string message, CancellationToken token)
    {
        try { await ledger.FailAsync(taskId, message, token).ConfigureAwait(false); }
        catch (InvalidOperationException) { }
    }

    /// <summary>从主钱包向匹配地址补足一笔 TRX 费用（先于 USDT 广播，失败绝不牵连 USDT）。</summary>
    private async Task FundTrxAsync(long taskId, NodeConnection node, string main, string matched, long fundSun,
        byte[] mainKey, TimeSpan deadline, CancellationToken token)
    {
        var signed = await direct.SignTrxAsync(main, matched, fundSun, mainKey, token).ConfigureAwait(false);
        // 先落盘哈希再广播：节点一旦受理，台账里就必须已有记录，程序退出或落库失败也不会出现「空哈希」，
        // 重开后按哈希对账，而不是当作未付再付一次。
        await ledger.RecordFeeHashAsync(taskId, signed.Hash, token).ConfigureAwait(false);
        var (state, detail) = await direct.BroadcastAsync(node, signed, token, "TRX 费用补充").ConfigureAwait(false);
        if (state == DirectPaymentState.NodeRejected)
        {
            // 节点明确拒绝（不可能上链）：清掉刚落盘的哈希，任务保持可安全重试。
            try { await ledger.ClearFeeHashAsync(taskId, signed.Hash, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException) { }
            throw new InvalidOperationException("费用补充被节点拒绝（未上链）：" + detail);
        }
        var (height, failure) = await direct.PollTrxReceiptAsync(node, signed.Hash, deadline, token).ConfigureAwait(false);
        if (failure != null) throw new InvalidOperationException("费用补充链上失败：" + failure + "（哈希 " + signed.Hash + "）");
        if (height == null) throw new TimeoutException("费用补充交易提交结果未知，请先对账：" + signed.Hash);
    }

    /// <summary>轮询 solidified 回执直到转账事件被逐项核验或证实失败。超时返回 (null, null)，由调用方决定落盘。</summary>
    private async Task<(long? Height, string? Failure)> PollUsdtAsync(NodeConnection node, string hash, string owner,
        string recipient, long amountSun, TimeSpan deadline, CancellationToken token)
    {
        var end = DateTimeOffset.UtcNow + deadline;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var (height, failure) = await direct.ReadUsdtReceiptAsync(node, hash, owner, recipient, amountSun, token).ConfigureAwait(false);
            if (height != null || failure != null) return (height, failure);
            if (DateTimeOffset.UtcNow >= end) return (null, null);
            await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
        }
    }
}
