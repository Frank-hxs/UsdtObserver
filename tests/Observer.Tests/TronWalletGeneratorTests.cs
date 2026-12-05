using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class TronWalletGeneratorTests
{
    private const string OrderHex = "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364141";

    [Fact]
    public void ScalarOneMatchesIndependentPublicAddressVectorWithoutChangingInput()
    {
        // Scalar 1 has the SEC secp256k1 generator as its public key. The public address/hex pair
        // is independently fixed by the official TronWeb test suite:
        // https://github.com/tronprotocol/tronweb/blob/master/test/index.test.ts
        var key = new byte[32];
        key[^1] = 1;
        var address = TronWalletGenerator.DeriveAddress(key);
        Assert.Equal("TMVQGm1qAQYVdetCeGRRkTWYYrLXuHK2HC", address);
        Assert.Equal("417e5f4552091a69125d5dfcb7b8c2659029395bdf", TronAddress.ToHex(address));
        Assert.True(key[^1] == 1 && key.AsSpan(0, 31).IndexOfAnyExcept((byte)0) < 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(31)]
    [InlineData(33)]
    [InlineData(64)]
    public void RejectsNon32BytePrivateKeys(int length) =>
        Assert.Throws<ArgumentException>(() => TronWalletGenerator.DeriveAddress(new byte[length]));

    [Fact]
    public void RejectsZeroScalar() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => TronWalletGenerator.DeriveAddress(new byte[32]));

    [Theory]
    [InlineData(OrderHex)]
    [InlineData("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364142")]
    [InlineData("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF")]
    public void RejectsScalarsAtOrAboveCurveOrder(string hex) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => TronWalletGenerator.DeriveAddress(Convert.FromHexString(hex)));

    [Fact]
    public void AcceptsLastValidScalar()
    {
        var key = Convert.FromHexString("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFEBAAEDCE6AF48A03BBFD25E8CD0364140");
        var address = TronWalletGenerator.DeriveAddress(key);
        Assert.StartsWith("41", TronAddress.ToHex(address));
    }

    [Fact]
    public void GeneratedWalletsHaveDistinctValidAddressesAndScalars()
    {
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        var order = Convert.FromHexString(OrderHex);
        for (var index = 0; index < 32; index++)
        {
            using var wallet = TronWalletGenerator.Generate();
            // Keep assertions from dumping generated private-key bytes on a test failure.
            Assert.True(wallet.PrivateKey.Length == 32);
            Assert.True(wallet.PrivateKey.AsSpan().IndexOfAnyExcept((byte)0) >= 0);
            Assert.True(wallet.PrivateKey.AsSpan().SequenceCompareTo(order) < 0);
            Assert.Equal(wallet.Address, TronWalletGenerator.DeriveAddress(wallet.PrivateKey));
            Assert.True(addresses.Add(wallet.Address));
            Assert.StartsWith("41", TronAddress.ToHex(wallet.Address));
        }
    }

    [Fact]
    public void DisposeClearsOwnedBufferAndIsRepeatable()
    {
        var wallet = TronWalletGenerator.Generate();
        var buffer = wallet.PrivateKey;
        var address = wallet.Address;
        wallet.Dispose();
        Assert.True(buffer.AsSpan().IndexOfAnyExcept((byte)0) < 0);
        wallet.Dispose();
        Assert.True(ReferenceEquals(buffer, wallet.PrivateKey));
        Assert.True(buffer.AsSpan().IndexOfAnyExcept((byte)0) < 0);
        Assert.Equal(address, wallet.Address);
    }

    [Fact]
    public void GeneratedWalletsOwnSeparateBuffers()
    {
        using var first = TronWalletGenerator.Generate();
        using var second = TronWalletGenerator.Generate();
        Assert.False(ReferenceEquals(first.PrivateKey, second.PrivateKey));
        first.Dispose();
        Assert.True(first.PrivateKey.AsSpan().IndexOfAnyExcept((byte)0) < 0);
        Assert.True(second.PrivateKey.AsSpan().IndexOfAnyExcept((byte)0) >= 0);
        Assert.Equal(second.Address, TronWalletGenerator.DeriveAddress(second.PrivateKey));
    }
}
