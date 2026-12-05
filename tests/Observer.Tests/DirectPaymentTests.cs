using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using NBitcoin.Secp256k1;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class DirectPaymentTests
{
    private static readonly string Recipient = TronAddress.FromHex("41" + new string('2',40));
    private static readonly string Source = TronAddress.FromHex("41" + new string('1',40));
    private const string EventTopic = "ddf252ad1be2c89b69c2b068fc378daa952ba7f163c4a11628f55a4df523b3ef";
    private static BlockHeader Header(long now) => new(77, "000000000000004d" + new string('a',48), "", now);
    private static DirectPaymentRecord Example => new(1,"fixture",1,Source,Recipient,1_000_004,30_000_000,new string('9',64),
        DirectPaymentState.Submitted,"");

    [Theory]
    [InlineData("0")] [InlineData("-1")] [InlineData("1.0000001")] [InlineData("1,2")]
    [InlineData("1e2")] [InlineData("1.")] [InlineData("9223372036854.775808")] [InlineData("0.000000")]
    public void InvalidAmountsCannotReachReview(string amount) =>
        Assert.Throws<FormatException>(() => DirectPayment.Review(Source,Recipient,amount,"30"));

    [Fact]
    public void ReviewRequiresEntireChecksummedAddressAndBindsUnits()
    {
        var payment = DirectPayment.Review(Source," " + Recipient + " ","0.000001","15.05");
        Assert.Equal(1,payment.AmountSun); Assert.Equal(15_050_000,payment.FeeLimitSun);
        Assert.Throws<FormatException>(() => DirectPayment.Review(Source,Recipient[..33],"1","30"));
        Assert.Throws<FormatException>(() => DirectPayment.Review(Source,Recipient,"1","15001"));
    }

    [Fact]
    public void SignedEnvelopeContainsExactlyTheReviewedPaymentAndRecoversTheImportedKey()
    {
        // Publicly known vector key, offline test only. No live node is used.
        var key = new byte[32]; key[^1]=1;
        string owner = TronWalletGenerator.DeriveAddress(key);
        var payment = DirectPayment.Review(owner,Recipient,"1.000004","30");
        const long now = 1_800_000_000_000L;
        var signed = DirectPaymentTransaction.Sign(payment,Header(now),now,key);
        var outer = new CodedInputStream(Convert.FromHexString(signed.TransactionHex));
        byte[] Bytes(CodedInputStream p, uint tag) { Assert.Equal(tag,p.ReadTag()); return p.ReadBytes().ToByteArray(); }
        long Number(CodedInputStream p,uint tag) { Assert.Equal(tag,p.ReadTag()); return p.ReadInt64(); }
        byte[] raw = Bytes(outer,10), signature = Bytes(outer,18); Assert.True(outer.IsAtEnd);
        var hash = System.Security.Cryptography.SHA256.HashData(raw);
        Assert.Equal(Convert.ToHexStringLower(hash),signed.Hash);
        // Independent offline vector built with the official TronWeb SDK 6.5.1.
        Assert.Equal("781d8c0536838beb4a4b48b14ee35a1b08a0d5278ea5cc4ebcbc6a93395692eb", signed.Hash);
        Assert.Equal("3d179a7cdc2fc2546b2eac9721a71c522e6c4242f79e65f9b1b8e5630227b6e577879a96196d04b0281fc567539509968045c830cf5dac484cb4940ee8fa04911b",
            Convert.ToHexStringLower(signature));
        Assert.True(SecpRecoverableECDSASignature.TryCreateFromCompact(signature.AsSpan(0,64),signature[64]-27,out var compact));
        Assert.True(ECPubKey.TryRecover(Context.Instance,compact!,hash,out var pub));
        using var expected = ECPrivKey.Create(key);
        Assert.Equal(expected.CreatePubKey().ToBytes(),pub!.ToBytes());
        var data = new CodedInputStream(raw);
        Assert.Equal("004D",Convert.ToHexString(Bytes(data,10)));
        Assert.Equal(new string('A',16),Convert.ToHexString(Bytes(data,34)));
        Assert.Equal(now+120_000,Number(data,64));
        var contract = new CodedInputStream(Bytes(data,90));
        Assert.Equal(31,Number(contract,8));
        var any = new CodedInputStream(Bytes(contract,18)); Assert.True(contract.IsAtEnd);
        Assert.Equal(10u,any.ReadTag()); Assert.Equal("type.googleapis.com/protocol.TriggerSmartContract",any.ReadString());
        var invoke = new CodedInputStream(Bytes(any,18)); Assert.True(any.IsAtEnd);
        Assert.Equal(TronAddress.ToHex(owner),Convert.ToHexStringLower(Bytes(invoke,10)));
        Assert.Equal(TronAddress.ToHex(MainWalletAsset.TronUsdt),Convert.ToHexStringLower(Bytes(invoke,18)));
        var abi = Bytes(invoke,34); Assert.True(invoke.IsAtEnd);
        Assert.Equal("a9059cbb" + TronAddress.ToHex(Recipient)[2..].PadLeft(64,'0') + 1_000_004L.ToString("x64"),Convert.ToHexStringLower(abi));
        Assert.Equal(now,Number(data,112)); Assert.Equal(30_000_000,Number(data,144)); Assert.True(data.IsAtEnd);
        Assert.Throws<InvalidDataException>(() => DirectPaymentTransaction.Sign(payment,Header(now-400_000),now,key));
    }

    [Fact]
    public void ReceiptsRequireTheSameHashContractOwnerRecipientAndAmount()
    {
        var row=Example;
        JsonElement Receipt(string owner,string recipient,long amount,string contract,string hash,string result) => JsonSerializer.SerializeToElement(new
        {
            id=hash,blockNumber=888,receipt=new {result},log=new[]{new
            {
                address=TronAddress.ToHex(contract)[2..],data=amount.ToString("x64"),
                topics=new[]{EventTopic,TronAddress.ToHex(owner)[2..].PadLeft(64,'0'),TronAddress.ToHex(recipient)[2..].PadLeft(64,'0')}
            }}
        });
        var ok=Receipt(Source,Recipient,row.AmountSun,MainWalletAsset.TronUsdt,row.Hash,"SUCCESS");
        Assert.Equal(DirectPaymentState.Confirmed,DirectPaymentService.InterpretReceipt(ok,row).Item1);
        foreach(var wrong in new[]{row with{Hash=new string('8',64)},row with{AmountSun=9},row with{Owner=Recipient},row with{Recipient=Source}})
            Assert.Null(DirectPaymentService.InterpretReceipt(ok,wrong).Item1);
        Assert.Null(DirectPaymentService.InterpretReceipt(Receipt(Source,Recipient,row.AmountSun,Source,row.Hash,"SUCCESS"),row).Item1);
        Assert.Equal(DirectPaymentState.ExecutionFailed,DirectPaymentService.InterpretReceipt(Receipt(Source,Recipient,1,Source,row.Hash,"REVERT"),row).Item1);
        Assert.Null(DirectPaymentService.InterpretReceipt(JsonSerializer.SerializeToElement(new{}),row).Item1);
    }

    [Theory]
    [InlineData("SUCCESS",true,true,DirectPaymentState.Submitted)]
    [InlineData("SUCCESS",true,false,DirectPaymentState.AwaitingResult)]
    [InlineData("DUP_TRANSACTION_ERROR",false,true,DirectPaymentState.AwaitingResult)]
    [InlineData("CONTRACT_VALIDATE_ERROR",false,true,DirectPaymentState.NodeRejected)]
    public void BroadcastRequiresTheExpectedAcknowledgement(string code,bool result,bool matching,DirectPaymentState expected)
    {
        var reply=JsonSerializer.SerializeToElement(new {code,result,txid=matching?Example.Hash:""});
        Assert.Equal(expected,DirectPaymentService.InterpretBroadcast(reply,Example.Hash).Item1);
    }

    [MySqlFact]
    public async Task UsesCurrentWalletWithoutBalanceCheckAndNeverReplaysAConfirmedRequest()
    {
        await using var fixture=await MySqlShardFixture.CreateAsync(1);
        await fixture.ReserveMainWalletDatabaseAsync(); await fixture.ReserveHistoryDatabaseAsync(); await fixture.ReserveDirectDatabaseAsync();
        var wallets=new MySqlMainWalletStore(fixture.VaultPath);
        var first=await wallets.ImportPrivateKeyAsync("first",RandomNumberGenerator.GetBytes(32));
        await wallets.OutgoingPreferenceAsync();
        var second=await wallets.ImportPrivateKeyAsync("second",RandomNumberGenerator.GetBytes(32));
        var ledger=WalletHistoryStore.ForMainWallets(fixture.VaultPath)!;
        var anotherClient=WalletHistoryStore.ForMainWallets(fixture.VaultPath)!;
        await Task.WhenAll(ledger.DirectPageAsync(long.MaxValue,1,default),anotherClient.DirectPageAsync(long.MaxValue,1,default));
        var node=new FakeNode();
        using var service=new DirectPaymentService(wallets,ledger,()=>new NodeConnection(Chain.Tron,"https://fixture.invalid",""),node,null,new HttpClient(node));
        var old=DirectPayment.Review(first.Address,Recipient,"9","2");
        await wallets.SetOutgoingPreferenceAsync(second.Address);
        var stale=await Assert.ThrowsAsync<MainWalletException>(()=>service.SubmitReviewedAsync(old,default));
        Assert.Equal("FundingWalletChanged",stale.Code); Assert.Equal(0,node.Broadcasts);
        Assert.Empty(await ledger.DirectPageAsync(long.MaxValue,25,default));
        var approved=DirectPayment.Review(second.Address,Recipient,"1.000004","30");
        var outcomes=await Task.WhenAll(service.SubmitReviewedAsync(approved,default),service.SubmitReviewedAsync(approved,default));
        Assert.Equal(outcomes[0].Hash,outcomes[1].Hash); Assert.Equal(1,node.Broadcasts);
        var saved=Assert.Single(await ledger.DirectPageAsync(long.MaxValue,25,default));
        Assert.Equal(second.Address,saved.Owner); Assert.Equal(Recipient,saved.Recipient);
        Assert.Equal(DirectPaymentState.Submitted,saved.State);
        node.LoseReply=true;
        var ambiguous=DirectPayment.Review(second.Address,Recipient,"2","30");
        var response=await service.SubmitReviewedAsync(ambiguous,default);
        Assert.Contains("交易哈希",response.Message);
        var reopened=WalletHistoryStore.ForMainWallets(fixture.VaultPath)!;
        var pending=Assert.Single(await reopened.DirectPageAsync(long.MaxValue,1,default));
        Assert.Equal(DirectPaymentState.AwaitingResult,pending.State);
        Assert.Equal(saved.Id,Assert.Single(await reopened.DirectPageAsync(pending.Id,1,default)).Id);
        await service.SubmitReviewedAsync(ambiguous,default);
        Assert.Equal(2,node.Broadcasts);
        Assert.Contains("失败",await service.CheckReceiptAsync(pending,default));
        Assert.Equal(DirectPaymentState.ExecutionFailed,(await reopened.FindDirectAsync(pending.RequestId,default))!.State);
        await ledger.UpdateDirectAsync(pending.Hash,DirectPaymentState.Submitted,"",default);
        Assert.Equal(DirectPaymentState.ExecutionFailed,(await reopened.FindDirectAsync(pending.RequestId,default))!.State);

        var cursor=await ledger.ReadCursorAsync(second,default);
        var transfer=new Transfer("test","test",111,new string('0',64),saved.Hash,0,saved.Owner,saved.Recipient,saved.AmountSun.ToString(),saved.CreatedUtc);
        await ledger.CommitPageAsync(second,cursor,cursor,[transfer],default);
        Assert.Contains(await reopened.DirectPageAsync(long.MaxValue,25,default), r => r.Id == saved.Id && r.State == DirectPaymentState.Confirmed);
        Assert.Equal(DirectPaymentState.Confirmed,(await reopened.FindDirectAsync(saved.RequestId,default))!.State);
    }

    private sealed class FakeNode : HttpMessageHandler,IChainReader
    {
        public int Broadcasts;
        public bool LoseReply;
        public Task<long> GetHeadAsync(MonitorConfig config,CancellationToken token) => Task.FromResult(77L);
        public Task<BlockHeader> ReadHeaderAsync(MonitorConfig config,long h,CancellationToken token) =>
            Task.FromResult(Header(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config,long h,CancellationToken token) => throw new NotSupportedException();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
        {
            var json=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(token)).RootElement;
            object reply;
            switch(req.RequestUri!.AbsolutePath)
            {
                case "/wallet/broadcasthex":
                    Interlocked.Increment(ref Broadcasts);
                    if(LoseReply) throw new HttpRequestException("fixture connection closed");
                    var wire=new CodedInputStream(Convert.FromHexString(json.GetProperty("transaction").GetString()!));
                    Assert.Equal(10u,wire.ReadTag());
                    var hash=System.Security.Cryptography.SHA256.HashData(wire.ReadBytes().ToByteArray());
                    reply=new {result=true,code="SUCCESS",txid=Convert.ToHexStringLower(hash)};
                    break;
                case "/walletsolidity/gettransactioninfobyid":
                    reply=new {id=json.GetProperty("value").GetString(),blockNumber=22,receipt=new {result="OUT_OF_ENERGY"}};
                    break;
                default: throw new InvalidOperationException("Unexpected endpoint " + req.RequestUri.AbsolutePath);
            }
            return new(HttpStatusCode.OK) {Content=System.Net.Http.Json.JsonContent.Create(reply)};
        }
    }
}
