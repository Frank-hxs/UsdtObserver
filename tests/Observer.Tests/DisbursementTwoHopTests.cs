using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

/// <summary>两跳执行：验证台账状态推进、两跳顺序、费用补充与「广播后绝不重试」语义。全部离线（FakeNode），不触碰真实链。</summary>
public sealed class DisbursementTwoHopTests : IAsyncDisposable
{
    private static readonly string Recipient = TronAddress.FromHex("41" + new string('2', 40));
    private const string EventTopic = "ddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
    private const long AmountSun = 100_000;
    private const long FeeLimitSun = 30_000_000;
    /// <summary>覆盖全额能量的确认上限（65,000 × 420 = 27.3 TRX 全额 + 带宽，30 TRX 不够时用这个）。</summary>
    private const long FeeLimitSunForGross = 60_000_000;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverTests", Guid.NewGuid().ToString("N"));
    private readonly FakeNode _node = new();
    private string _matchedAddress = "";

    private async Task<(MySqlMainWalletStore Wallets, DisbursementStore Ledger, DisbursementRow Row, byte[] MatchedKey)> ArrangeAsync()
    {
        var fixture = await MySqlShardFixture.CreateAsync(1);
        await fixture.ReserveMainWalletDatabaseAsync();
        await fixture.ReserveHistoryDatabaseAsync();
        await fixture.ReserveDirectDatabaseAsync();
        _fixtures.Add(fixture);
        _vaultPaths.Add(fixture.VaultPath);
        var wallets = new MySqlMainWalletStore(fixture.VaultPath);
        await wallets.ImportPrivateKeyAsync("main", RandomNumberGenerator.GetBytes(32));
        var preference = await wallets.OutgoingPreferenceAsync();
        Assert.NotNull(preference.Wallet);
        var matchedKey = RandomNumberGenerator.GetBytes(32);
        _matchedAddress = TronWalletGenerator.DeriveAddress(matchedKey);
        _node.MatchedAddress = _matchedAddress;
        var ledger = new DisbursementStore(Path.Combine(_root, "disbursements.db"));
        ledger.Initialize();
        Assert.True(await ledger.RecordAsync(51, "watch", Recipient, "TB", 800_010, AmountSun, DisbursementAmountMode.Fixed));
        var row = ledger.FindByObservation(51)!;
        await ledger.ApplyMatchAsync(row.Id, _matchedAddress, "plain:fixture", 4, 1, DisbursementState.AwaitingConfirmation);
        return (wallets, ledger, ledger.Find(row.Id)!, matchedKey);
    }

    private readonly List<MySqlShardFixture> _fixtures = [];
    private readonly List<string> _vaultPaths = [];

    private DisbursementPaymentService Service(MySqlMainWalletStore wallets, DisbursementStore ledger, Func<CancellationToken, Task<byte[]?>> key,
        Func<CancellationToken, Task<EnergyRentalOffer?>>? quote = null,
        Func<string, int, long, decimal, long, CancellationToken, Task<EnergyRentalOutcome?>>? rent = null) =>
        new(new DirectPaymentService(wallets, WalletHistoryStore.ForMainWallets(_vaultPaths[^1])!,
                () => new NodeConnection(Chain.Tron, "https://fixture.invalid", ""), _node, null, new HttpClient(_node)),
            wallets, ledger, key, new TronTransferClient(new HttpClient(_node)), quote,
            rent == null ? null : (o, l, e, p, n, t, _) => rent(o, l, e, p, n, t),
            (_, _) => Task.CompletedTask);

