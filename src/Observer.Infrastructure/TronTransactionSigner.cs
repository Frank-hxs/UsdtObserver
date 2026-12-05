using System.Globalization;
using System.Security.Cryptography;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;
using Org.BouncyCastle.Math.EC.Multiplier;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>本地 TRON 交易签名：secp256k1 + SHA-256（RFC 6979 确定性 nonce），签名后立即校验恢复公钥。</summary>
public static class TronTransactionSigner
{
    private static readonly X9ECParameters Curve = SecNamedCurves.GetByName("secp256k1")
        ?? throw new InvalidOperationException("secp256k1 curve is unavailable");
    private static readonly ECDomainParameters Domain = new(Curve.Curve, Curve.G, Curve.N, Curve.H);
    private static readonly BigInteger HalfOrder = Curve.N.ShiftRight(1);

    /// <summary>计算交易哈希（txID）：SHA-256(raw_data 字节)。节点要求签名覆盖该哈希。</summary>
    public static byte[] TransactionId(byte[] rawData) => SHA256.HashData(rawData);

    /// <summary>
    /// 用 32 字节私钥签名 raw_data，返回 65 字节 r||s||recoveryId。任何失败都不泄露密钥材料；
    /// 返回前先以恢复公钥复核签名，避免把坏签名广播上链。
    /// </summary>
    public static byte[] Sign(ReadOnlySpan<byte> privateKey, byte[] rawData)
    {
        if (privateKey.Length != 32) throw new ArgumentException("TRON 私钥必须为 32 字节", nameof(privateKey));
        var scalar = new BigInteger(1, privateKey.ToArray());
        if (scalar.SignValue <= 0 || scalar.CompareTo(Curve.N) >= 0)
            throw new ArgumentException("TRON 私钥不在 secp256k1 标量范围", nameof(privateKey));

        var hash = TransactionId(rawData);
        // RFC 6979 确定性签名：同一密钥与同一数据恒等，避免随机 nonce 失误导致密钥泄露。
        var signer = new ECDsaSigner(new HMacDsaKCalculator(new Sha256Digest()));
        signer.Init(true, new ECPrivateKeyParameters(scalar, Domain));
        var signature = signer.GenerateSignature(hash);
        var r = signature[0];
        var s = signature[1];
        // 低 s 规范化；翻转 s 时恢复位需同步取反。
        var lowS = s.CompareTo(HalfOrder) > 0;
        if (lowS) s = Curve.N.Subtract(s);

        var publicPoint = new FixedPointCombMultiplier().Multiply(Curve.G, scalar).Normalize();
        var recoveryId = RecoverId(publicPoint, r, s, hash);
        if (recoveryId < 0) throw new InvalidOperationException("签名恢复位推导失败；交易未广播");

        var encoded = new byte[65];
        r.ToByteArrayUnsigned().CopyTo(encoded, 0);
        s.ToByteArrayUnsigned().CopyTo(encoded, 32);
        encoded[64] = (byte)recoveryId;
        // 广播前的最终防线：恢复出的公钥必须与私钥推导一致。
        var recovered = RecoverPublicKey(encoded, hash);
        if (recovered == null || !recovered.AffineXCoord.ToBigInteger().Equals(publicPoint.AffineXCoord.ToBigInteger())
            || !recovered.AffineYCoord.ToBigInteger().Equals(publicPoint.AffineYCoord.ToBigInteger()))
            throw new InvalidOperationException("签名自校验未通过；交易未广播");
        return encoded;
    }

    /// <summary>从 (r,s,recid) 恢复公钥点；失败返回 null，绝不抛异常。</summary>
    private static Org.BouncyCastle.Math.EC.ECPoint? RecoverPublicKey(byte[] signature, byte[] hash)
    {
        var r = new BigInteger(1, signature, 0, 32);
        var s = new BigInteger(1, signature, 32, 32);
        if (r.SignValue <= 0 || r.CompareTo(Curve.N) >= 0 || s.SignValue <= 0 || s.CompareTo(Curve.N) >= 0) return null;
        var parity = signature[64] & 1;
        var R = DecodeR(r, parity);
        if (R == null || !R.IsValid()) return null;
        var e = new BigInteger(1, hash);
        if (e.CompareTo(Curve.N) >= 0) e = e.Mod(Curve.N);
        var eInverse = e.Negate().Mod(Curve.N);
        var rInverse = r.ModInverse(Curve.N);
        var q = R.Multiply(s).Add(Curve.G.Multiply(eInverse)).Normalize().Multiply(rInverse).Normalize();
        return q.IsValid() ? q : null;
    }

