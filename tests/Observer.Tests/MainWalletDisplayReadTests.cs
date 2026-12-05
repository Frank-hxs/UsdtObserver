using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class MainWalletDisplayReadTests
{
    private static readonly string Owner = TronAddress.FromHex("41" + new string('1', 40));
    private static readonly string ContractHex = "41" + new string('2', 40);
    private static readonly NodeConnection Node = new(Chain.Tron, "https://fixture.invalid", "fixture", RequestsPerSecond: 100);

    [Fact]
    public async Task MissingAccountCanStillHaveTokens()
    {
        using var node = new BalanceNode(new { }, Token(1_250_000));
        var read = await ReadAsync(node);
        Assert.Equal(1_250_000L, read.Usdt);
        Assert.Null(read.Trx);
        Assert.True(read.Partial);
        Assert.Contains("可能尚未激活", read.TrxIssue);
        Assert.Equal(ContractHex, node.Caller, ignoreCase: true);
        Assert.Equal(2, node.Requests);
    }

    [Fact]
    public async Task InvalidTokenReplyPreservesVerifiedNativeZero()
    {
        using var node = new BalanceNode(new { address = TronAddress.ToHex(Owner) }, new
        {
            result = new { result = true }, transaction = new { ret = new[] { new { ret = "FAILED" } } },
            constant_result = new[] { new string('0', 64) }
        });
        var read = await ReadAsync(node);
        Assert.Null(read.Usdt);
        Assert.Equal(0L, read.Trx);
        Assert.Contains("合约调用失败", read.UsdtIssue);
    }

    [Fact]
    public async Task ExplicitZeroAndMissingAccountAreDifferent()
    {
        using var node = new BalanceNode(new { address = Owner, balance = 0 }, Token(0));
        var read = await ReadAsync(node);
        Assert.True(read.Complete);
        Assert.Equal(0L, read.Usdt);
        Assert.Equal(0L, read.Trx);
        Assert.Equal("", read.Issue);
    }

    [Theory]
    [InlineData(401, "{}", "拒绝访问")]
    [InlineData(429, "{}", "限流")]
    [InlineData(403, "{\"message\":\"daily request quota exceeded\"}", "额度")]
    public async Task ProviderRefusalStopsAdditionalRequests(int status, string body, string reason)
    {
        using var node = new BalanceNode(new { }, Token(0)) { Status = (HttpStatusCode)status, ErrorBody = body };
        var read = await ReadAsync(node);
        Assert.Null(read.Usdt); Assert.Null(read.Trx);
        Assert.NotNull(read.Cooldown);
        Assert.Contains(reason, read.CooldownReason);
        Assert.Equal(1, node.Requests);
    }

    private static object Token(long value) => new { result = new { result = true }, constant_result = new[] { value.ToString("x64") } };
    private static async Task<WalletBalanceReading> ReadAsync(BalanceNode node)
    {
        using var http = new HttpClient(node, false);
        return await new ReadOnlyWalletBalances(new(http)).ReadForDisplayAsync(Node, TronAddress.FromHex(ContractHex), Owner, default);
    }

    private sealed class BalanceNode(object account, object token) : HttpMessageHandler
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string ErrorBody = "{}";
        public string Caller = "";
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Assert.Equal(HttpMethod.Post, request.Method);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (request.RequestUri!.AbsolutePath == "/wallet/getaccount")
            {
                Assert.Equal(TronAddress.ToHex(Owner), json.RootElement.GetProperty("address").GetString());
                return new(Status) { Content = Status == HttpStatusCode.OK ? JsonContent.Create(account) : new StringContent(ErrorBody) };
            }
            Assert.Equal("/wallet/triggerconstantcontract", request.RequestUri.AbsolutePath);
            Assert.Equal("balanceOf(address)", json.RootElement.GetProperty("function_selector").GetString());
            Assert.Equal(TronAddress.ToHex(Owner)[2..].PadLeft(64, '0'), json.RootElement.GetProperty("parameter").GetString());
            Caller = json.RootElement.GetProperty("owner_address").GetString()!;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(token) };
        }
    }
}
