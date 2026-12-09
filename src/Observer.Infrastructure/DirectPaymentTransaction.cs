using System.Buffers.Binary;
using System.Security.Cryptography;
using Google.Protobuf;
using ECPrivKey = NBitcoin.Secp256k1.ECPrivKey;
using Observer.Core;

namespace Observer.Infrastructure;

// Encode only the reviewed USDT transfer locally. The node supplies the reference block, never the contract to sign.
internal static class DirectPaymentTransaction
{
    public static SignedDirectPayment Sign(DirectPayment payment, BlockHeader block, long now, byte[] privateKey)
    {
        Validate(payment.Owner, block, now, privateKey);
        var raw = EncodeRaw(payment, blockId: BlockId(block), now);
        return SignRaw(raw, privateKey);
    }

    /// <summary>本地签名一笔原生 TRX 转账（TransferContract）。仅用于两跳执行前给匹配地址补充费用，不广播。</summary>
    public static SignedDirectPayment SignTrx(string owner, string recipient, long amountSun, BlockHeader block, long now, byte[] privateKey)
    {
        Validate(owner, block, now, privateKey);
        _ = TronAddress.ToHex(recipient);
        if (amountSun <= 0) throw new ArgumentOutOfRangeException(nameof(amountSun));
        var transfer = Encode(p =>
        {
            Bytes(p, 1, Convert.FromHexString(TronAddress.ToHex(owner)));
            Bytes(p, 2, Convert.FromHexString(TronAddress.ToHex(recipient)));
            Number(p, 3, amountSun);
        });
        var argument = Encode(p =>
        {
            p.WriteTag(1, WireFormat.WireType.LengthDelimited);
            p.WriteString("type.googleapis.com/protocol.TransferContract");
            Bytes(p, 2, transfer);
        });
        var contract = Encode(p => { Number(p, 1, 1); Bytes(p, 2, argument); });
        var raw = Encode(p =>
        {
            Bytes(p, 1, BlockId(block)[6..8]);
            Bytes(p, 4, BlockId(block)[8..16]);
            Number(p, 8, checked(now + 120_000));
            Bytes(p, 11, contract);
            Number(p, 14, now);
        });
        return SignRaw(raw, privateKey);
    }

    private static void Validate(string owner, BlockHeader block, long now, byte[] privateKey)
    {
        var blockId = BlockId(block);
        if (blockId.Length != 32 || block.Height <= 0 || BinaryPrimitives.ReadInt64BigEndian(blockId) != block.Height ||
            block.TimeUtc < now - 300_000 || block.TimeUtc > now + 30_000)
            throw new InvalidDataException("TRON 参考区块过旧或不完整，请检查节点与系统时间");
        if (TronWalletGenerator.DeriveAddress(privateKey) != owner)
            throw new MainWalletException("InvalidPrivateKey");
    }

    private static byte[] BlockId(BlockHeader block) => Convert.FromHexString(block.Hash);

    private static SignedDirectPayment SignRaw(byte[] raw, byte[] privateKey)
    {
        var hash = SHA256.HashData(raw);
        using var key = ECPrivKey.Create(privateKey);
        if (!key.TrySignRecoverable(hash, out var signature) || signature == null)
            throw new InvalidOperationException("主钱包签名未完成");
        var compact = new byte[65];
        signature.WriteToSpanCompact(compact.AsSpan(0, 64), out var recovery);
        compact[64] = checked((byte)(27 + recovery));
        return new(Convert.ToHexStringLower(hash), Convert.ToHexStringLower(Envelope(raw, compact)));
    }

    internal static byte[] CallData(DirectPayment payment)
    {
        var call = new byte[68];
        Convert.FromHexString("a9059cbb").CopyTo(call, 0);
        Convert.FromHexString(TronAddress.ToHex(payment.Recipient)).AsSpan(1).CopyTo(call.AsSpan(16, 20));
        BinaryPrimitives.WriteInt64BigEndian(call.AsSpan(60), payment.AmountSun);
        return call;
    }

    internal static int EstimateBandwidth(DirectPayment payment, long now)
    {
        // TAPOS fragments and a compact signature have fixed lengths. java-tron reserves
        // MAX_RESULT_SIZE_IN_TX (64 bytes) for the result of this single contract call.
        return Envelope(EncodeRaw(payment, new byte[32], now), new byte[65]).Length + 64;
    }

    private static byte[] Envelope(byte[] raw, byte[] signature) =>
        Encode(p => { Bytes(p, 1, raw); Bytes(p, 2, signature); });

    private static byte[] EncodeRaw(DirectPayment payment, byte[] blockId, long now)
    {
        var trigger = Encode(p =>
        {
            Bytes(p, 1, Convert.FromHexString(TronAddress.ToHex(payment.Owner)));
            Bytes(p, 2, Convert.FromHexString(TronAddress.ToHex(MainWalletAsset.TronUsdt)));
            Bytes(p, 4, CallData(payment));
        });
        var argument = Encode(p =>
        {
            p.WriteTag(1, WireFormat.WireType.LengthDelimited);
            p.WriteString("type.googleapis.com/protocol.TriggerSmartContract");
            Bytes(p, 2, trigger);
        });
        var contract = Encode(p => { Number(p, 1, 31); Bytes(p, 2, argument); });
        return Encode(p =>
        {
            Bytes(p, 1, blockId[6..8]);
            Bytes(p, 4, blockId[8..16]);
            Number(p, 8, checked(now + 120_000));
            Bytes(p, 11, contract);
            Number(p, 14, now);
            Number(p, 18, payment.FeeLimitSun);
        });
    }

    /// <summary>把已签名的交易十六进制拆成 raw_data_hex 与签名列表（CatFee 无感节点 JSON 广播格式）。</summary>
    internal static (string RawHex, string[] Signatures) SplitSigned(string txHex)
    {
        var raw = "";
        var signatures = new List<string>();
        var input = new CodedInputStream(Convert.FromHexString(txHex));
        while (!input.IsAtEnd)
        {
            var tag = input.ReadTag();
            if (tag == 10) raw = Convert.ToHexStringLower(input.ReadBytes().ToByteArray());
            else if (tag == 18) signatures.Add(Convert.ToHexStringLower(input.ReadBytes().ToByteArray()));
            else input.SkipLastField();
        }
        return (raw, signatures.ToArray());
    }

    private static byte[] Encode(Action<CodedOutputStream> write)
    {
        using var buffer = new MemoryStream();
        using var writer = new CodedOutputStream(buffer, leaveOpen: true);
        write(writer);
        writer.Flush();
        return buffer.ToArray();
    }

    private static void Bytes(CodedOutputStream p, int field, byte[] value)
    {
        p.WriteTag(field, WireFormat.WireType.LengthDelimited);
        p.WriteBytes(ByteString.CopyFrom(value));
    }

    private static void Number(CodedOutputStream p, int field, long value)
    {
        p.WriteTag(field, WireFormat.WireType.Varint);
        p.WriteInt64(value);
    }
}