    /// <summary>枚举 R 的两种 Y 奇偶，返回与真实公钥匹配的恢复位；失败返回 -1。</summary>
    private static int RecoverId(Org.BouncyCastle.Math.EC.ECPoint publicPoint, BigInteger r, BigInteger s, byte[] hash)
    {
        var e = new BigInteger(1, hash);
        if (e.CompareTo(Curve.N) >= 0) e = e.Mod(Curve.N);
        var eInverse = e.Negate().Mod(Curve.N);
        var rInverse = r.ModInverse(Curve.N);
        for (var parity = 0; parity < 2; parity++)
        {
            var R = DecodeR(r, parity);
            if (R == null || !R.IsValid()) continue;
            var q = R.Multiply(s).Add(Curve.G.Multiply(eInverse)).Normalize().Multiply(rInverse).Normalize();
            if (!q.IsValid()) continue;
            if (q.AffineXCoord.ToBigInteger().Equals(publicPoint.AffineXCoord.ToBigInteger())
                && q.AffineYCoord.ToBigInteger().Equals(publicPoint.AffineYCoord.ToBigInteger()))
                return parity;
        }
        return -1;
    }

    /// <summary>R = (r, 奇偶为 parity 的 Y)。签名器输出的 r 总在 [1, n)，故 R.x = r，无需 n 偏移。</summary>
    private static Org.BouncyCastle.Math.EC.ECPoint? DecodeR(BigInteger r, int parity)
    {
        if (r.SignValue <= 0 || r.CompareTo(Curve.N) >= 0) return null;
        var encoded = new byte[33];
        encoded[0] = (byte)(0x02 | (parity & 1));
        var body = r.ToByteArrayUnsigned();
        body.CopyTo(encoded, 33 - body.Length);
        try { return Curve.Curve.DecodePoint(encoded); }
        catch (ArgumentException) { return null; }
    }
}

/// <summary>已签名的 TRON 交易：只携带公开信息（raw_data 与签名），可直接广播。</summary>
public sealed record SignedTronTransaction(string TxId, string RawDataHex, string SignatureHex)
{
    public override string ToString() => TxId;
}

/// <summary>构造与签名后的 TRC20 转账交易。Amount 单位为最小单位（sun 级整数）。</summary>
public static class TronTransferEncoding
{
    private const string TransferSelector = "a9059cbb";

    /// <summary>transfer(address,uint256) 的 ABI 参数：20 字节地址补齐 32 字节 + 32 字节金额。入参为 42 位 41 前缀十六进制。</summary>
    public static string TransferParameter(string toAddressHex, long amount)
    {
        var body = ValidateHex(toAddressHex);
        if (amount <= 0) throw new ArgumentOutOfRangeException(nameof(amount));
        return body.PadLeft(64, '0') + amount.ToString("x64", CultureInfo.InvariantCulture);
    }

    public static string BalanceOfParameter(string addressHex) => ValidateHex(addressHex).PadLeft(64, '0');

    private static string ValidateHex(string addressHex)
    {
        if (addressHex == null || addressHex.Length != 42 || !addressHex.StartsWith("41", StringComparison.OrdinalIgnoreCase)
            || addressHex.Any(c => Uri.IsHexDigit(c) == false))
            throw new FormatException("TRON 地址十六进制应为 41 开头的 42 位字符");
        return addressHex[2..];
    }

    public static long ParseConstantResult(string hex) => TronBalanceResponse.DecodeUsdt(hex);

    public static SignedTronTransaction SignTransfer(byte[] privateKey, string rawDataHex, string txId)
    {
        var raw = Convert.FromHexString(rawDataHex);
        var expected = Convert.ToHexString(TronTransactionSigner.TransactionId(raw)).ToLowerInvariant();
        if (!string.Equals(expected, txId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("节点返回的交易哈希与本地计算不一致；交易未签名");
        var signature = TronTransactionSigner.Sign(privateKey, raw);
        return new(txId, rawDataHex, Convert.ToHexString(signature).ToLowerInvariant());
    }
}
