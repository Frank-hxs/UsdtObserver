using System.Net;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

/// <summary>账户余额解析：只采信「余额 + 对应钱包地址」完整的响应；空账户按未激活零余额处理。</summary>
public sealed class TronAccountReadTests
{
    private static readonly string Address = TronAddress.FromHex("41" + new string('2', 40));
    private static readonly NodeConnection Node = new(Chain.Tron, "https://fixture.invalid", "");

    private static TronTransferClient Client(string reply) =>
        new(new HttpClient(new FixedReply(reply)) { Timeout = TimeSpan.FromSeconds(10) });

    [Fact]
    public async Task BalanceWithoutMatchingAddressIsRejectedAsUnverified()
    {
        // 节点只返回 balance=101、没有账户地址：无法确认这笔余额属于所查钱包，必须视为未核实。
        var client = Client("{\"balance\":101}");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.GetTrxBalanceAsync(Node, Address));
        Assert.Contains("没有对应的钱包地址", error.Message);
    }

    [Fact]
    public async Task BalanceForAnotherAddressIsRejected()
    {
        var other = TronAddress.FromHex("41" + new string('3', 40));
        var client = Client($"{{\"address\":\"{TronAddress.ToHex(other)}\",\"balance\":5}}");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.GetTrxBalanceAsync(Node, Address));
        Assert.Contains("账户与所查钱包不符", error.Message);
    }

    [Fact]
    public async Task IdentifiedAccountBalanceIsAccepted()
    {
        var client = Client($"{{\"address\":\"{TronAddress.ToHex(Address)}\",\"balance\":42}}");
        Assert.Equal(42, await client.GetTrxBalanceAsync(Node, Address));
    }

    [Fact]
    public async Task EmptyAccountIsUnactivatedWithZeroBalance()
    {
        // 官方说明：{} 表示节点本次查询的状态里没有该账户（未激活）。按 0 余额、未激活处理。
        var client = Client("{}");
        var snapshot = await client.ReadAccountSnapshotAsync(Node, Address);
        Assert.Equal(0, snapshot.TrxSun);
        Assert.False(snapshot.Activated);
    }

    private sealed class FixedReply(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
    }
}
