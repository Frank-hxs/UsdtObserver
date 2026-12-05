using System.Security.Cryptography;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC.Multiplier;

namespace Observer.Infrastructure;

/// <summary>Creates ordinary random TRON key pairs locally, without network access.</summary>
public static class TronWalletGenerator
{
    private static readonly X9ECParameters Curve = SecNamedCurves.GetByName("secp256k1")
        ?? throw new InvalidOperationException("secp256k1 curve is unavailable");
    private static readonly byte[] Order = Curve.N.ToByteArrayUnsigned();

    public static GeneratedTronWallet Generate()
    {
        var privateKey = new byte[32];
        try
        {
            // Rejection sampling preserves a uniform distribution in [1, n - 1].
            do { RandomNumberGenerator.Fill(privateKey); } while (!IsValidScalar(privateKey));
            return new GeneratedTronWallet(DeriveAddress(privateKey), privateKey);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(privateKey);
            throw;
        }
    }

    /// <summary>Derives an address from a 32-byte, big-endian scalar without changing the supplied buffer.</summary>
    public static string DeriveAddress(ReadOnlySpan<byte> privateKey)
    {
        if (privateKey.Length != 32)
            throw new ArgumentException("TRON private keys must contain exactly 32 bytes", nameof(privateKey));
        if (!IsValidScalar(privateKey))
            throw new ArgumentOutOfRangeException(nameof(privateKey), "Private key is outside the secp256k1 scalar range");

        var scalar = new BigInteger(1, privateKey);
        // Use the base-point multiplier selected by Bouncy Castle's ECKeyPairGenerator.
        var publicKey = new FixedPointCombMultiplier().Multiply(Curve.G, scalar).Normalize().GetEncoded(false);
        // TRON hashes X || Y with legacy Keccak-256, excluding the uncompressed 0x04 byte.
        // Specification: https://developers.tron.network/docs/account
        var digest = new KeccakDigest(256);
        digest.BlockUpdate(publicKey.AsSpan(1));
        Span<byte> hash = stackalloc byte[32];
        digest.DoFinal(hash);
        Span<byte> address = stackalloc byte[21];
        address[0] = 0x41;
        hash[^20..].CopyTo(address[1..]);
        return TronAddress.FromHex(Convert.ToHexString(address));
    }

    private static bool IsValidScalar(ReadOnlySpan<byte> value)
    {
        var nonzero = 0;
        foreach (var item in value) nonzero |= item;
        return nonzero != 0 && value.SequenceCompareTo(Order) < 0;
    }
}

/// <summary>Owns one private-key buffer. Dispose clears that buffer; callers must also clear any copies they create.</summary>
public sealed class GeneratedTronWallet : IDisposable
{
    internal GeneratedTronWallet(string address, byte[] privateKey)
    {
        Address = address;
        PrivateKey = privateKey;
    }

    public string Address { get; }
    public byte[] PrivateKey { get; }

    public void Dispose() => CryptographicOperations.ZeroMemory(PrivateKey);
}
