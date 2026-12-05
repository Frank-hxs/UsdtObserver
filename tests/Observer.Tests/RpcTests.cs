using System.Net;
using System.Text;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class RpcTests
{
    private static MonitorConfig Config => new("a", "test", Chain.Ethereum, "https://example.org", "0x" + new string('a', 40), "0x" + new string('b', 40), 6, 100);
    [Fact]
    public async Task RejectsWrongNetwork()
    {
        using var http = new HttpClient(new Handler("{\"result\":\"0x38\"}"));
        await Assert.ThrowsAsync<InvalidDataException>(() => new ChainReader(http).GetHeadAsync(Config, default));
    }
    [Fact]
    public async Task RpcErrorsAreNotEmptyResults()
    {
        using var http = new HttpClient(new Handler("{\"error\":{\"code\":-32005}}"));
        await Assert.ThrowsAsync<IOException>(() => new ChainReader(http).GetHeadAsync(Config, default));
    }
    [Fact]
    public async Task HttpRateLimitCannotBecomeSuccess()
    {
        using var http = new HttpClient(new Handler("{}", HttpStatusCode.TooManyRequests));
        await Assert.ThrowsAsync<SourceRequestException>(() => new ChainReader(http).GetHeadAsync(Config, default));
    }
    [Fact]
    public async Task ReadsCorrectNetworkAndHead()
    {
        using var http = new HttpClient(new Handler("{\"result\":\"0x1\"}"));
        Assert.Equal(1, await new ChainReader(http).GetHeadAsync(Config, default));
    }
    [Fact]
    public async Task RateLimitRetainsRetryAfterWithoutLeakingResponseBody()
    {
        using var http = new HttpClient(new RichHandler(HttpStatusCode.TooManyRequests, "private provider response", retryAfter: 120));
        var error = await Assert.ThrowsAsync<SourceRequestException>(() => new ChainReader(http).GetHeadAsync(Config, default));
        Assert.Equal(TimeSpan.FromSeconds(120), error.RetryAfter); Assert.DoesNotContain("private", error.Message);
    }
    [Fact]
    public async Task OversizedResponseIsRejectedBeforeParsing()
    {
        using var http = new HttpClient(new RichHandler(HttpStatusCode.OK, "{}", length: 33 * 1024 * 1024));
        await Assert.ThrowsAsync<InvalidDataException>(() => new ChainReader(http).GetHeadAsync(Config, default));
    }
    [Fact]
    public async Task MissingResultIsIncompleteRatherThanAnEmptyChain()
    {
        using var http = new HttpClient(new Handler("{}"));
        await Assert.ThrowsAsync<InvalidDataException>(() => new ChainReader(http).GetHeadAsync(Config, default));
    }
    private sealed class RichHandler(HttpStatusCode code, string payload, int? retryAfter = null, long? length = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(code) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            if (retryAfter is { } seconds) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            if (length is { } bytes) response.Content.Headers.ContentLength = bytes;
            return Task.FromResult(response);
        }
    }
    private sealed class Handler(string payload, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(payload, Encoding.UTF8, "application/json") });
        }
    }
}
