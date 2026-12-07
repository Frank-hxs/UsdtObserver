using System.Net;
using System.Net.Http.Json;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class CatFeeDirectRentalTests
{
    private static readonly string Payer = TronAddress.FromHex("41" + new string('2', 40));
    private static readonly string Recipient = TronAddress.FromHex("41" + new string('3', 40));
    private static readonly CatFeeCredentials Credentials = CatFeeCredentials.Review("fixture-account", "fixture-secret");

    [Fact]
    public async Task QuoteIsReadOnlyAndOrderingBindsPayerAndClientOrderId()
    {
        using var handler = new Platform();
        using var http = new HttpClient(handler);
        var api = new CatFeeApi(http);
        Assert.Equal(20_000_000, (await api.BalanceAsync(Credentials, default)).TrxSun);
        Assert.Equal(2_000_000, await api.EstimateAsync(65_000, Credentials, default));
        Assert.Equal(0, handler.Posts);

        var id = Guid.NewGuid();
        var order = await api.CreateAsync(Payer, 65_000, id, Credentials, default);
        Assert.False(order.Confirmed);
        Assert.Equal(id.ToString("N"), order.ClientOrderId);
        Assert.Equal(2_000_000, order.PaidSun);
        Assert.True((await api.LookupAsync(id, Credentials, default)).Confirmed);
        Assert.Equal(1, handler.Posts);
    }

    [Fact]
    public async Task AccountDisplayKeepsMissingUsdtSeparateFromAConfirmedZero()
    {
        using var handler = new Platform { ReturnsUsdtBalance = false };
        using var http = new HttpClient(handler);
        var api = new CatFeeApi(http);
        Assert.Equal(new CatFeeAccountBalance(20_000_000, null), await api.ReadAccountBalanceAsync(Credentials, default));
        handler.ReturnsUsdtBalance = true;
        Assert.Equal(new CatFeeAccountBalance(20_000_000, 0), await api.ReadAccountBalanceAsync(Credentials, default));
        Assert.Equal(0, handler.Posts);
    }

    [Fact]
    public async Task ExplicitRejectionIsDistinctFromAnUnknownResponse()
    {
        using var handler = new Platform { Reject = true };
        using var http = new HttpClient(handler);
        var api = new CatFeeApi(http);
        await Assert.ThrowsAsync<CatFeeRejected>(() => api.CreateAsync(Payer, 65_000, Guid.NewGuid(), Credentials, default));
        handler.Reject = false;
        handler.LoseResponse = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => api.CreateAsync(Payer, 65_000, Guid.NewGuid(), Credentials, default));
    }

    [MySqlFact]
    public async Task HigherRequoteCannotBuyAndAnUncertainOrderIsLookedUpByTheSameId()
    {
        await using var db = await MySqlShardFixture.CreateAsync(1);
        var paths = new ApplicationPaths(db.Root);
        new CatFeeCredential(paths.ConfigurationDirectory).Save(Credentials);
        using var handler = new Platform();
        using var http = new HttpClient(handler);
        var api = new CatFeeApi(http);
        var payment = DirectPayment.Review(Payer, Recipient, "1", "30");
        var flow = new CatFeeDirectRental(paths, api);
        var quote = await flow.QuoteAsync(50_000, default);
        Assert.Equal(65_000, quote.Energy);
        handler.PriceSun++;
        await Assert.ThrowsAsync<CatFeeQuoteChanged>(() => flow.RentAsync(payment, quote.Energy, quote, default));
        Assert.Equal(0, handler.Posts);

        handler.PriceSun = quote.PriceSun;
        handler.LoseResponse = true;
        await Assert.ThrowsAsync<RentalIssue>(() => flow.RentAsync(payment, quote.Energy, quote, default));
        Assert.Equal(1, handler.Posts);
        var reopened = new CatFeeDirectRental(paths, api);
        var result = await reopened.RentAsync(payment, quote.Energy, quote, default);
        Assert.True(result.Confirmed);
        Assert.Equal(handler.ClientOrderId, result.ClientOrderId);
        Assert.Equal(1, handler.Posts);
    }

    private sealed class Platform : HttpMessageHandler
    {
        public int Posts { get; private set; }
        public long PriceSun { get; set; } = 2_000_000;
        public bool LoseResponse { get; set; }
        public bool Reject { get; set; }
        public bool ReturnsUsdtBalance { get; set; } = true;
        public string ClientOrderId { get; private set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.Equal("https", uri.Scheme);
            Assert.Equal("api.catfee.io", uri.Host);
            var time = Assert.Single(request.Headers.GetValues("CF-ACCESS-TIMESTAMP"));
            Assert.Equal(Credentials.Key, Assert.Single(request.Headers.GetValues("CF-ACCESS-KEY")));
            // 签名串必须包含查询参数（文档：sign = timestamp + method + requestPath）。
            var signedPath = uri.AbsolutePath + uri.Query;
            Assert.Equal(CatFeeApi.Signature(Credentials.Secret, time, request.Method.Method, signedPath),
                Assert.Single(request.Headers.GetValues("CF-ACCESS-SIGN")));
            if (uri.AbsolutePath == "/v1/account")
                return ReturnsUsdtBalance ? Json(new { balance = 20_000_000, balance_usdt = 0 })
                    : Json(new { balance = 20_000_000 });
            if (uri.AbsolutePath == "/v1/estimate")
            {
                Assert.Equal("?quantity=65000&duration=1h", uri.Query);
                return Json(PriceSun);
            }
            Assert.Equal("/v1/order", uri.AbsolutePath);
            var post = request.Method == HttpMethod.Post;
            if (post)
            {
                Posts++;
                Assert.StartsWith("?quantity=65000&duration=1h&receiver=" + Payer + "&activate=false&client_order_id=", uri.Query);
                ClientOrderId = uri.Query[^32..];
                if (Reject) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
                if (LoseResponse) throw new HttpRequestException("fixture lost response");
            }
            else Assert.Equal("?client_order_id=" + ClientOrderId, uri.Query);
            return Json(new
            {
                id = "fixture-id", client_order_id = ClientOrderId, receiver = Payer, resource_type = "ENERGY", quantity = 65000,
                status = post ? "PAYMENT_SUCCESS" : "DELEGATE_SUCCESS",
                confirm_status = post ? "UNCONFIRMED" : "DELEGATION_CONFIRMED", pay_amount_sun = PriceSun
            });
        }

        private static Task<HttpResponseMessage> Json(object data) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { code = 0, data }) });
    }
}
