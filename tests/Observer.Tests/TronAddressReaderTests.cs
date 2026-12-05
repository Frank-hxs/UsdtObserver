using System.Net;
using System.Text;
using System.Text.Json;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class TronAddressReaderTests
{
    private const string Tx = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Contract = "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t";
    private static readonly string A = TronAddress.FromHex("41" + new string('1', 40));
    private static readonly string B = TronAddress.FromHex("41" + new string('2', 40));
    private static MonitorConfig Config(string address) => new("stream", "test", Chain.Tron, "https://example.org", Contract, address, 6, 100, ApiKey: "fixture-key");
    private static AddressWindow Window(string address) => new("scope", Config(address), 1000, 3000, 150, "h150", null);
    [Fact]
    public async Task TargetedQueryVerifiesReceiptAndKeepsMultipleLogsFromOneTransaction()
    {
        var handler = new Handler(); using var http = new HttpClient(handler); var dispatcher = new ReadOnlyRequestDispatcher(http);
        var reader = new TronAddressHistoryReader(dispatcher, new Headers(), _ => new(Chain.Tron, "https://example.org", "fixture-key", RequestsPerSecond: 100));
        var result = await reader.ReadPageAsync(Window(A), default);
        Assert.Equal(2, result.Events.Count); Assert.Equal(new[] { 0, 1 }, result.Events.Select(e => e.Ordinal)); Assert.Equal(1, handler.Receipts); Assert.Equal(1, handler.Pages);
        Assert.All(result.Events, e => { Assert.Equal(Tx, e.TxHash); Assert.Equal(101, e.Height); Assert.Equal("h101", e.BlockHash); Assert.Equal(-1, e.TxIndex); });
    }
    [Fact]
    public async Task SharedTransactionReceiptIsNotFetchedAgainForTheOtherAddress()
    {
        var handler = new Handler(); using var http = new HttpClient(handler); var dispatcher = new ReadOnlyRequestDispatcher(http);
        var reader = new TronAddressHistoryReader(dispatcher, new Headers(), _ => new(Chain.Tron, "https://example.org", "fixture-key", RequestsPerSecond: 100));
        var a = await reader.ReadPageAsync(Window(A), default); var b = await reader.ReadPageAsync(Window(B), default);
        Assert.Equal(2, handler.Pages); Assert.Equal(1, handler.Receipts); Assert.Equal(a.Events.Select(e => e.Key), b.Events.Select(e => e.Key));
    }
    [Fact]
    public async Task PaginationKeepsBoundsAndEncodesFingerprintInsteadOfFollowingRemoteLinks()
    {
        var handler = new Handler { Fingerprint = "fp & one" }; using var http = new HttpClient(handler); var dispatcher = new ReadOnlyRequestDispatcher(http);
        var reader = new TronAddressHistoryReader(dispatcher, new Headers(), _ => new(Chain.Tron, "https://example.org", "fixture-key", RequestsPerSecond: 100));
        var first = await reader.ReadPageAsync(Window(A), default);
        await reader.ReadPageAsync(Window(A) with { Fingerprint = first.NextFingerprint }, default);
        Assert.Equal("fp & one", first.NextFingerprint); Assert.All(handler.Uris, uri => Assert.Equal("example.org", uri.Host));
        Assert.Contains(handler.Uris, u => u.Query.Contains("fingerprint=fp%20%26%20one", StringComparison.Ordinal));
        Assert.All(handler.Uris.Where(u => u.AbsolutePath.Contains("/v1/accounts/")), u => { Assert.Contains("min_timestamp=1000", u.Query); Assert.Contains("max_timestamp=3000", u.Query); Assert.Contains("only_confirmed=true", u.Query); });
    }
    [Theory]
    [InlineData("amount")]
    [InlineData("contract")]
    [InlineData("failed-receipt")]
    [InlineData("outside-window")]
    [InlineData("foreign-address")]
    public async Task InvalidIndexOrReceiptCannotBecomeSuccessfulCoverage(string corruption)
    {
        var handler = new Handler { Corruption = corruption }; using var http = new HttpClient(handler);
        var reader = new TronAddressHistoryReader(new(http), new Headers(), _ => new(Chain.Tron, "https://example.org", "fixture-key", RequestsPerSecond: 100));
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadPageAsync(Window(A), default));
    }
    [Fact]
    public async Task RecentFirstPageUsesDescendingOrderWhileHistoricalPagesRemainAscending()
    {
        var handler = new Handler(); using var http = new HttpClient(handler);
        var reader = new TronAddressHistoryReader(new(http), new Headers(), _ => new(Chain.Tron, "https://example.org", "fixture-key", RequestsPerSecond: 100));
        await reader.ReadPageAsync(Window(A), default);
        await reader.ReadPageAsync(Window(A) with { NewestFirst = true }, default);
        var pages = handler.Uris.Where(u => u.AbsolutePath.Contains("/v1/accounts/")).ToArray();
        Assert.Contains("block_timestamp,asc", Uri.UnescapeDataString(pages[0].Query));
        Assert.Contains("block_timestamp,desc", Uri.UnescapeDataString(pages[1].Query));
        Assert.DoesNotContain("fingerprint=", pages[1].Query);
        Assert.All(pages, p => Assert.DoesNotContain("only_from=", p.Query));
    }
    [Fact]
    public async Task OutgoingCloseoutAddsOnlyFromAndDoesNotPublishIncomingReceiptLogs()
    {
        var handler = new Handler { IncludeIncomingLog = true }; using var http = new HttpClient(handler);
        var reader = new TronAddressHistoryReader(new(http), new Headers(), _ => new(Chain.Tron, "https://example.org", "fixture-key", RequestsPerSecond: 100));
        var normal = await reader.ReadPageAsync(Window(A), default);

        var outgoing = await reader.ReadPageAsync(Window(A) with { NewestFirst = true, OutgoingOnly = true }, default);

        var pages = handler.Uris.Where(u => u.AbsolutePath.Contains("/v1/accounts/")).ToArray();
        Assert.DoesNotContain("only_from=", pages[0].Query); Assert.Contains("only_from=true", pages[1].Query);
        Assert.Equal(2, normal.Events.Count); Assert.Equal(A, Assert.Single(outgoing.Events).From);
        Assert.DoesNotContain(outgoing.Events, e => e.To == A); Assert.Equal(1, handler.Receipts);
    }
    [Fact]
    public async Task OutgoingQueryRejectsIncomingIndexRowsBeforeRequestingTheirReceipt()
    {
        var handler = new Handler(); using var http = new HttpClient(handler);
        var reader = new TronAddressHistoryReader(new(http), new Headers(), _ => new(Chain.Tron, "https://example.org", "fixture-key", RequestsPerSecond: 100));

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadPageAsync(Window(B) with { NewestFirst = true, OutgoingOnly = true }, default));

        Assert.Equal(1, handler.Pages); Assert.Equal(0, handler.Receipts);
    }
    private sealed class Headers : IChainReader
    {
        public int Calls { get; private set; }
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) => throw new InvalidOperationException();
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token) => throw new InvalidOperationException("地址监听不得读取整块回执");
        public Task<BlockHeader> ReadHeaderAsync(MonitorConfig config, long height, CancellationToken token)
        {
            Calls++; return Task.FromResult(new BlockHeader(height, $"h{height}", $"h{height - 1}", 2000));
        }
    }
    [Fact]
    public async Task SeveralReceiptsFromOneSolidBlockReadOneHeader()
    {
        var handler = new Handler { Transactions = [Tx, new string('b', 64), new string('c', 64)] };
        var headers = new Headers(); using var http = new HttpClient(handler);
        var reader = new TronAddressHistoryReader(new(http), headers, _ => new(Chain.Tron, "https://example.org", "fixture-key", RequestsPerSecond: 100));
        var page = await reader.ReadPageAsync(Window(A), default);
        Assert.Equal(6, page.Events.Count); Assert.Equal(1, handler.Pages); Assert.Equal(3, handler.Receipts); Assert.Equal(1, headers.Calls);
    }
    private sealed class Handler : HttpMessageHandler
    {
        public int Pages, Receipts;
        public string? Fingerprint { get; init; }
        public string? Corruption { get; init; }
        public bool IncludeIncomingLog { get; init; }
        public string[] Transactions { get; init; } = [Tx];
        public List<Uri> Uris { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri!); Assert.Equal("fixture-key", request.Headers.GetValues("TRON-PRO-API-KEY").Single()); object body;
            if (request.Method == HttpMethod.Get)
            {
                Pages++;
                body = new { success = true, data = Transactions.Select(id => new { transaction_id = id, token_info = new { address = Corruption == "contract" ? B : Contract, decimals = 6 }, block_timestamp = Corruption == "outside-window" ? 9000 : 2000, from = Corruption == "foreign-address" ? B : A, to = B, type = "Transfer", value = Corruption == "amount" ? "9" : "1" }), meta = new { fingerprint = Fingerprint, links = new { next = Fingerprint == null ? null : "https://untrusted.invalid/ignored" } } };
            }
            else
            {
                Assert.Equal("/walletsolidity/gettransactioninfobyid", request.RequestUri!.AbsolutePath); Receipts++;
                var topicA = new string('0', 24) + TronAddress.ToHex(A)[2..]; var topicB = new string('0', 24) + TronAddress.ToHex(B)[2..];
                var log = new { address = TronAddress.ToHex(Contract)[2..], topics = new[] { "ddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef", topicA, topicB }, data = 1.ToString("x64") };
                var incoming = new { address = TronAddress.ToHex(Contract)[2..], topics = new[] { "ddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef", topicB, topicA }, data = 1.ToString("x64") };
                using var input = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
                body = new { id = input.RootElement.GetProperty("value").GetString(), blockNumber = 101, blockTimeStamp = 2000, receipt = new { result = Corruption == "failed-receipt" ? "REVERT" : "SUCCESS" }, log = IncludeIncomingLog ? new[] { log, incoming } : new[] { log, log } };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        }
    }
}
