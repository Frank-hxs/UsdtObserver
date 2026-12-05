using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.Tests;

[Collection("SQLite fixtures")]
public sealed class SessionQueueAuditTests
{
    private static StrictQuietRow Observation(long id, long started) =>
        new(id, 1, "watch", "", "", "", "", "", "", "1", "1", started, started + 60000, 1);

    [Fact]
    public void OldTransferMaturingAfterStartupIsExcludedAndClearedRowsStayDismissed()
    {
        var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var history = new SessionObservationHistory(start);
        var options = new DisbursementOptions();
        var row = Observation(2, start);
        Assert.Equal(row, Assert.Single(history.Capture([Observation(1, start - 1), row], options)));
        history.LookupFailed(2, "地址目录查询完成，未返回符合条件的地址。");
        var first = Assert.Single(history.FailedPage(long.MaxValue, 25));
        Assert.Equal("未匹配", first.StateText);
        Assert.Equal("登记失败", (first with { Error = "任务登记未完成：本地数据库出错" }).StateText);
        history.Dismiss(first);
        Assert.Empty(history.FailedPage(long.MaxValue, 25));
        Assert.Empty(history.Capture([row], options));
        var clear = history.Snapshot();
        var later = Observation(3, start + 1);
        history.Capture([later], options);
        history.LookupFailed(3, "匹配查询未完成：数据库连接中断");
        history.Clear(clear);
        Assert.Empty(history.Capture([row], options));
        Assert.Equal("查询失败", Assert.Single(history.FailedPage(long.MaxValue, 25)).StateText);
        Assert.Empty(new SessionObservationHistory(start + 2).Capture([row, later], options));
    }

    [Fact]
    public async Task QueueClearPreservesPreviousSessionsNewArrivalsAndFinancialEvidence()
    {
        var dir = Directory.CreateTempSubdirectory("ObserverQueueAudit");
        try
        {
            var ledger = new DisbursementStore(Path.Combine(dir.FullName, "ledger.db"));
            ledger.Initialize();
            async Task<long> Add(long observation)
            {
                Assert.True(await ledger.RecordAsync(observation, "", "recipient", "sender", 1, 1,
                    DisbursementAmountMode.Fixed, default, DisbursementState.AwaitingConfirmation));
                return (await ledger.LatestTaskIdAsync(default));
            }
            var before = await Add(1);
            var pending = await Add(2);
            var submitted = await Add(3);
            await ledger.ConfirmAsync(submitted, 1);
            await ledger.RecordFeeHashAsync(submitted, "saved-receipt");
            var through = await ledger.LatestTaskIdAsync(default);
            var later = await Add(4);
            var page = await ledger.ReadHistoryPageAsync(DisbursementState.AwaitingConfirmation, long.MaxValue, default, before);
            Assert.Equal(new[] { later, pending }, page.Rows.Select(r => r.Id));
            Assert.Equal(1, await ledger.CancelUntouchedQueueAsync(before, through, default));
            Assert.Equal(0, await ledger.CancelUntouchedQueueAsync(before, through, default));
            Assert.Equal(DisbursementState.AwaitingConfirmation, ledger.Find(before)!.State);
            Assert.Equal(DisbursementState.Cancelled, ledger.Find(pending)!.State);
            Assert.Equal(0, await ledger.CancelUntouchedQueueAsync(submitted - 1, submitted, default));
            Assert.Equal("saved-receipt", ledger.Find(submitted)!.FeeHash);
            Assert.Equal(DisbursementState.AwaitingConfirmation, ledger.Find(later)!.State);
            Assert.Empty((await ledger.ReadHistoryPageAsync(DisbursementState.AwaitingConfirmation,
                long.MaxValue, default, await ledger.LatestTaskIdAsync(default))).Rows);
        }
        finally { SqliteConnection.ClearAllPools(); dir.Delete(true); }
    }

    [Theory]
    [InlineData(true, true, DirectPaymentState.NodeRejected)]
    [InlineData(false, true, DirectPaymentState.NodeRejected)]
    [InlineData(true, false, DirectPaymentState.AwaitingResult)]
    public void RejectionDetailKeepsReasonAndDoesNotOverstateAnUncorrelatedReply(bool hex, bool sameHash, DirectPaymentState expected)
    {
        var hash = new string('a', 64);
        const string reason = "balance is not sufficient secret-no-copy";
        var response = JsonSerializer.SerializeToElement(new { result = false, txid = sameHash ? hash : "",
            code = "CONTRACT_VALIDATE_ERROR", message = hex ? Convert.ToHexString(Encoding.UTF8.GetBytes(reason)) : reason });
        var (state, detail) = DirectPaymentService.InterpretBroadcast(response, hash);
        Assert.Equal(expected, state);
        Assert.Contains("CONTRACT_VALIDATE_ERROR", detail);
        Assert.Contains("可用余额不足", detail);
        Assert.DoesNotContain("secret-no-copy", detail);
    }

    [Fact]
    public void MissingAndUnrecognizedDetailsDoNotInventACauseOrDiscloseSecrets()
    {
        Assert.Contains("未提供", OperationDiagnostics.NodeReason(""));
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("balance is not sufficient hidden-detail"));
        Assert.Equal("节点报告账户可用余额不足", OperationDiagnostics.NodeReason(base64));
        Assert.DoesNotContain("password", OperationDiagnostics.NodeReason("password=secret"));
        var failure = OperationDiagnostics.DatabaseFailure(new SqliteException("password=secret", 19, 2067));
        Assert.Contains("19", failure);
        Assert.Contains("2067", failure);
        Assert.DoesNotContain("password", failure);
    }

    [Theory]
    [InlineData(true, "FAILED", "", false, true)]
    [InlineData(false, "", "SUCCESS", false, false)]
    [InlineData(true, "", "SUCCESS", true, false)]
    public async Task TrxAuditDistinguishesConfirmedFailedAndUnrelatedReceipts(bool sameId, string outerResult,
        string receiptResult, bool confirmed, bool failed)
    {
        var hash = new string('b', 64);
        var json = JsonSerializer.Serialize(new { id = sameId ? hash : new string('a', 64),
            blockNumber = 120, result = outerResult, receipt = new { result = receiptResult }, resMessage = "insufficient balance" });
        var messages = new List<string>();
        using var client = new HttpClient(new ReceiptResponse(json));
        using var reader = new DirectPaymentService(null!, null!, () => null, null!, null, client) { ActivityLog = messages.Add };
        var outcome = await reader.PollTrxReceiptAsync(new(Chain.Tron, "https://offline.invalid", ""), hash, TimeSpan.Zero, default);
        Assert.Equal(confirmed, outcome.Height.HasValue);
        Assert.Equal(failed, outcome.Failure != null);
        if (failed) Assert.Contains("可用余额不足", Assert.Single(messages));
        if (!sameId) Assert.Empty(messages);
    }

    private sealed class ReceiptResponse(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