    [MySqlFact]
    public async Task TwoHopsBroadcastInOrderAndCompleteTheLedger()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.Completed, outcome.State);
        Assert.Equal(2, _node.Broadcasts);
        Assert.Equal(row.MatchedAddress, _node.Transfers[0].To);
        Assert.Equal(row.CAddress, _node.Transfers[1].To);
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(DisbursementState.Completed, saved.State);
        Assert.Equal(outcome.FirstHash, saved.FirstHash);
        Assert.Equal(outcome.SecondHash, saved.SecondHash);
        Assert.Equal(0.1m, saved.Amount);
        Assert.Equal(string.Empty, saved.FeeHash);
        // 代付记录明细：付款主钱包、两跳能量方案、实付 TRX 与带宽用量。
        var preference = await wallets.OutgoingPreferenceAsync();
        Assert.Equal(preference.Wallet!.Address, saved.MainAddress);
        Assert.Contains("第一笔：", saved.RentNote);
        Assert.Contains("第二笔：", saved.RentNote);
        Assert.Equal(13_374_500L, saved.FirstFeeSun);
        Assert.Equal(345L, saved.FirstNetUsage);
        Assert.Equal(13_374_500L, saved.SecondFeeSun);
        Assert.Equal(345L, saved.SecondNetUsage);
        // 转账成功后自动把匹配地址加入「收款观察」（默认 24 小时，重复不重复添加）。
        var watches = await ledger.ReadReceiptWatchesAsync();
        Assert.Contains(watches, watch => watch.Address == row.MatchedAddress && watch.WatchHours == 24);
        Assert.False(await ledger.EnsureReceiptWatchAsync(row.MatchedAddress, "重复", 24));
    }

    [MySqlFact]
    public async Task MissingMatchedKeyFailsBeforeAnyBroadcast()
    {
        var (wallets, ledger, row, _) = await ArrangeAsync();
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default));
        Assert.Equal(0, _node.Broadcasts);
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(DisbursementState.Failed, saved.State);
        Assert.Equal(string.Empty, saved.FirstHash);
    }

    [MySqlFact]
    public async Task UnconfirmedFirstHopNeverBroadcastsTheSecond()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.ConfirmReply = false;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExecuteAsync(row, 0.1m, FeeLimitSun,
            new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token));
        Assert.Equal(1, _node.Broadcasts);
        Assert.Single(_node.Transfers);
        Assert.Equal(row.MatchedAddress, _node.Transfers[0].To);
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(DisbursementState.FirstPending, saved.State);
        Assert.NotEqual(string.Empty, saved.FirstHash);
        Assert.Equal(string.Empty, saved.SecondHash);
    }

    [MySqlFact]
    public async Task RejectedBroadcastStopsBeforeSecondHop()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.RejectBroadcast = true;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Equal(0, _node.Broadcasts); // 节点明确拒绝，从未广播
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(DisbursementState.Failed, saved.State);
        Assert.Equal(string.Empty, saved.FirstHash);
    }

    [MySqlFact]
    public async Task NoReviewedSupplementStopsBeforeAnyBroadcast()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 0;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.AwaitingConfirmation, outcome.State);
        Assert.Equal(0, _node.Broadcasts);
        Assert.Empty(_node.Transfers);
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(DisbursementState.AwaitingConfirmation, saved.State);
        Assert.Equal("", saved.FeeHash);
        Assert.Equal(0, _node.MatchedBalance);
    }

    [MySqlFact]
    public async Task ResumingFirstPendingChecksReceiptAndContinuesWithoutRebroadcast()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.ConfirmReply = false;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExecuteAsync(row, 0.1m, FeeLimitSun,
            new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token));
        Assert.Equal(1, _node.Broadcasts);
        var firstHash = ledger.Find(row.Id)!.FirstHash;

        // 回执可读后重新确认执行：核对第一笔回执，跳过重发，直接完成第二跳。
        _node.ConfirmReply = true;
        var resumed = ledger.Find(row.Id)!;
        var outcome = await service.ExecuteAsync(resumed, 0.1m, FeeLimitSun, default);
        Assert.Equal(DisbursementState.Completed, outcome.State);
        Assert.Equal(2, _node.Broadcasts);
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(firstHash, saved.FirstHash);
        Assert.Equal(outcome.FirstHash, firstHash);
    }

    [MySqlFact]
    public async Task UnapprovedPlatformRentStopsBeforeAnyChargeOrBroadcast()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 0;
        var quote = new EnergyRentalOffer(65_000, 10m, 130_000, 100m);
        var charges = 0;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(quote),
            (_, _, _, _, _, _) =>
            {
                charges++;
                throw new InvalidOperationException("Unapproved expense");
            });
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.AwaitingConfirmation, outcome.State);
        Assert.Equal(outcome.State, ledger.Find(row.Id)!.State);
        Assert.Equal(0, charges);
        Assert.Equal(0, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task UnconfirmedRentalStopsFurtherSpendAndPersistsManualReview()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 0;
        var quote = new EnergyRentalOffer(65_000, 10m, 130_000, 100m);
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(quote),
            (owner, lots, energy, price, _, _) => Task.FromResult<EnergyRentalOutcome?>(
                new(false, lots, energy, price, "ORDER-2", "订单未在期限内完成委托")));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.ManualReview, outcome.State);
        Assert.Contains("ORDER-2", outcome.Message);
        Assert.Contains("ORDER-2", ledger.Find(row.Id)!.Error);
        Assert.Equal(0, _node.Broadcasts);
        Assert.Equal(0, _node.MatchedBalance);
    }

    [MySqlFact]
    public async Task ConfirmedFirstHopStopsWithoutFurtherSpendWhenSecondHopFeesStayUnknown()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 0;
        _node.MatchedUnactivated = true;
        _node.ActivateOnTransfer = false; // 模拟：补款与第一笔已转出，但节点仍查不到账户/真实费用
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        // 已有一笔转账确认、第二笔费用仍未知：停止支出并保留哈希，绝不继续花钱。
        Assert.Equal(DisbursementState.ManualReview, outcome.State);
        Assert.Contains("停止后续支出", outcome.Message);
        Assert.Equal(2, _node.Broadcasts);
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(DisbursementState.ManualReview, saved.State);
        Assert.NotEqual("", saved.FeeHash);
        Assert.Equal(saved.FirstHash, outcome.FirstHash);
        Assert.NotEqual("", saved.FirstHash);
        Assert.Equal("", saved.SecondHash);
    }

    [MySqlFact]
    public async Task FundingHashIsRecordedBeforeBroadcastAndClearedOnDefiniteRejection()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 0;
        _node.MatchedUnactivated = true;
        _node.RejectBroadcast = true;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown));
        Assert.Contains("未上链", error.Message);
        // 节点明确拒绝：先落盘的哈希已回滚，台账不留虚假补款记录，任务可安全重试。
        Assert.Equal("", ledger.Find(row.Id)!.FeeHash);
        Assert.Equal(0, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task CompletesWithStandardFallbackWhenMatchedAddressUnactivated()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 0;
        _node.MatchedUnactivated = true;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        // 未激活地址：预检按标准能量估算给出补款方案，不再因读不到余额而暂停。
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        Assert.Equal(0m, shown.MatchedTrx);
        // 固定估算 30 TRX × 1.5 余量 = 45，受每笔费用上限 30 TRX 约束 → 预留 30。
        Assert.Equal(41.4675m, shown.BurnReserveTrx);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.Completed, outcome.State);
        // 一笔 TRX 费用补充（激活账户）+ 两笔 USDT。
        Assert.Equal(3, _node.Broadcasts);
        Assert.Equal(FakeContractType.Trx, _node.Transfers[0].Type);
        Assert.Equal(row.MatchedAddress, _node.Transfers[0].To);
        Assert.Equal(41_467_500L, _node.MatchedBalance);
    }

    [MySqlFact]
    public async Task PreparesFreshMatchedAddressWithActivationRentAndReserve()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 0;
        _node.MatchedUsdt = 0m;
        _node.MatchedUnactivated = true;
        var rentals = new List<(string Owner, int Lots)>();
        var quote = new EnergyRentalOffer(65_000, 10m, 130_000, 100m);
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(quote),
            (owner, lots, energy, price, _, _) =>
            {
                lock (rentals) rentals.Add((owner, lots));
                // 租赁到账：按受益地址分别设置可用能量（委托到账核验读各自地址）。
                if (owner == _node.MatchedAddress) _node.MatchedAvailableEnergy = energy;
                else _node.MainAvailableEnergy = energy;
                return Task.FromResult<EnergyRentalOutcome?>(new(true, lots, energy, price, "ORDER-PREP", ""));
            });
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        Assert.True(shown.PrepareActivation);
        Assert.Equal(1, shown.PrepareRentLots);
        Assert.Equal(0.01m, shown.ReserveUsdt);
        Assert.Equal(0m, shown.FundTrx);

        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.Completed, outcome.State);
        // 顺序：激活 0.000001 TRX → 首笔金额+0.01 → 第二笔任务金额（留存 0.01）。
        Assert.Equal(3, _node.Broadcasts);
        Assert.Equal(FakeContractType.Trx, _node.Transfers[0].Type);
        Assert.Equal(1L, _node.Transfers[0].AmountSun);
        Assert.Equal(FakeContractType.Usdt, _node.Transfers[1].Type);
        Assert.Equal(AmountSun + 10_000, _node.Transfers[1].AmountSun);
        Assert.Equal(FakeContractType.Usdt, _node.Transfers[2].Type);
        Assert.Equal(AmountSun, _node.Transfers[2].AmountSun);
        Assert.Equal(2, rentals.Count);             // 主钱包先租（租赁失败立即停，不先花激活费），再租匹配地址
        Assert.NotEqual(row.MatchedAddress, rentals[0].Owner);
        Assert.Equal(row.MatchedAddress, rentals[1].Owner);
        // 首笔模拟金额 = 实际扣款金额（金额 + 0.01 留存）。
        Assert.Equal(AmountSun + 10_000, _node.LastSimulatedAmountSun);
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(DisbursementState.Completed, saved.State);
        Assert.NotEqual("", saved.FeeHash);          // 激活转账哈希
        Assert.Equal(AmountSun + 10_000, saved.FirstAmountSun);
        // 0.01 USDT 留存计入主钱包当日出账统计。
        Assert.Equal(AmountSun + 10_000, await ledger.DailyCompletedSunAsync());
    }

    [MySqlFact]
    public async Task ReserveCountsTowardOutflowLimits()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        await ledger.SaveSettingsAsync(new DisbursementOptions(DailyLimit: 0.205m, SingleLimit: 0.11m));
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        // 先完成一笔 0.1 的任务，占用当日额度。
        var first = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.Completed, first.State);
        Assert.Equal(AmountSun, await ledger.DailyCompletedSunAsync());
        // 第二个任务匹配地址无 USDT 留存 → 首笔实际出账 0.11：0.1 + 0.11 > 每日上限 0.15 → 广播前停止。
        _node.MatchedUsdt = 0m;
        Assert.True(await ledger.RecordAsync(52, "watch", Recipient, "TB", 800_010, AmountSun, DisbursementAmountMode.Fixed));
        var secondRow = ledger.FindByObservation(52)!;
        await ledger.ApplyMatchAsync(secondRow.Id, _matchedAddress, "plain:fixture", 4, 1, DisbursementState.AwaitingConfirmation);
        var shown = await service.PreflightAsync(ledger.Find(secondRow.Id)!, 0.1m, FeeLimitSun, default);
        Assert.False(shown.HasError, shown.Error);
        var outcome = await service.ExecuteAsync(ledger.Find(secondRow.Id)!, 0.1m, FeeLimitSun, default, shown);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Contains("每日上限", outcome.Message);
        Assert.Equal(2, _node.Broadcasts);            // 只有第一笔任务的两笔广播，第二个任务未广播
        Assert.Equal("", ledger.Find(secondRow.Id)!.FirstHash);
    }

    [MySqlFact]
    public async Task PriceIncreaseBeyondConfirmedQuotePlacesNoExternalOrder()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 0;
        _node.MatchedUsdt = 0m;
        _node.MatchedUnactivated = true;
        var currentQuote = new EnergyRentalOffer(65_000, 10m, 130_000, 100m);
        var charges = 0;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(currentQuote),
            (owner, lots, energy, price, _, _) =>
            {
                Interlocked.Increment(ref charges);
                return Task.FromResult<EnergyRentalOutcome?>(new(true, lots, energy, price, "ORDER-EXP", ""));
            });
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        // 执行时租金从确认价 10 涨到 30：超过确认价 → 外部下单次数必须为零，任何广播都不得发生。
        currentQuote = new EnergyRentalOffer(65_000, 30m, 130_000, 100m);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.AwaitingConfirmation, outcome.State);
        Assert.Equal(0, charges);
        Assert.Equal(0, _node.Broadcasts);
        Assert.Equal("", ledger.Find(row.Id)!.FeeHash);
    }

    [MySqlFact]
    public async Task RejectedSecondBroadcastLeavesNoSecondHashButKeepsFirstHash()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.RejectSecondUsdt = true;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Equal(1, _node.Broadcasts);            // 只有第一笔真正广播
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(DisbursementState.Failed, saved.State);
        Assert.NotEqual("", saved.FirstHash);         // 第一笔哈希保留（真实支出）
        Assert.Equal(saved.FirstHash, outcome.FirstHash);
        Assert.Equal("", saved.SecondHash);           // 被拒的第二笔哈希已回滚
    }

    [MySqlFact]
    public async Task FreshMatchedAddressFallsBackToBurnFundingWhenRentalUnavailable()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 0;
        _node.MatchedUsdt = 0m;
        _node.MatchedUnactivated = true;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        Assert.Equal(0, shown.PrepareRentLots);
        Assert.Equal(0.01m, shown.ReserveUsdt);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.Completed, outcome.State);
        // 无租赁报价 → 退回燃烧补款：TRX 补款（激活）+ 首笔金额+0.01 + 第二笔任务金额。
        Assert.Equal(3, _node.Broadcasts);
        Assert.Equal(FakeContractType.Trx, _node.Transfers[0].Type);
        Assert.Equal(41_467_500L, _node.Transfers[0].AmountSun);
        Assert.Equal(AmountSun + 10_000, _node.Transfers[1].AmountSun);
        Assert.Equal(AmountSun, _node.Transfers[2].AmountSun);
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(DisbursementState.Completed, saved.State);
        Assert.Equal(AmountSun + 10_000, saved.FirstAmountSun);
    }

    [MySqlFact]
    public async Task FirstHopSimulationFailureSpendsNothingAndShowsNodeReason()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.SimulationFailsForMain = true;   // 节点对第一笔模拟明确否决（REVERT）
        var charges = 0;
        var quote = new EnergyRentalOffer(65_000, 10m, 130_000, 100m);
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(quote),
            (owner, lots, energy, price, _, _) =>
            {
                Interlocked.Increment(ref charges);
                return Task.FromResult<EnergyRentalOutcome?>(new(true, lots, energy, price, "ORDER-X", ""));
            });
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.True(shown.HasError);
        Assert.Contains("合约回退", shown.Error);   // 显示节点原因，而非虚构的 30 TRX 要求
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        // 验收：模拟明确失败 → 广播次数与租赁下单次数都为零。
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Contains("合约回退", outcome.Message);
        Assert.Equal(0, charges);
        Assert.Equal(0, _node.Broadcasts);
        Assert.Equal("", ledger.Find(row.Id)!.FeeHash);
    }

    [MySqlFact]
    public async Task FirstHopFeeReadFailureWaitsForNodeRead()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.SimulationReadError = true;      // 模拟查询失败（HTTP 500）
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.True(shown.HasError);
        Assert.Contains("等待节点读取", shown.Error);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Contains("等待节点读取", outcome.Message);
        Assert.Equal(0, _node.Broadcasts);
        Assert.Equal("", ledger.Find(row.Id)!.FirstHash);
    }

    [MySqlFact]
    public async Task UseExistingEnergyDoesNotDemandTheFallbackReserve()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 5_000_000;      // 5 TRX：低于固定预留 30
        _node.MatchedAvailableEnergy = 70_000; // 能量已够：燃烧费为已知的 0
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        Assert.Equal(0m, shown.FundTrx);
        Assert.Equal(0m, shown.BurnReserveTrx);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        // 已知零燃烧不触发固定预留：无任何 TRX 补款，两笔 USDT 正常完成。
        Assert.Equal(DisbursementState.Completed, outcome.State);
        Assert.Equal(2, _node.Broadcasts);
        Assert.Equal("", ledger.Find(row.Id)!.FeeHash);
    }

    [MySqlFact]
    public async Task MissingEnergyValueShowsPendingVerificationAndSpendsNothing()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.SimulationOmitsEnergy = true;    // 模拟成功但响应缺 energy_used
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.True(shown.HasError);
        Assert.Contains("费用待核实", shown.Error);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Contains("费用待核实", outcome.Message);
        Assert.Equal(0, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task UseExistingEnergyKeepsTheBandwidthFeeInTheBalanceCheck()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MainAvailableEnergy = 70_000;    // 第一笔能量已够：燃烧为 0
        _node.MainFreeNet = 0;                 // 无免费带宽：带宽费约 0.345 TRX
        _node.MainBalance = 200_000;           // 主钱包只有 0.2 TRX，不够带宽费
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.True(shown.HasError, shown.Error);
        Assert.Contains("未达到本地预留", shown.Error);   // 带宽费保留进余额检查，而不是 0
        // 确认窗口已禁用，执行层同样拦截（不携带失效预览）。
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Equal(0, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task MissingEnergyPriceShowsTheMissingItemAndSpendsNothing()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.OmitEnergyPrice = true;          // 有能量数值（65,000），但链上费率缺少能量单价
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.True(shown.HasError);
        Assert.Contains("能量单价", shown.Error);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Contains("能量单价", outcome.Message);
        Assert.Equal(0, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task UnreadableMainTrxBalanceHoldsWhenFirstHopWillSpend()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.OmitMainAccount = true;          // 主钱包 TRX 余额读不到；中间钱包无需补款
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.True(shown.HasError);
        Assert.Contains("未取得主钱包 TRX 余额", shown.Error);
        // 确认窗口已禁用，执行层同样拦截（不携带失效预览）。
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Equal(0, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task ChangedDefaultWalletInvalidatesTheConfirmedPreview()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        // 预检之后默认钱包被改成另一个钱包：本次确认必须失效，绝不用新钱包签名。
        var otherKey = RandomNumberGenerator.GetBytes(32);
        await wallets.ImportPrivateKeyAsync("other", otherKey);
        await wallets.SetOutgoingPreferenceAsync(TronWalletGenerator.DeriveAddress(otherKey));
        var error = await Assert.ThrowsAsync<RentalQuoteChangedException>(() =>
            service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown));
        Assert.Contains("付款钱包已变更", error.Message);
        Assert.Equal(0, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task ChangedAmountInvalidatesTheConfirmedPreview()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        var error = await Assert.ThrowsAsync<RentalQuoteChangedException>(() =>
            service.ExecuteAsync(row, 0.2m, FeeLimitSun, default, shown));
        Assert.Contains("金额已变更", error.Message);
        Assert.Equal(0, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task OnChainFailureReasonIsRetainedOnPendingRows()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.ReceiptFails = true;   // 第一笔广播后回执为链上失败（OUT_OF_ENERGY）
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(DisbursementState.Failed, saved.State);
        Assert.Contains("OUT_OF_ENERGY", saved.Error);   // 具体失败原因原样保留
        Assert.NotEqual("", saved.FirstHash);            // 哈希（凭据）保留，绝不因写失败丢失
    }

    [MySqlFact]
    public async Task InFlightFirstHopCountsTowardDailyLimit()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        await ledger.ConfirmAsync(row.Id, AmountSun);
        await ledger.FirstBroadcastAsync(row.Id, "deadbeef" + new string('0', 56), AmountSun + 10_000);
        // 首笔已出账（含 0.01 留存）、第二笔未完成：当日出账必须计入 0.11，而不是 0。
        Assert.Equal(AmountSun + 10_000, await ledger.DailyCompletedSunAsync());
    }

    [MySqlFact]
    public async Task UnactivatedMatchedAddressKeepsRealContractBalance()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedUnactivated = true;
        _node.MatchedUsdt = 0.05m;     // 链上无账户，但代币合约记有 0.05 USDT
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        Assert.Equal(0.05m, shown.MatchedUsdt);  // 余额以合约 balanceOf 为准，不强制为 0
        Assert.Equal(0m, shown.ReserveUsdt);     // 已有 0.05 留存，无需再补
    }

    [MySqlFact]
    public async Task RentalDelegationMustArriveOnChainBeforeBroadcast()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        var quote = new EnergyRentalOffer(65_000, 1.1m, 1_000_000, 100m);
        var rentals = 0;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(quote),
            (owner, lots, energy, price, _, _) =>
            {
                Interlocked.Increment(ref rentals);
                // 平台标记「已委托」，但链上委托迟迟不到账。
                return Task.FromResult<EnergyRentalOutcome?>(new(true, lots, energy, price, "ORDER-NOARRIVE", ""));
            });
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        var attempts = DisbursementPaymentService.EnergyArrivalAttempts;
        DisbursementPaymentService.EnergyArrivalAttempts = 3; // 缩短测试等待
        try
        {
            var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
            // 订单已下（凭据保留），但能量未到账：绝不广播，转人工核实。
            Assert.Equal(DisbursementState.ManualReview, outcome.State);
            Assert.Contains("尚未覆盖需要", outcome.Message);
            Assert.Equal(1, rentals);
            Assert.Equal(0, _node.Broadcasts);
        }
        finally { DisbursementPaymentService.EnergyArrivalAttempts = attempts; }
    }

    [MySqlFact]
    public async Task LateArrivingDelegationWaitsForEnergyBeforeBroadcast()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        var quote = new EnergyRentalOffer(65_000, 1.1m, 1_000_000, 100m);
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(quote),
            (owner, lots, energy, price, _, _) =>
            {
                // 主钱包的委托链上确认晚于平台标记：5 秒后才到账，广播必须等到到账之后；匹配地址即时到账。
                if (owner == _node.MatchedAddress) { _node.MatchedAvailableEnergy = energy; return Task.FromResult<EnergyRentalOutcome?>(new(true, lots, energy, price, "ORDER-LATE-M", "")); }
                _node.MainAvailableEnergy = energy;
                _node.MainEnergyAvailableAfter = DateTimeOffset.UtcNow.AddSeconds(5);
                return Task.FromResult<EnergyRentalOutcome?>(new(true, lots, energy, price, "ORDER-LATE", ""));
            });
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.Completed, outcome.State);
        Assert.Equal(2, _node.Broadcasts);
        Assert.True(_node.MainAvailableEnergy > 0);
    }

    [MySqlFact]
    public async Task TransientSimulationFailureRecoversWithRetries()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.SimulationFailsForMainOnce = true;  // 第一读被节点临时 REVERT，重读后恢复
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error); // 自动重读拿到有效估算，不再一票否决
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.Completed, outcome.State);
        Assert.Equal(2, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task FailedRentalOrderStopsForManualRetryWithoutReordering()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        var quote = new EnergyRentalOffer(65_000, 1.1m, 1_000_000, 100m);
        var rentals = 0;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(quote),
            (owner, lots, energy, price, _, _) =>
            {
                Interlocked.Increment(ref rentals);
                return Task.FromResult<EnergyRentalOutcome?>(new(false, lots, energy, price, "ORDER-FAIL", "平台订单状态：Failed"));
            });
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        // 订单失败即停：不自动补单（不重复花钱），由用户核对后手动重试；无任何广播。
        Assert.Equal(DisbursementState.ManualReview, outcome.State);
        Assert.Contains("平台订单状态：Failed", outcome.Message);
        Assert.Equal(1, rentals);
        Assert.Equal(0, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task FirstHopContractRejectionIsReportedWithoutRetryWaste()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.ReceiptSucceedsWithoutLog = true;   // 第一笔：交易成功但合约拒付（无转账事件）
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Contains("没有产生 USDT 转账事件", outcome.Message);
        var saved = ledger.Find(row.Id)!;
        Assert.NotEqual("", saved.FirstHash);     // 哈希保留，绝不按超时反复重查
        Assert.Contains("没有产生 USDT 转账事件", saved.Error);
    }

    [MySqlFact]
    public async Task SecondHopContractRejectionKeepsFirstHashAndReports()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.ReceiptSucceedsWithoutLogOnSecond = true; // 第一笔成功，第二笔合约拒付
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.Equal(DisbursementState.Failed, outcome.State);
        Assert.Contains("没有产生 USDT 转账事件", outcome.Message);
        var saved = ledger.Find(row.Id)!;
        Assert.Equal(saved.FirstHash, outcome.FirstHash); // 第一笔哈希保留（那笔确实到账了）
        Assert.NotEqual("", saved.FirstHash);
        Assert.NotEqual("", saved.SecondHash);            // 第二笔哈希保留供对账
    }

    [MySqlFact]
    public async Task InsufficientBurnBalanceAutomaticallyRents()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.EnergyFee = 15;                   // 65,000 能量 × 15 sun ≈ 0.975 TRX：燃烧比租金 1.1 便宜
        _node.MainBalance = 1_200_000;          // 1.2 TRX：烧不起（预留约 1.46），但租金 1.1 付得起
        var quote = new EnergyRentalOffer(65_000, 1.1m, 1_000_000, 100m);
        var rentals = 0;
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(quote),
            (owner, lots, energy, price, _, _) =>
            {
                Interlocked.Increment(ref rentals);
                if (owner == _node.MatchedAddress) _node.MatchedAvailableEnergy = energy;
                else _node.MainAvailableEnergy = energy;
                return Task.FromResult<EnergyRentalOutcome?>(new(true, lots, energy, price, "ORDER-FORCE", ""));
            });
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        Assert.Contains("自动改用租赁", shown.FirstEnergy.Text);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        // 主钱包 TRX 不够烧：自动租主钱包能量；第二跳在中间钱包燃烧，两跳完成、无 TRX 补款。
        Assert.Equal(DisbursementState.Completed, outcome.State);
        Assert.Equal(1, rentals);
        Assert.Equal(2, _node.Broadcasts);
        Assert.Equal("", ledger.Find(row.Id)!.FeeHash);
    }

    [MySqlFact]
    public async Task RentUnaffordableTooStopsHonestly()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.EnergyFee = 15;                   // 烧 0.975 需要预留约 1.46
        _node.MainBalance = 500_000;            // 0.5 TRX：烧不起、租金 1.1 也付不起
        var quote = new EnergyRentalOffer(65_000, 1.1m, 1_000_000, 100m);
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(quote));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        // 预检直接拦下：连租金都付不起，确认键禁用，不发生任何广播。
        Assert.True(shown.HasError);
        Assert.Contains("未达到本地预留", shown.Error);
        Assert.Equal(0, _node.Broadcasts);
    }

    [MySqlFact]
    public async Task FreshPlanRentalsCoverTheRealEnergyNeed()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MatchedBalance = 0;
        _node.MatchedUsdt = 0m;
        _node.MatchedUnactivated = true;
        _node.SimulationEnergy = 130_285;      // 主网真实能耗：每笔 USDT 转账 130,285
        var quote = new EnergyRentalOffer(65_500, 1.1m, 1_000_000, 100m);
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()),
            _ => Task.FromResult<EnergyRentalOffer?>(quote),
            (owner, lots, energy, price, _, _) =>
            {
                if (owner == _node.MatchedAddress) _node.MatchedAvailableEnergy = energy;
                else _node.MainAvailableEnergy = energy;
                return Task.FromResult<EnergyRentalOutcome?>(new(true, lots, energy, price, "ORDER-COVER", ""));
            });
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        // 第二跳按真实 130,285 能耗租 2 份（131,000 ≥ 130,285），而不是固定 65,000 只租 1 份。
        Assert.Equal(2, shown.PrepareRentLots);
        Assert.Equal(131_000L, shown.PrepareRentEnergy);
        var outcome = await service.ExecuteAsync(row, 0.1m, FeeLimitSunForGross, default, shown);
        Assert.Equal(DisbursementState.Completed, outcome.State);
        Assert.Equal(3, _node.Broadcasts); // 激活 + 两笔 USDT
    }

    [MySqlFact]
    public async Task FeeLimitCoversFullEnergyEvenWhenEnergyIsCurrentlyCovered()
    {
        var (wallets, ledger, row, matchedKey) = await ArrangeAsync();
        _node.MainAvailableEnergy = 70_000;   // 预检时能量被覆盖：净费用只剩带宽，但 fee_limit 必须按全额能量设置
        var service = Service(wallets, ledger, _ => Task.FromResult<byte[]?>(matchedKey.ToArray()));
        var shown = await service.PreflightAsync(row, 0.1m, FeeLimitSunForGross, default);
        Assert.False(shown.HasError, shown.Error);
        var outcome = await service.ExecuteAsync(row, 0.1m, 60_000_000L, default, shown);
        Assert.Equal(DisbursementState.Completed, outcome.State);
        // 全额费用约 41.3 TRX：确认上限必须覆盖它，签名用的就是用户确认的上限（不允许被抬高）。
        Assert.Equal(60_000_000L, _node.LastFeeLimit);
    }

    public async ValueTask DisposeAsync()
    {
        _node.Dispose();
        foreach (var fixture in _fixtures) await fixture.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private enum FakeContractType { Trx = 1, Usdt = 31 }
    private sealed record FakeTransfer(FakeContractType Type, string From, string To, long AmountSun);

    private sealed class FakeNode : HttpMessageHandler, IChainReader
    {
        public int Broadcasts;
        public bool ConfirmReply = true;
        public bool RejectBroadcast;
        public bool RejectSecondUsdt;
        public bool SimulationFailsForMain;
        public bool SimulationFailsForMainOnce;
        public bool SimulationReadError;
        public bool SimulationOmitsEnergy;
        public bool OmitEnergyPrice;
        public bool OmitMainAccount;
        public bool ReceiptFails;
        public long LastFeeLimit;
        public bool ReceiptSucceedsWithoutLog;
        public bool ReceiptSucceedsWithoutLogOnSecond;
        public long LastSimulatedAmountSun;
        public long EnergyFee = 420;
        public long SimulationEnergy = 65_000;
        public long MainAvailableEnergy;
        public DateTimeOffset? MainEnergyAvailableAfter;
        public long MainFreeNet = 5_000;
        public string MatchedAddress = "";
        public bool MatchedUnactivated;
        public bool ActivateOnTransfer = true;
        public long MatchedBalance = 100_000_000;   // 匹配地址 TRX，默认充足，不触发费用补充
        public decimal MatchedUsdt = 0.05m;        // 匹配地址 USDT，默认已留存（无需首次准备）
        public long MatchedAvailableEnergy;        // 匹配地址当前可用能量（租赁到账后由测试设置）
        public long MainBalance = 1_000_000_000;
        public const long MainUsdt = 200_000_000;
        private long MatchedUsdtSun => (long)(MatchedUsdt * 1_000_000m);
        public List<FakeTransfer> Transfers = [];
        private string? _lastHash;
        private FakeTransfer? _lastTransfer;

        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) => Task.FromResult(77L);
        public Task<BlockHeader> ReadHeaderAsync(MonitorConfig config, long height, CancellationToken token) =>
            Task.FromResult(new BlockHeader(77, "000000000000004d" + new string('a', 48), "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token) => throw new NotSupportedException();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = await request.Content!.ReadAsStringAsync(token);
            var json = JsonDocument.Parse(body).RootElement;
            object reply;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/wallet/broadcasthex":
                {
                    var transactionHex = json.GetProperty("transaction").GetString()!;
                    var outer = new CodedInputStream(Convert.FromHexString(transactionHex));
                    Assert.Equal(10u, outer.ReadTag());
                    var raw = outer.ReadBytes().ToByteArray();
                    var hash = Convert.ToHexStringLower(SHA256.HashData(raw));
                    var transfer = ParseTransfer(raw);
                    if (RejectBroadcast || (RejectSecondUsdt && transfer.Type == FakeContractType.Usdt && transfer.To != MatchedAddress))
                        return new HttpResponseMessage(HttpStatusCode.BadRequest)
                        { Content = System.Net.Http.Json.JsonContent.Create(new { Error = "INVALID_PARAS" }) };
                    Interlocked.Increment(ref Broadcasts);
                    _lastHash = hash;
                    _lastTransfer = transfer;
                    Transfers.Add(transfer);
                    if (transfer.Type == FakeContractType.Trx && transfer.To == MatchedAddress) MatchedBalance += transfer.AmountSun;
                    // 任何到账都会激活链上账户（可关闭，用于模拟「补款后节点仍查不到账户」的故障场景）。
                    if (transfer.To == MatchedAddress && ActivateOnTransfer) MatchedUnactivated = false;
                    reply = new { result = true, code = "SUCCESS", txid = hash };
                    break;
                }
                case "/walletsolidity/gettransactioninfobyid":
                {
                    var id = json.GetProperty("value").GetString();
                    if (!ConfirmReply || id != _lastHash || _lastTransfer == null)
                    {
                        reply = new { id, receipt = new { result = "NONE" } };
                    }
                    else if (ReceiptFails && _lastTransfer.Type == FakeContractType.Usdt)
                    {
                        reply = new { id, blockNumber = 888L, receipt = new { result = "OUT_OF_ENERGY" } };
                    }
                    else if (_lastTransfer.Type == FakeContractType.Usdt &&
                        (ReceiptSucceedsWithoutLog || (ReceiptSucceedsWithoutLogOnSecond && _lastTransfer.To != MatchedAddress)))
                    {
                        // 交易成功但合约拒付（无转账事件）：SUCCESS 回执 + 空日志。
                        reply = new { id, blockNumber = 888L, receipt = new { result = "SUCCESS" }, log = Array.Empty<object>() };
                    }
                    else if (_lastTransfer.Type == FakeContractType.Trx)
                    {
                        reply = new { id, blockNumber = 888L, fee = 268_000L, receipt = new { result = "SUCCESS", net_usage = 268L } };
                    }
                    else
                    {
                        reply = new
                        {
                            id,
                            blockNumber = 888L,
                            fee = 13_374_500L,
                            receipt = new { result = "SUCCESS", net_usage = 345L },
                            log = new[]
                            {
                                new
                                {
                                    address = TronAddress.ToHex(MainWalletAsset.TronUsdt)[2..],
                                    data = _lastTransfer.AmountSun.ToString("x64"),
                                    topics = new[]
                                    {
                                        EventTopic,
                                        TronAddress.ToHex(_lastTransfer.From)[2..].PadLeft(64, '0'),
                                        TronAddress.ToHex(_lastTransfer.To)[2..].PadLeft(64, '0')
                                    }
                                }
                            }
                        };
                    }
                    break;
                }
                case "/wallet/getaccount":
                {
                    // 客户端现在按十六进制地址查询（与只读面板一致）。
                    var hex = json.GetProperty("address").GetString()!;
                    var base58 = TronAddress.FromHex(hex);
                    if (base58 == MatchedAddress && MatchedUnactivated)
                    {
                        reply = new { };
                        break;
                    }
                    if (OmitMainAccount && base58 != MatchedAddress)
                    {
                        reply = new { Error = "account read unavailable" };
                        break;
                    }
                    var balance = base58 == MatchedAddress ? MatchedBalance : MainBalance;
                    reply = new { address = hex, balance };
                    break;
                }
                case "/wallet/triggerconstantcontract":
                {
                    var selector = json.GetProperty("function_selector").GetString()!;
                    if (selector.StartsWith("balanceOf", StringComparison.Ordinal))
                    {
                        var parameter = json.GetProperty("parameter").GetString()!;
                        var target = TronAddress.FromHex("41" + parameter[^40..]);
                        var amount = target == MatchedAddress ? MatchedUsdtSun : MainUsdt;
                        reply = new { result = new { result = true }, constant_result = new[] { amount.ToString("x64") } };
                    }
                    else
                    {
                        if (SimulationReadError)
                            return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                            { Content = System.Net.Http.Json.JsonContent.Create(new { Error = "node busy" }) };
                        var ownerHex = json.GetProperty("owner_address").GetString()!;
                        var owner = TronAddress.FromHex(ownerHex);
                        if (owner != MatchedAddress)
                        {
                            // 模拟参数 = transfer(address,uint256) 的 call data：记录被模拟的金额（首笔应为 金额+0.01）。
                            var parameter = json.GetProperty("parameter").GetString()!;
                            LastSimulatedAmountSun = Convert.ToInt64(parameter[64..], 16);
                        }
                        if (owner != MatchedAddress && SimulationFailsForMain)
                            reply = new { result = new { result = false, message = "REVERT opcode executed" } };
                        else if (owner != MatchedAddress && SimulationFailsForMainOnce)
                        {
                            SimulationFailsForMainOnce = false;
                            reply = new { result = new { result = false, message = "REVERT opcode executed" } };
                        }
                        else if (owner != MatchedAddress && SimulationOmitsEnergy)
                            reply = new { result = new { result = true } };
                        else
                            reply = new { result = new { result = true }, energy_used = SimulationEnergy };
                    }
                    break;
                }
                case "/wallet/getchainparameters":
                    reply = OmitEnergyPrice
                        ? new { chainParameter = Array.Empty<object>() }
                        : new
                        {
                            chainParameter = new[]
                            {
                                new { key = "getEnergyFee", value = EnergyFee },
                                new { key = "getTransactionFee", value = 1_000L }
                            }
                        };
                    break;
                case "/wallet/getaccountresource":
                {
                    var hex = json.GetProperty("address").GetString()!;
                    var target = TronAddress.FromHex(hex);
                    var mainEnergy = target != MatchedAddress &&
                        MainEnergyAvailableAfter is { } gate && DateTimeOffset.UtcNow < gate ? 0L : MainAvailableEnergy;
                    reply = new
                    {
                        TotalNetLimit = 0L, TotalEnergyLimit = 0L,
                        EnergyLimit = target == MatchedAddress ? MatchedAvailableEnergy : mainEnergy, EnergyUsed = 0L,
                        NetLimit = 0L, NetUsed = 0L, freeNetLimit = target == MatchedAddress ? 5_000L : MainFreeNet, freeNetUsed = 0L
                    };
                    break;
                }
                default: throw new InvalidOperationException("Unexpected endpoint " + request.RequestUri.AbsolutePath);
            }
            return Json(reply);
        }

        /// <summary>按属性原样序列化（与真实节点的 protobuf JSON 一致，保留 PascalCase 键名）。</summary>
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json")
        };

        /// <summary>raw_data → contract(field 11) → type(1) + Any argument(2) → 交易内容。支持 TRX 转账与 USDT 合约调用。</summary>
        private FakeTransfer ParseTransfer(byte[] raw)
        {
            var data = new CodedInputStream(raw);
            byte[] contractBytes = [];
            while (!data.IsAtEnd)
            {
                var tag = data.ReadTag();
                if (tag == 90) contractBytes = data.ReadBytes().ToByteArray();
                else if (tag == 144) LastFeeLimit = data.ReadInt64();   // raw_data.fee_limit
                else data.SkipLastField();
            }
            Assert.NotEmpty(contractBytes);
            var contract = new CodedInputStream(contractBytes);
            long type = 0;
            byte[] payload = [];
            while (!contract.IsAtEnd)
            {
                var tag = contract.ReadTag();
                if (tag == 8) type = contract.ReadInt64();
                else if (tag == 18) payload = contract.ReadBytes().ToByteArray();
                else contract.SkipLastField();
            }
            var inner = new CodedInputStream(payload);
            byte[] innerPayload = [];
            while (!inner.IsAtEnd)
            {
                var tag = inner.ReadTag();
                if (tag == 18) innerPayload = inner.ReadBytes().ToByteArray();
                else inner.SkipLastField();
            }
            Assert.NotEmpty(innerPayload);
            if (type == 1) return ParseTrx(innerPayload);
            Assert.Equal(31L, type);
            return ParseUsdt(innerPayload);
        }

        private static FakeTransfer ParseTrx(byte[] transfer)
        {
            var p = new CodedInputStream(transfer);
            string? from = null, to = null;
            long amount = 0;
            while (!p.IsAtEnd)
            {
                var tag = p.ReadTag();
                if (tag == 10) from = TronAddress.FromHex(Convert.ToHexString(p.ReadBytes().ToByteArray()));
                else if (tag == 18) to = TronAddress.FromHex(Convert.ToHexString(p.ReadBytes().ToByteArray()));
                else if (tag == 24) amount = p.ReadInt64();
                else p.SkipLastField();
            }
            Assert.NotNull(from); Assert.NotNull(to);
            return new(FakeContractType.Trx, from, to, amount);
        }

        private static FakeTransfer ParseUsdt(byte[] trigger)
        {
            var p = new CodedInputStream(trigger);
            string? from = null;
            byte[] call = [];
            while (!p.IsAtEnd)
            {
                var tag = p.ReadTag();
                if (tag == 10) from = TronAddress.FromHex(Convert.ToHexString(p.ReadBytes().ToByteArray()));
                else if (tag == 34) call = p.ReadBytes().ToByteArray();
                else p.SkipLastField();
            }
            Assert.NotNull(from);
            Assert.NotEmpty(call);
            var to = TronAddress.FromHex("41" + Convert.ToHexString(call[16..36]));
            var amount = BinaryPrimitives.ReadInt64BigEndian(call.AsSpan(60, 8));
            return new(FakeContractType.Usdt, from, to, amount);
        }
    }
}

