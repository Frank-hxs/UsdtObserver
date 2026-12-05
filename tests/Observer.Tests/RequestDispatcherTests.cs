using System.Net;
using System.Text;
using System.Text.Json;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class RequestDispatcherTests
{
    [Theory]
    [InlineData(262143, 1)]
    [InlineData(262144, 2)]
    public async Task CacheLimitUsesStreamedUtf8Bytes(int byteCount, int calls)
    {
        // A compact JSON string with multi-byte characters and no reported Content-Length.
        var data = new string('界', (byteCount - 2) / 3) + new string('x', (byteCount - 2) % 3);
        var payload = Encoding.UTF8.GetBytes("\"" + data + "\"");
        var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekablePayload(payload))
        }));
        using var http = new HttpClient(handler);
        var dispatcher = new ReadOnlyRequestDispatcher(http);
        for (var i = 0; i < 2; i++)
        {
            using var request = Request("limit", "key");
            var result = await dispatcher.SendAsync(request, default, TimeSpan.FromMinutes(1), 100);
            Assert.Equal(data, result.GetString());
        }
        Assert.Equal(calls, handler.Calls);
    }

    private sealed class NonSeekablePayload(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Theory]
    [InlineData(403, "{\"error\":\"daily quota exceeded\"}", true)]
    [InlineData(429, "daily usage has reached the allowed limit", true)]
    [InlineData(200, "{\"code\":\"DAILY_LIMIT_EXCEEDED\"}", true)]
    [InlineData(200, "{\"statusCode\":429}", false)]
    [InlineData(200, "{\"Error\":\"The key exceeds the frequency limit\"}", false)]
    [InlineData(403, "{\"error\":\"per second rate limit\"}", false)]
    [InlineData(429, "too many requests", false)]
    public async Task ProviderLimitKeepsItsReasonAndSuppressesNetworkUntilRetry(int code, string body, bool daily)
    {
        var handler = new Handler((request, _) => Task.FromResult(request.Headers.GetValues("TRON-PRO-API-KEY").Single() == "available"
            ? Json("{}") : new HttpResponseMessage((HttpStatusCode)code)
            {
                Content = new StringContent(body),
                Headers = { RetryAfter = new(TimeSpan.FromMinutes(3)) }
            }));
        using var http = new HttpClient(handler);
        var dispatcher = new ReadOnlyRequestDispatcher(http);
        var notices = 0;
        dispatcher.QuotaChanged += () => notices++;
        using var first = Request("wallet/getaccount", "limited");
        var failure = await Assert.ThrowsAsync<SourceRequestException>(() => dispatcher.SendAsync(first, default, requestsPerSecond: 100));
        Assert.Equal(daily, failure.QuotaExhausted);
        Assert.Equal(TimeSpan.FromMinutes(3), failure.RetryAfter);
        using var second = Request("wallet/getaccount", "available");
        await dispatcher.SendAsync(second, default, requestsPerSecond: 100);
        using var blocked = Request("walletsolidity/getblock", "limited");
        var stillBlocked = await Assert.ThrowsAsync<SourceRequestException>(() => dispatcher.SendAsync(blocked, default, requestsPerSecond: 100));
        Assert.Equal(daily, stillBlocked.QuotaExhausted);
        var stats = Assert.Single(dispatcher.Snapshot());
        Assert.Equal(2, handler.Calls);
        Assert.Equal(2, stats.TodayRequests);
        Assert.Contains("余额 2", stats.TodayBreakdown);
        Assert.Equal(daily, stats.QuotaExhausted);
        Assert.Contains(daily ? "额度已耗尽" : "限流等待", stats.State);
        Assert.Equal(!daily, stats.TemporarilyRateLimited);
        Assert.Equal(1, notices);
    }

    [Fact]
    public async Task BalanceRefreshReusesBothVerifiedReadOnlyResultsAndOmitsSecretsFromMeter()
    {
        var address = TronAddress.FromHex("41" + new string('7', 40));
        var contract = TronAddress.FromHex("41" + new string('8', 40));
        var handler = new Handler(async (request, ct) =>
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            using (body)
            {
                Assert.False(body.RootElement.GetProperty("visible").GetBoolean());
                if (request.RequestUri!.AbsolutePath.EndsWith("/getaccount", StringComparison.Ordinal))
                {
                    Assert.Equal(TronAddress.ToHex(address), body.RootElement.GetProperty("address").GetString());
                    return Json(JsonSerializer.Serialize(new { address = TronAddress.ToHex(address), balance = 12345L }));
                }
                Assert.EndsWith("/wallet/triggerconstantcontract", request.RequestUri.AbsolutePath);
                Assert.Equal("balanceOf(address)", body.RootElement.GetProperty("function_selector").GetString());
                Assert.Equal(TronAddress.ToHex(address)[2..].PadLeft(64, '0'), body.RootElement.GetProperty("parameter").GetString());
                return Json(JsonSerializer.Serialize(new { constant_result = new[] { 987L.ToString("x64") } }));
            }
        });
        using var http = new HttpClient(handler);
        var dir = Directory.CreateTempSubdirectory("observer-meter-");
        var file = Path.Combine(dir.FullName, "usage.json");
        try
        {
            var dispatcher = new ReadOnlyRequestDispatcher(http, file);
            var balances = new ReadOnlyWalletBalances(dispatcher);
            var node = new NodeConnection(Chain.Tron, "https://example.org/private-project/", "sample-only-key", RequestsPerSecond: 100) { DailyWarningBudget = 10 };
            for (int i = 0; i < 2; i++) Assert.Equal((987L, 12345L), await balances.ReadAsync(node, contract, address, default));
            Assert.Equal(2, handler.Calls);
            var stats = Assert.Single(dispatcher.Snapshot());
            Assert.Equal(2, stats.TodayRequests); Assert.Equal(2, stats.CacheHits); Assert.Equal(10, stats.WarningBudget);
            dispatcher.SaveUsage();
            var saved = await File.ReadAllTextAsync(file);
            foreach (var secret in new[] { address, contract, "sample-only-key", "private-project" }) Assert.DoesNotContain(secret, saved);
            var resumed = Assert.Single(new ReadOnlyRequestDispatcher(http, file).Snapshot());
            Assert.Equal(2, resumed.TodayRequests); Assert.Equal(0, resumed.Requests);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void MeterResetsAtUtcMidnight()
    {
        var clock = new MeterClock(new(2026, 11, 20, 23, 59, 59, TimeSpan.Zero));
        var meter = new DailyRequestMeter(null, clock);
        meter.Record("https://example.org", "区块"); Assert.Equal(1, meter.Get("https://example.org").Total);
        clock.Now = clock.Now.AddSeconds(1);
        Assert.Empty(meter.SavedNodes()); Assert.Equal(0, meter.Get("https://example.org").Total);
        meter.Record("https://example.org", "余额"); Assert.Equal("余额 1", meter.Get("https://example.org").Breakdown);
    }
    private sealed class MeterClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task HeadAlreadyCarriesTheTipHeaderAndInvalidationRequiresAnotherRead()
    {
        var calls = 0;
        var handler = new Handler(async (r, ct) =>
        {
            calls++;
            using var content = JsonDocument.Parse(await r.Content!.ReadAsByteArrayAsync(ct));
            return content.RootElement.TryGetProperty("id_or_num", out var h) && h.GetString() == "0"
                ? Json("{\"blockID\":\"00000000000000001ebf88508a03865c71d452e25f4d51194196a1d22b6653dc\"}")
                : Json(JsonSerializer.Serialize(new { blockID = $"hash-{calls}", block_header = new { raw_data = new { number = 345, parentHash = "parent", timestamp = 1000 } } }));
        });
        using var http = new HttpClient(handler);
        var dispatcher = new ReadOnlyRequestDispatcher(http);
        var chain = new ChainReader(http, dispatcher, _ => new(Chain.Tron, "https://example.org", "fixture", RequestsPerSecond: 100));
        var config = new MonitorConfig("monitor", "test", Chain.Tron, "https://example.org", "", "", 6, 1, ApiKey: "fixture");
        var head = await chain.GetHeadAsync(config, default);
        Assert.Equal("hash-2", (await chain.ReadHeaderAsync(config, head, default)).Hash);
        Assert.Equal(2, calls);
        Assert.Equal("hash-3", (await chain.ReadFreshHeaderAsync(config, head, default)).Hash);
        dispatcher.InvalidateCache();
        Assert.Equal("hash-4", (await chain.ReadHeaderAsync(config, head, default)).Hash);
    }

    [Fact]
    public async Task RollbackVerificationFetchesFreshBlockEvenWhenOrdinaryHeaderWasCached()
    {
        var calls = 0;
        var handler = new Handler((_, _) => Task.FromResult(Json(JsonSerializer.Serialize(new {
            blockID = $"hash-{++calls}", block_header = new { raw_data = new { number = 345, parentHash = "parent", timestamp = 1000 } }
        }))));
        using var http = new HttpClient(handler);
        var chain = new ChainReader(http, new(http), _ => new(Chain.Tron, "https://example.org", "fixture", RequestsPerSecond: 100));
        var config = new MonitorConfig("monitor", "test", Chain.Tron, "https://example.org", "", "", 6, 1, ApiKey: "fixture");
        Assert.Equal("hash-1", (await chain.ReadHeaderAsync(config, 345, default)).Hash);
        Assert.Equal("hash-1", (await chain.ReadHeaderAsync(config, 345, default)).Hash);
        Assert.Equal("hash-2", (await chain.ReadFreshHeaderAsync(config, 345, default)).Hash);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task IdenticalConcurrentReadsShareOneRequestAndCacheResult()
    {
        var handler = new Handler(async (_, ct) => { await Task.Delay(50, ct); return Json("{\"success\":true,\"data\":[]}"); });
        using var http = new HttpClient(handler); var dispatcher = new ReadOnlyRequestDispatcher(http);
        var tasks = Enumerable.Range(0, 10).Select(async _ => { using var r = new HttpRequestMessage(HttpMethod.Get, "https://example.org/query"); return await dispatcher.SendAsync(r, default, TimeSpan.FromMinutes(1), 100); });
        await Task.WhenAll(tasks);
        using var cached = new HttpRequestMessage(HttpMethod.Get, "https://example.org/query"); await dispatcher.SendAsync(cached, default, TimeSpan.FromMinutes(1), 100);
        Assert.Equal(1, handler.Calls); var stats = Assert.Single(dispatcher.Snapshot()); Assert.Equal(1, stats.Requests); Assert.Equal(1, stats.Succeeded); Assert.True(stats.CacheHits >= 10); Assert.Equal(0, stats.Waiting); Assert.Equal(0, stats.Active);
    }
    [Fact]
    public async Task SharedRateLimitPreventsAnotherAddressRequestAndNewCredentialCanRecover()
    {
        var handler = new Handler((r, _) => Task.FromResult(r.Headers.GetValues("TRON-PRO-API-KEY").Single() == "new" ? Json("{}") : new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(120)) } }));
        using var http = new HttpClient(handler); var dispatcher = new ReadOnlyRequestDispatcher(http);
        using var a = Request("a", "old"); await Assert.ThrowsAsync<SourceRequestException>(() => dispatcher.SendAsync(a, default, requestsPerSecond: 100));
        using var b = Request("b", "old"); await Assert.ThrowsAsync<SourceRequestException>(() => dispatcher.SendAsync(b, default, requestsPerSecond: 100));
        Assert.Equal(1, handler.Calls); Assert.Equal(0, Assert.Single(dispatcher.Snapshot()).Waiting);
        using var rotated = Request("b", "new"); await dispatcher.SendAsync(rotated, default, requestsPerSecond: 100); Assert.Equal(2, handler.Calls);
    }
    [Fact]
    public async Task ApplicationLevelFailureIsNotAHealthyEmptyResponse()
    {
        var handler = new Handler((_, _) => Task.FromResult(Json("{\"success\":false,\"statusCode\":429,\"error\":\"private detail\"}")));
        using var http = new HttpClient(handler); var dispatcher = new ReadOnlyRequestDispatcher(http); using var r = Request("a", "key");
        var ex = await Assert.ThrowsAsync<SourceRequestException>(() => dispatcher.SendAsync(r, default));
        Assert.DoesNotContain("private", ex.Message); var stats = Assert.Single(dispatcher.Snapshot()); Assert.Equal(1, stats.Failed); Assert.Equal(1, stats.RateLimited); Assert.Equal(0, stats.Succeeded);
    }
    [Fact]
    public async Task GlobalConcurrencyNeverExceedsTwoAndQueueIsDrained()
    {
        var active = 0; var peak = 0;
        var handler = new Handler(async (_, ct) => { var current = Interlocked.Increment(ref active); peak = Math.Max(peak, current); try { await Task.Delay(60, ct); return Json("{}"); } finally { Interlocked.Decrement(ref active); } });
        using var http = new HttpClient(handler); var dispatcher = new ReadOnlyRequestDispatcher(http);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async i => { using var r = Request(i.ToString(), "key"); await dispatcher.SendAsync(r, default, requestsPerSecond: 100); }));
        Assert.InRange(peak, 1, 2); Assert.Equal(8, handler.Calls); Assert.Equal(0, Assert.Single(dispatcher.Snapshot()).Waiting);
    }
    [Fact]
    public async Task CancellingOneWaiterDoesNotCancelAnotherConsumer()
    {
        var started = Signal();
        var finish = Signal();
        var handler = new Handler(async (_, ct) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(ct);
            return Json("{}");
        });
        using var http = new HttpClient(handler);
        var dispatcher = new ReadOnlyRequestDispatcher(http);
        using var stop = new CancellationTokenSource();
        using var a = Request("same", "key");
        using var b = Request("same", "key");
        var cancelled = dispatcher.SendAsync(a, stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var other = dispatcher.SendAsync(b, default);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(other.IsCompleted);
        finish.TrySetResult();
        await other.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(0, Assert.Single(dispatcher.Snapshot()).Failed);
    }

    [Fact]
    public async Task CancellingLastQueuedWaiterNeverSendsItsRequest()
    {
        var bothStarted = Signal();
        var finish = Signal();
        var active = 0;
        var handler = new Handler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref active) == 2) bothStarted.TrySetResult();
            await finish.Task.WaitAsync(ct);
            return Json("{}");
        });
        using var http = new HttpClient(handler);
        var dispatcher = new ReadOnlyRequestDispatcher(http);
        using var first = Request("first", "key");
        using var second = Request("second", "key");
        var blockers = Task.WhenAll(dispatcher.SendAsync(first, default, requestsPerSecond: 100),
            dispatcher.SendAsync(second, default, requestsPerSecond: 100));
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var stop = new CancellationTokenSource();
        using var queued = Request("queued", "key");
        var cancelled = dispatcher.SendAsync(queued, stop.Token, requestsPerSecond: 100);
        Assert.Equal(1, Assert.Single(dispatcher.Snapshot()).Waiting);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await UntilAsync(() => Assert.Single(dispatcher.Snapshot()).Waiting == 0);
        finish.TrySetResult();
        await blockers.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, handler.Calls);
        using var retry = Request("queued", "key");
        await dispatcher.SendAsync(retry, default, requestsPerSecond: 100).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task CancellingLastRateLimitedWaiterStopsBeforeHttp()
    {
        var handler = new Handler((_, _) => Task.FromResult(Json("{}")));
        using var http = new HttpClient(handler);
        var dispatcher = new ReadOnlyRequestDispatcher(http);
        using var first = Request("first", "key");
        await dispatcher.SendAsync(first, default, requestsPerSecond: 1);
        using var stop = new CancellationTokenSource();
        using var waiting = Request("waiting", "key");
        var cancelled = dispatcher.SendAsync(waiting, stop.Token, requestsPerSecond: 1);
        Assert.Equal(1, Assert.Single(dispatcher.Snapshot()).Waiting);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await UntilAsync(() => Assert.Single(dispatcher.Snapshot()).Waiting == 0);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(0, Assert.Single(dispatcher.Snapshot()).Active);
    }

    [Fact]
    public async Task AbandonedFlightCannotRemoveOrCacheItsReplacement()
    {
        var started = Signal();
        var cancellationObserved = Signal();
        var releaseOld = Signal();
        var retryStarted = Signal();
        var finishRetry = Signal();
        var calls = 0;
        var handler = new Handler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException)
                {
                    cancellationObserved.TrySetResult();
                    await releaseOld.Task;
                    throw;
                }
            }
            retryStarted.TrySetResult();
            await finishRetry.Task.WaitAsync(ct);
            return Json("{\"retried\":true}");
        });
        using var http = new HttpClient(handler);
        var dispatcher = new ReadOnlyRequestDispatcher(http);
        using var stop = new CancellationTokenSource();
        using var first = Request("same", "key");
        var cancelled = dispatcher.SendAsync(first, stop.Token, TimeSpan.FromMinutes(1), 100);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var retryRequest = Request("same", "key");
        var retry = dispatcher.SendAsync(retryRequest, default, TimeSpan.FromMinutes(1), 100);
        await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        releaseOld.TrySetResult();
        await UntilAsync(() => Assert.Single(dispatcher.Snapshot()).Active == 1);
        using var coalescedRequest = Request("same", "key");
        var coalesced = dispatcher.SendAsync(coalescedRequest, default, TimeSpan.FromMinutes(1), 100);
        finishRetry.TrySetResult();
        var results = await Task.WhenAll(retry, coalesced).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.All(results, result => Assert.True(result.GetProperty("retried").GetBoolean()));
        using var cachedRequest = Request("same", "key");
        await dispatcher.SendAsync(cachedRequest, default, TimeSpan.FromMinutes(1), 100);
        Assert.Equal(2, handler.Calls);
        var stats = Assert.Single(dispatcher.Snapshot());
        Assert.Equal(1, stats.Succeeded);
        Assert.Equal(0, stats.Failed);
        Assert.Equal(0, stats.Waiting);
        Assert.Equal(0, stats.Active);
    }

    [Fact]
    public async Task CancellingLastWaiterStopsReadingResponseBodyAndAllowsRetry()
    {
        var stream = new BlockingReadStream();
        var calls = 0;
        var handler = new Handler((_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) }
            : Json("{}")));
        using var http = new HttpClient(handler);
        var dispatcher = new ReadOnlyRequestDispatcher(http);
        using var stop = new CancellationTokenSource();
        using var first = Request("stream", "key");
        var cancelled = dispatcher.SendAsync(first, stop.Token, TimeSpan.FromMinutes(1), 100);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await stream.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        using var retry = Request("stream", "key");
        await dispatcher.SendAsync(retry, default, TimeSpan.FromMinutes(1), 100).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, handler.Calls);
        Assert.Equal(0, Assert.Single(dispatcher.Snapshot()).Failed);
    }

    [Fact]
    public async Task HttpTimeoutIsAReportedFailureAndDoesNotCacheOrBlockRetry()
    {
        var calls = 0;
        var handler = new Handler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Json("{}");
        });
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(100) };
        var dispatcher = new ReadOnlyRequestDispatcher(http);
        using var first = Request("timeout", "key");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.SendAsync(first, default, TimeSpan.FromMinutes(1), 100));
        using var retry = Request("timeout", "key");
        await dispatcher.SendAsync(retry, default, TimeSpan.FromMinutes(1), 100).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, handler.Calls);
        var stats = Assert.Single(dispatcher.Snapshot());
        Assert.Equal(1, stats.Failed);
        Assert.Equal(1, stats.Succeeded);
        Assert.Equal(0, stats.Waiting);
        Assert.Equal(0, stats.Active);
    }

    [Fact]
    public async Task FailedRequestIsNotCachedAndSameRequestCanRetry()
    {
        var calls = 0;
        var handler = new Handler((_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : Json("{}")));
        using var http = new HttpClient(handler);
        var dispatcher = new ReadOnlyRequestDispatcher(http);
        using var first = Request("failed", "key");
        await Assert.ThrowsAsync<SourceRequestException>(() => dispatcher.SendAsync(first, default, TimeSpan.FromMinutes(1), 100));
        using var retry = Request("failed", "key");
        await dispatcher.SendAsync(retry, default, TimeSpan.FromMinutes(1), 100);
        using var cached = Request("failed", "key");
        await dispatcher.SendAsync(cached, default, TimeSpan.FromMinutes(1), 100);
        Assert.Equal(2, handler.Calls);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task UntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }

    private sealed class BlockingReadStream : Stream
    {
        public TaskCompletionSource Started { get; } = Signal();
        public TaskCompletionSource Cancelled { get; } = Signal();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            return 0;
        }
    }

    private static HttpRequestMessage Request(string path, string key) { var r = new HttpRequestMessage(HttpMethod.Get, "https://example.org/" + path); r.Headers.Add("TRON-PRO-API-KEY", key); return r; }
    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> callback) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) { Interlocked.Increment(ref _calls); return callback(request, cancellationToken); }
    }
}
