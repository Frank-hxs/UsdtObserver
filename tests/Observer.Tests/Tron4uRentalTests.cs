using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class Tron4uRentalTests
{
    private static readonly MainWalletEntry Owner = new(1, Chain.Tron, TronAddress.FromHex("41" + new string('2',40)), "", true, 1);
    private static readonly string Payee = TronAddress.FromHex("41" + new string('3',40));
    private static DirectPayment Draft() => DirectPayment.Review(Owner.Address, Payee, "0.1", "30");
    private static ManualEnergyRental Session(Platform platform, DirectPayment draft, Tron4uCredential key, RentalJournal journal,
        Func<CancellationToken, Task<OutgoingWalletPreference>>? current = null, long? required = 75_000) =>
        new(Owner,draft,current ?? (_ => Task.FromResult(new OutgoingWalletPreference(OutgoingWalletSelection.Manual,Owner,1))),
            (_,_) => Task.FromResult(new DirectPaymentFees(required, 345, 5m, 0.345m, 7.5m, 0.345m, "")), platform.Api, key, journal);

    [Fact]
    public async Task QuoteOnlySendsPublicReadsForTheImportedPayer()
    {
        using var platform = new Platform();
        var draft = Draft();
        var journal = new RentalJournal("unused",Owner.Address);
        var key = new Tron4uCredential("unused");
        var flow = Session(platform,draft,key,journal);
        var quote = await flow.QuoteAsync(default);
        Assert.Equal(2,quote.Lots);
        Assert.Equal(70_000,quote.Missing);
        Assert.Equal(131_000,quote.Energy);
        Assert.Equal(3.6m,quote.Total);
        Assert.Equal(0.345m,quote.BandwidthFee);
        Assert.Equal(0,platform.AuthRequests);
        Assert.Equal(0,platform.Posts);
        platform.Available = 75_000;
        Assert.Equal(0,(await flow.QuoteAsync(default)).Lots);
        platform.Available = 9_500;
        Assert.Equal(1,(await flow.QuoteAsync(default)).Lots);
        platform.Stock = 64_000;
        Assert.False((await flow.QuoteAsync(default)).InStock);
        var other = Session(platform,draft,key,journal,_ => Task.FromResult(OutgoingWalletPreference.None));
        await Assert.ThrowsAsync<RentalIssue>(() => other.QuoteAsync(default));
        await Assert.ThrowsAsync<RentalIssue>(() => Session(platform,draft,key,journal,required:null).QuoteAsync(default));
    }

    [MySqlFact]
    public async Task CrossClientReservationPreventsDoubleChargeAndRecoversLostReceipts()
    {
        await using var db = await MySqlShardFixture.CreateAsync(1);
        using var platform = new Platform();
        var key = new Tron4uCredential(Path.Combine(db.Root,"config"));
        const string fakeKey = "offline-credential-for-rental-fixture";
        key.Save(fakeKey);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(db.Root,"config","tron4u-key.dpapi"));
        Assert.False(Encoding.UTF8.GetString(bytes).Contains(fakeKey,StringComparison.Ordinal));
        Assert.Equal(fakeKey,key.Read());
        var journal = new RentalJournal(db.MonitorPath,Owner.Address);
        var draft = Draft();
        var flow = Session(platform,draft,key,journal);
        var quote = await flow.QuoteAsync(default);
        var blank = await flow.ReadAsync(default);
        await Assert.ThrowsAsync<RentalIssue>(() => flow.PurchaseAsync(quote with { At = DateTimeOffset.UtcNow.AddMinutes(-2) },blank,default));
        platform.Price = 2.2m;
        await Assert.ThrowsAsync<RentalIssue>(() => flow.PurchaseAsync(quote,blank,default));
        platform.Price = 1.8m;
        await Assert.ThrowsAsync<RentalIssue>(() => Session(platform,draft,key,journal,_ => Task.FromResult(OutgoingWalletPreference.None))
            .PurchaseAsync(quote,blank,default));
        Assert.Equal(0,platform.Posts);

        async Task Buy(ManualEnergyRental f) { try { await f.PurchaseAsync(quote,blank,default); } catch (RentalIssue) { } }
        var second = Session(platform,draft,key,new RentalJournal(db.MonitorPath,Owner.Address));
        await Task.WhenAll(Buy(flow),Buy(second));
        Assert.Equal(1,platform.Posts);
        var accepted = await second.ReadAsync(default);
        Assert.Equal(RentalStatus.Pending,accepted.Attempt!.Status);
        Assert.Equal("test-1",accepted.Attempt.OrderId);
        Assert.True(ManualEnergyRental.Locked(accepted.Attempt,Guid.NewGuid()));
        var active = await second.RefreshAsync(accepted,"test-1",default);
        Assert.Equal(RentalStatus.Delegated,active.Attempt!.Status);
        Assert.True(ManualEnergyRental.Locked(active.Attempt,draft.RequestId));
        Assert.False(ManualEnergyRental.Locked(active.Attempt with { Expires = DateTimeOffset.UtcNow.AddMinutes(-1) },draft.RequestId));
        Assert.NotNull(active.Attempt.Expires);
        Assert.Equal(1,platform.Posts);

        platform.DropNextResponse = true;
        platform.Price = 2.25m;
        var later = Session(platform,Draft(),key,journal);
        var laterQuote = await later.QuoteAsync(default);
        await Assert.ThrowsAsync<RentalIssue>(() => later.PurchaseAsync(laterQuote,active,default));
        var uncertain = await later.ReadAsync(default);
        Assert.Equal(RentalStatus.Unknown,uncertain.Attempt!.Status);
        Assert.Equal("",uncertain.Attempt.OrderId);
        await Assert.ThrowsAsync<RentalIssue>(() => later.PurchaseAsync(laterQuote,uncertain,default));
        platform.Account = "different@example.invalid";
        await Assert.ThrowsAsync<RentalIssue>(() => later.FindAsync(uncertain,default));
        await Assert.ThrowsAsync<RentalIssue>(() => later.RefreshAsync(uncertain,"test-2",default));
        platform.Account = "fixture@example.invalid";
        var recovered = await later.FindAsync(uncertain,default);
        Assert.Equal("test-2",Assert.Single(recovered.Candidates).Id);
        Assert.False(recovered.CanRelease);
        await Assert.ThrowsAsync<RentalIssue>(() => later.RefreshAsync(uncertain,"test-1",default));
        var linked = await later.RefreshAsync(uncertain,"test-2",default);
        Assert.Equal(RentalStatus.Delegated,linked.Attempt!.Status);
        Assert.Equal(2,platform.Posts);
        var snapshot = await new RentalJournal(db.MonitorPath,Owner.Address).ReadAsync(default);
        Assert.Equal("test-2",snapshot.Attempt!.OrderId);
    }

    [MySqlFact]
    public async Task DefiniteRejectionAndExplicitRecoveryAreKeptDistinct()
    {
        await using var db = await MySqlShardFixture.CreateAsync(1);
        using var platform = new Platform { RejectPurchase = true };
        var key = new Tron4uCredential(Path.Combine(db.Root,"config"));
        key.Save("offline-credential-for-rental-fixture");
        var journal = new RentalJournal(db.MonitorPath,Owner.Address);
        var flow = Session(platform,Draft(),key,journal);
        var q = await flow.QuoteAsync(default);
        await Assert.ThrowsAsync<RentalIssue>(() => flow.PurchaseAsync(q,new("",null),default));
        var failed = await flow.ReadAsync(default);
        Assert.Equal(RentalStatus.Failed,failed.Attempt!.Status);
        Assert.False(ManualEnergyRental.Locked(failed.Attempt,q.PaymentId));
        var lost = failed.Attempt with { AttemptId = Guid.NewGuid(), Status = RentalStatus.Sending, Started = DateTimeOffset.UtcNow };
        var saved = await journal.ReplaceAsync(failed,lost,default);
        Assert.False((await flow.FindAsync(saved,default)).CanRelease);
        await Assert.ThrowsAsync<RentalIssue>(() => flow.ReleaseAsync(saved,default));
        var older = await journal.ReplaceAsync(saved,lost with { Started = lost.Started.AddMinutes(-3) },default);
        var found = await flow.FindAsync(older,default);
        Assert.Empty(found.Candidates);
        Assert.True(found.CanRelease);
        Assert.Equal(RentalStatus.Released,(await flow.ReleaseAsync(older,default)).Attempt!.Status);
        Assert.Equal(1,platform.Posts);
    }

    [MySqlFact]
    public async Task LostAutomaticReceiptIsHeldAcrossRestartAndCanBeReconciledWithoutSpending()
    {
        await using var db = await MySqlFixture.CreateAsync();
        Assert.True(StorageRegistry.TryGet(db.MonitorPath, out var target));
        await VerifyInterruptedChargeAsync(new ApplicationPaths(Path.Combine(db.Root, "billing")), target!);
    }

    internal static async Task VerifyInterruptedChargeAsync(ApplicationPaths paths, MySqlTarget target)
    {
        StorageRegistry.Register(paths.MonitoringDatabasePath, target);
        try
        {
            using var platform = new Platform { DropNextResponse = true };
            var key = new Tron4uCredential(paths.ConfigurationDirectory);
            key.Save("offline-credential-for-rental-fixture");
            var journal = new RentalJournal(paths.MonitoringDatabasePath, Owner.Address);
            var adapter = new SilentEnergyRental(paths, platform.Api);
            var receipt = await adapter.RentAsync(Owner.Address, 1, 65_500, 1.8m, default);
            Assert.False(receipt!.Delegated);
            Assert.Equal(1, platform.Posts);
            var saved = await journal.ReadAsync(default);
            var attempt = Assert.IsType<RentalAttempt>(saved.Attempt);
            Assert.Equal(RentalStatus.Unknown, attempt.Status);
            Assert.Equal("", attempt.OrderId);
            Assert.Equal(64, attempt.Account.Length);

            var restarted = new SilentEnergyRental(new ApplicationPaths(paths.BaseDirectory), platform.Api);
            await Assert.ThrowsAsync<RentalBillingHoldException>(() => restarted.CheckLedgerAsync(Owner.Address, default));
            Assert.False((await restarted.RentAsync(Owner.Address, 1, 65_500, 1.8m, default))!.Delegated);
            Assert.Equal(1, platform.Posts);

            var review = new RentalOrderReview(Owner.Address, platform.Api, key, journal);
            platform.Account = "another@example.invalid";
            await Assert.ThrowsAsync<RentalIssue>(() => review.FindAsync(saved, default));
            await Assert.ThrowsAsync<RentalIssue>(() => review.RefreshAsync(saved, "test-1", default));
            platform.Account = "fixture@example.invalid";
            Assert.Equal("test-1", Assert.Single((await review.FindAsync(saved, default)).Candidates).Id);

            // An incomplete bill list is never evidence that no charge occurred.
            var older = await journal.ReplaceAsync(saved, attempt with { Started = attempt.Started.AddHours(-1) }, default);
            platform.IncompleteListing = true;
            var partial = await review.FindAsync(older, default);
            Assert.False(partial.Complete);
            Assert.False(partial.CanRelease);
            await Assert.ThrowsAsync<RentalIssue>(() => review.ReleaseAsync(older, default));
            platform.IncompleteListing = false;

            // Old versions did not record the account. An empty search on an arbitrary account cannot release it.
            var legacy = await journal.ReplaceAsync(older, older.Attempt! with { Account = "" }, default);
            var missing = await review.FindAsync(legacy, default);
            Assert.True(missing.Complete);
            Assert.Empty(missing.Candidates);
            await Assert.ThrowsAsync<RentalIssue>(() => review.ReleaseAsync(legacy, default));
            await Assert.ThrowsAsync<RentalIssue>(() => review.RefreshAsync(legacy, "test-1", default));

            var inWindow = await journal.ReplaceAsync(legacy, attempt with { Account = "" }, default);
            var match = Assert.Single((await review.FindAsync(inWindow, default)).Candidates);
            await review.RefreshAsync(inWindow, match.Id, default);
            var reopened = await new RentalJournal(paths.MonitoringDatabasePath, Owner.Address).ReadAsync(default);
            Assert.Equal(match.Id, reopened.Attempt!.OrderId);
            Assert.Equal(attempt.Account, reopened.Attempt.Account);
            Assert.Equal(RentalStatus.Delegated, reopened.Attempt.Status);
            Assert.False((await restarted.RentAsync(Owner.Address, 1, 65_500, 1.8m, default))!.Delegated);
            Assert.Equal(1, platform.Posts);
            await VerifyDelegationTimeoutAsync(paths);
        }
        finally { StorageRegistry.Remove(paths.MonitoringDatabasePath); }
    }

    private static async Task VerifyDelegationTimeoutAsync(ApplicationPaths paths)
    {
        var owner = TronAddress.FromHex("41" + new string('4', 40));
        using var platform = new Platform { BillingOwner = owner, DelegationPending = true };
        var adapter = new SilentEnergyRental(paths, platform.Api, new PastDeadlineClock());
        var outcome = await adapter.RentAsync(owner, 1, 65_500, 1.8m, default);
        Assert.False(outcome!.Delegated);
        Assert.Contains("超时", outcome.Detail);
        var reopened = new SilentEnergyRental(paths, platform.Api);
        var blocked = await Assert.ThrowsAsync<RentalBillingHoldException>(() => reopened.CheckLedgerAsync(owner, default));
        Assert.Contains("test-1", blocked.Message);
        var saved = await new RentalJournal(paths.MonitoringDatabasePath, owner).ReadAsync(default);
        Assert.Equal(RentalStatus.Pending, saved.Attempt!.Status);
        Assert.Equal("test-1", saved.Attempt.OrderId);
        Assert.False((await reopened.RentAsync(owner, 1, 65_500, 1.8m, default))!.Delegated);
        Assert.Equal(1, platform.Posts);
    }

    private sealed class PastDeadlineClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Add(ref _ticks, TimeSpan.FromMinutes(2).Ticks);
    }

    private sealed class Platform : HttpMessageHandler
    {
        private sealed record Order(string order_id, string wallet_address, long energy, string amount, DateTimeOffset created_at,
            DateTimeOffset expires_at, string status, bool is_delegated, string delegate_tx_id, string source = "api");
        private readonly List<Order> _orders = [];
        private readonly HttpClient _http;
        internal Platform() { _http = new HttpClient(this,false); Api = new Tron4uApi(_http); }
        internal Tron4uApi Api { get; }
        internal decimal Price = 1.8m;
        internal long Available = 5000, Stock = 5_000_000;
        internal int Posts, AuthRequests;
        internal bool DropNextResponse;
        internal bool RejectPurchase;
        internal bool IncompleteListing;
        internal bool DelegationPending;
        internal string BillingOwner = Owner.Address;
        internal string Account = "fixture@example.invalid";
        protected override void Dispose(bool disposing) { if (disposing) _http.Dispose(); base.Dispose(disposing); }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("https://www.tron4u.com",uri.GetLeftPart(UriPartial.Authority));
            var path = uri.AbsolutePath;
            var auth = path.StartsWith("/api/energy",StringComparison.Ordinal) || path == "/api/user";
            if (auth)
            {
                Assert.Equal("Bearer",request.Headers.Authorization?.Scheme);
                Assert.Equal("offline-credential-for-rental-fixture",request.Headers.Authorization?.Parameter);
                Interlocked.Increment(ref AuthRequests);
            }
            else Assert.Null(request.Headers.Authorization);
            Assert.DoesNotContain(Payee, uri.AbsoluteUri);
            static HttpResponseMessage Ok(object o) => new(HttpStatusCode.OK) { Content = JsonContent.Create(o) };
            if (path == "/api/public/info") return Ok(new { energy=Stock,unit_energy=65_500,price=new {hour=Price} });
            if (path == "/api/tools/account_resource")
            {
                Assert.Equal("?address="+BillingOwner,uri.Query);
                return Ok(new {address=BillingOwner,activated=true,energy=Available});
            }
            if (path == "/api/user") return Ok(new { email=Account, balance="120" });
            if (path == "/api/energy" && request.Method == HttpMethod.Post)
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var body = doc.RootElement;
                Assert.Equal(3,body.EnumerateObject().Count());
                Assert.Equal(BillingOwner,body.GetProperty("address").GetString());
                var lots=body.GetProperty("num").GetInt64();
                var price=body.GetProperty("price").GetDecimal();
                Assert.Equal(Price*lots,price);
                var id = "test-"+Interlocked.Increment(ref Posts);
                if (RejectPurchase) return new HttpResponseMessage(HttpStatusCode.BadRequest);
                var now=DateTimeOffset.UtcNow;
                var formatted=price.ToString(System.Globalization.CultureInfo.InvariantCulture);
                lock (_orders) _orders.Add(new(id,BillingOwner,lots*65_500,formatted,now,now.AddHours(1),
                    DelegationPending ? "pending" : "active",!DelegationPending,DelegationPending ? "" : new string('a',64)));
                if (DropNextResponse) { DropNextResponse=false; throw new HttpRequestException("dropped response"); }
                return Ok(new {order_id=id,price=formatted,energy=lots*65_500});
            }
            if (path == "/api/energy")
            {
                Assert.Contains("wallet_address="+BillingOwner,uri.Query);
                Assert.Contains("source=api",uri.Query);
                lock(_orders) return Ok(new {total=_orders.Count + (IncompleteListing ? 1 : 0),data=_orders.ToArray()});
            }
            lock(_orders) return Ok(_orders.Single(o=>path=="/api/energy/"+o.order_id));
        }
    }
}
