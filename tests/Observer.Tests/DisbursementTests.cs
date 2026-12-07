using System.Numerics;
using System.Text.Json;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class DisbursementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ObserverTests", Guid.NewGuid().ToString("N"));

    private DisbursementStore Create()
    {
        var store = new DisbursementStore(Path.Combine(_root, "disbursements.db"));
        store.Initialize();
        return store;
    }

    [Fact]
    public async Task ReceiptWatchesPersistRecordPaymentsAndDelete()
    {
        var store = Create();
        var address = "TKLFedQCDEbSNFaSjNhBsQTBsiVqP1B7kp";
        var id = await store.AddReceiptWatchAsync(address, "匹配地址", 24);
        var watch = Assert.Single(await store.ReadReceiptWatchesAsync());
        Assert.Equal(address, watch.Address);
        Assert.Equal(24, watch.WatchHours);
        Assert.True(watch.Active);
        // 同一交易重复查询不会重复插入。
        var added = await store.AddReceiptPaymentsAsync(id,
            [("hash-1", "TXp3R5fdsGxTccU8Vv9YmosHmqLy5snfsp", 110_000, 1_700_000_000_000)]);
        Assert.Equal(1, added);
        Assert.Equal(0, await store.AddReceiptPaymentsAsync(id,
            [("hash-1", "TXp3R5fdsGxTccU8Vv9YmosHmqLy5snfsp", 110_000, 1_700_000_000_000)]));
        var payment = Assert.Single(await store.ReadReceiptPaymentsAsync(id));
        Assert.Equal("hash-1", payment.TxHash);
        Assert.Equal(110_000, payment.AmountSun);
        Assert.Equal("0.11", payment.AmountText);
        await store.DeleteReceiptWatchAsync(id);
        Assert.Empty(await store.ReadReceiptWatchesAsync());
        Assert.Empty(await store.ReadReceiptPaymentsAsync(id));
        // 全部删除
        var again = await store.AddReceiptWatchAsync(address, "", 1);
        await store.AddReceiptPaymentsAsync(again, [("hash-2", "TM", 1, 1_700_000_000_000)]);
        await store.DeleteAllReceiptWatchesAsync();
        Assert.Empty(await store.ReadReceiptWatchesAsync());
        Assert.Empty(await store.ReadReceiptPaymentsAsync(again));
    }

    [Fact]
    public async Task FailureCostsAreRecordedOnTheLedgerRow()
    {
        var store = Create();
        await store.RecordAsync(1, "w", "T1", "T2", 0, 1_000_000, DisbursementAmountMode.Fixed);
        var row = store.FindByObservation(1)!;
        await store.ApplyMatchAsync(row.Id, "TMatch", "plain:v/k", 5, 100, DisbursementState.AwaitingConfirmation);
        await store.ConfirmAsync(row.Id, 1_000_000);
        await store.FirstBroadcastAsync(row.Id, "hash-1");
        await store.RecordFailureCostAsync(row.Id, second: false, feeSun: 344_000, netUsage: 345, energyUsage: 10_380);
        var saved = store.Find(row.Id)!;
        Assert.Equal(344_000, saved.FirstFeeSun);
        Assert.Equal(345, saved.FirstNetUsage);
        Assert.Equal(10_380, saved.FirstEnergyUsage);
    }

    [Fact]
    public async Task RecordingIsIdempotentPerObservation()
    {
        var store = Create();
        Assert.True(await store.RecordAsync(7, "任务", "TC address", "TB address", 2_000_000, 1_000_000, DisbursementAmountMode.FollowC));
        Assert.False(await store.RecordAsync(7, "任务", "TC address", "TB address", 2_000_000, 1_000_000, DisbursementAmountMode.FollowC));
        Assert.True(await store.RecordAsync(8, "任务", "TC2", "TB2", 0, 0, DisbursementAmountMode.Fixed));
        var page = await store.ReadPageAsync();
        Assert.Equal(2, page.Rows.Count);
        Assert.Equal(8, page.Rows[0].ObservationId);
        Assert.Equal(DisbursementState.Unmatched, page.Rows[1].State);
        Assert.Equal(2m, page.Rows[1].ObservedAmount);
        Assert.Equal(1m, page.Rows[1].Amount);
    }

    [Fact]
    public async Task StateMachineRejectsIllegalTransitions()
    {
        var store = Create();
        await store.RecordAsync(1, "w", "T1", "T2", 0, 1_000_000, DisbursementAmountMode.Fixed);
        var row = store.FindByObservation(1)!;
        // 未匹配不能直接执行
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ConfirmAsync(row.Id, 1_000_000));
        await store.ApplyMatchAsync(row.Id, "TMatch", "plain:v/k", 5, 100, DisbursementState.AwaitingConfirmation);
        await store.ConfirmAsync(row.Id, 2_000_000);
        await store.FirstBroadcastAsync(row.Id, "hash1");
        // 已广播后不能取消；重复确认被拒绝。
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CancelAsync(row.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ConfirmAsync(row.Id, 3_000_000));
        // 链上失败原因可以落到已广播的记录：哈希凭据保留，可重新确认续跑（重复付款防护）。
        await store.FailAsync(row.Id, "链上执行失败 · 能量不足（OUT_OF_ENERGY）");
        Assert.Equal(DisbursementState.Failed, store.Find(row.Id)!.State);
        Assert.Equal("hash1", store.Find(row.Id)!.FirstHash);
        Assert.Contains("OUT_OF_ENERGY", store.Find(row.Id)!.Error);
        await store.ConfirmAsync(row.Id, 2_000_000);
        await store.FirstBroadcastAsync(row.Id, "hash1b");
        await store.FirstConfirmedAsync(row.Id, 123);
        await store.SecondBroadcastAsync(row.Id, "hash2");
        await store.CompleteAsync(row.Id);
        Assert.Equal(DisbursementState.Completed, store.Find(row.Id)!.State);
        Assert.Equal(2m, store.Find(row.Id)!.Amount);
        Assert.Equal("hash1b", store.Find(row.Id)!.FirstHash);
        Assert.Equal("hash2", store.Find(row.Id)!.SecondHash);
    }

    [Fact]
    public async Task FailedTasksCanBeReconfirmedButCompletedCannot()
    {
        var store = Create();
        await store.RecordAsync(2, "w", "T1", "T2", 0, 500_000, DisbursementAmountMode.Fixed);
        var row = store.FindByObservation(2)!;
        await store.ApplyMatchAsync(row.Id, "TM", "plain:v/k", 4, 1, DisbursementState.AwaitingConfirmation);
        await store.ConfirmAsync(row.Id, 500_000);
        await store.FailAsync(row.Id, "构造失败");
        // 失败可重新确认执行
        await store.ConfirmAsync(row.Id, 600_000);
        Assert.Equal(DisbursementState.Paying, store.Find(row.Id)!.State);
        // 已完成状态不可再确认
        await store.FirstBroadcastAsync(row.Id, "h");
        await store.FirstConfirmedAsync(row.Id, 1);
        await store.SecondBroadcastAsync(row.Id, "s");
        await store.CompleteAsync(row.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ConfirmAsync(row.Id, 700_000));
    }

    [Fact]
    public async Task DailyTotalOnlyCountsCompletedToday()
    {
        var store = Create();
        await store.RecordAsync(3, "w", "T1", "T2", 0, 1_000_000, DisbursementAmountMode.Fixed);
        await store.RecordAsync(4, "w", "T1", "T2", 0, 2_000_000, DisbursementAmountMode.Fixed);
        var first = store.FindByObservation(3)!; var second = store.FindByObservation(4)!;
        foreach (var id in new[] { first.Id, second.Id })
        {
            await store.ApplyMatchAsync(id, "TM", "plain:v/k", 4, 1, DisbursementState.AwaitingConfirmation);
            await store.ConfirmAsync(id, id == first.Id ? 1_000_000 : 2_000_000);
            await store.FirstBroadcastAsync(id, "h" + id);
            await store.FirstConfirmedAsync(id, 1);
            await store.SecondBroadcastAsync(id, "s" + id);
            await store.CompleteAsync(id);
        }
        Assert.Equal(3_000_000, await store.DailyCompletedSunAsync());
        // 过滤按状态
        var completed = await store.ReadPageAsync(DisbursementState.Completed);
        Assert.Equal(2, completed.Rows.Count);
    }

    [Fact]
    public async Task SettingsRoundTripAndValidation()
    {
        var store = Create();
        var options = new DisbursementOptions(true, 5, DisbursementAmountMode.FollowC, 200, 1m, 5m, 50m, 300_000_000, 60, 10, "TMain");
        await store.SaveSettingsAsync(options);
        Assert.Equal(options, store.Settings());
        Assert.Throws<FormatException>(() => DisbursementOptions.Validate(options with { DailyLimit = 1m }));
        Assert.Throws<FormatException>(() => DisbursementOptions.Validate(options with { WindowMinutes = 0 }));
    }

    [Fact]
    public void AmountComputationFollowsModeAndRounding()
    {
        Assert.Equal(1.234568m, DisbursementEngine.ComputeAmount(
            new DisbursementOptions(AmountMode: DisbursementAmountMode.FollowC, FollowPercent: 100), "1.23456789"));
        Assert.Equal(2.469136m, DisbursementEngine.ComputeAmount(
            new DisbursementOptions(AmountMode: DisbursementAmountMode.FollowC, FollowPercent: 200), "1.234568"));
        Assert.Equal(7.5m, DisbursementEngine.ComputeAmount(
            new DisbursementOptions(AmountMode: DisbursementAmountMode.Fixed, FixedAmount: 7.5m), "999"));
    }

    [Fact]
    public void TransferEncodingMatchesAbiLayout()
    {
        var address = TronAddress.FromHex("41" + new string('1', 40));
        var parameter = TronTransferEncoding.TransferParameter(TronAddress.ToHex(address), 15);
        Assert.Equal(128, parameter.Length);
        Assert.Equal(new string('0', 24) + new string('1', 40), parameter[..64]);
        Assert.Equal(new string('0', 63) + "f", parameter[64..]);
        Assert.Equal(15, TronTransferEncoding.ParseConstantResult(15.ToString("x64")));
        Assert.Throws<InvalidDataException>(() => TronTransferEncoding.ParseConstantResult(""));
        Assert.Throws<InvalidDataException>(() => TronTransferEncoding.ParseConstantResult("0000"));
        Assert.Throws<FormatException>(() => TronTransferEncoding.TransferParameter("TetherInvalid", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => TronTransferEncoding.TransferParameter(TronAddress.ToHex(address), 0));
    }

    [Fact]
    public void SigningIsDeterministicAndSelfVerifying()
    {
        using var wallet = TronWalletGenerator.Generate();
        var rawData = Convert.FromHexString("0a02abbe2208c2f1a9c8a7e65c08f0e1d1a7" + new string('a', 80));
        var first = TronTransactionSigner.Sign(wallet.PrivateKey, rawData);
        var second = TronTransactionSigner.Sign(wallet.PrivateKey, rawData);
        Assert.Equal(first, second); // RFC 6979 确定性签名
        Assert.Equal(65, first.Length);
        // 交易哈希 = SHA-256(raw_data)
        var txId = Convert.ToHexString(TronTransactionSigner.TransactionId(rawData)).ToLowerInvariant();
        var signed = TronTransferEncoding.SignTransfer(wallet.PrivateKey, Convert.ToHexString(rawData).ToLowerInvariant(), txId);
        Assert.Equal(txId, signed.TxId);
        // 篡改哈希必须被拒绝
        Assert.Throws<InvalidDataException>(() => TronTransferEncoding.SignTransfer(wallet.PrivateKey,
            Convert.ToHexString(rawData).ToLowerInvariant(), new string('0', 64)));
        // 无效密钥
        Assert.Throws<ArgumentException>(() => TronTransactionSigner.Sign(new byte[31], rawData));
    }

    [Fact]
    public void UsdtAmountGuards()
    {
        Assert.Equal(1.5m, UsdtAmount.Parse("1.5"));
        Assert.Equal(1_500_000L, UsdtAmount.ToSun(1.5m));
        Assert.Equal("1.5", UsdtAmount.SunText(1_500_000));
        Assert.Throws<FormatException>(() => UsdtAmount.Parse("0"));
        Assert.Throws<FormatException>(() => UsdtAmount.Parse("-1"));
        Assert.Throws<FormatException>(() => UsdtAmount.Parse("1.1234567"));
    }

    [Fact]
    public async Task UnmatchedRowsStayUnmatchedAndCancel()
    {
        var store = Create();
        await store.RecordAsync(9, "w", "TC", "TB", 0, 100_000, DisbursementAmountMode.Fixed);
        var row = store.FindByObservation(9)!;
        await store.ApplyMatchAsync(row.Id, "", "", 0, 0, DisbursementState.Unmatched, "未找到匹配");
        Assert.Equal(DisbursementState.Unmatched, store.Find(row.Id)!.State);
        await store.CancelAsync(row.Id);
        Assert.Equal(DisbursementState.Cancelled, store.Find(row.Id)!.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ConfirmAsync(row.Id, 1));
    }

    [Fact]
    public async Task EngineStatusPersists()
    {
        var store = Create();
        Assert.Equal("", store.EngineStatus);
        await store.SetEngineStatusAsync("运行中");
        Assert.Equal("运行中", store.EngineStatus);
    }

    [Fact]
    public void DisbursementRowSurvivesJsonRoundTrip()
    {
        var options = new DisbursementOptions(true, 5, DisbursementAmountMode.Fixed, 50, 2.5m, 10m, 100m, 300_000_000, 60, 10, "TW");
        var json = JsonSerializer.Serialize(options);
        Assert.Equal(options, JsonSerializer.Deserialize<DisbursementOptions>(json));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
