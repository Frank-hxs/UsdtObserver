using System.Buffers.Binary;
using System.Security.Cryptography;
using Observer.Core;
using Observer.Infrastructure;

namespace Observer.Tests;

public sealed class WalletGenerationProcessTests
{
    [Fact]
    public async Task PasswordBootstrapIsLengthPrefixedRawBytesRatherThanJson()
    {
        byte[] password = [0x41, 0x22, 0x5c, 0xe4, 0xb8, 0xad, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47];
        using var stream = new MemoryStream();
        byte[]? received = null;
        try
        {
            await WalletGenerationProtocol.WritePasswordAsync(stream, password);
            var wire = stream.ToArray();
            Assert.Equal(password.Length + sizeof(int), wire.Length);
            Assert.Equal(password.Length, BinaryPrimitives.ReadInt32LittleEndian(wire));
            Assert.True(wire.AsSpan(sizeof(int)).SequenceEqual(password));
            CryptographicOperations.ZeroMemory(wire);
            stream.Position = 0;
            received = await WalletGenerationProtocol.ReadPasswordAsync(stream);
            Assert.Equal(password, received);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
            if (received != null) CryptographicOperations.ZeroMemory(received);
            CryptographicOperations.ZeroMemory(stream.GetBuffer());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(4097)]
    [InlineData(int.MaxValue)]
    public async Task InvalidPasswordFrameLengthsAreRejectedBeforePayloadRead(int length)
    {
        var prefix = new byte[sizeof(int)]; BinaryPrimitives.WriteInt32LittleEndian(prefix, length);
        using var stream = new MemoryStream(prefix);
        await Assert.ThrowsAsync<InvalidDataException>(() => WalletGenerationProtocol.ReadPasswordAsync(stream));
        Assert.Equal(sizeof(int), stream.Position);
    }

    [Fact]
    public async Task TruncatedPasswordAndPublicFramesFailInsteadOfAcceptingPartialData()
    {
        var bytes = new byte[6]; BinaryPrimitives.WriteInt32LittleEndian(bytes, 12);
        using var password = new MemoryStream(bytes);
        await Assert.ThrowsAsync<EndOfStreamException>(() => WalletGenerationProtocol.ReadPasswordAsync(password));
        using var message = new MemoryStream(bytes);
        await Assert.ThrowsAsync<EndOfStreamException>(() => WalletGenerationProtocol.ReadPublicAsync<WalletGenerationMessage>(message));
    }

    [Fact]
    public async Task PublicConfigurationAndProgressUseSeparateFrames()
    {
        using var stream = new MemoryStream();
        var configuration = new WalletGenerationConfiguration("C:\\test\\vault.db", "C:\\test\\catalog.db", "C:\\test\\observer.db");
        var progress = new WalletGenerationMessage("progress", 32, "TExamplePublicAddress", CountVerified: false);
        await WalletGenerationProtocol.WritePublicAsync(stream, configuration);
        await WalletGenerationProtocol.WritePublicAsync(stream, progress);
        stream.Position = 0;
        Assert.Equal(configuration, await WalletGenerationProtocol.ReadPublicAsync<WalletGenerationConfiguration>(stream));
        Assert.Equal(progress, await WalletGenerationProtocol.ReadPublicAsync<WalletGenerationMessage>(stream));
        Assert.Equal(stream.Length, stream.Position);
    }

    [Fact]
    public async Task PasswordWriteRejectsEmptyAndOversizedInputsWithoutWritingAnything()
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => WalletGenerationProtocol.WritePasswordAsync(stream, ReadOnlyMemory<byte>.Empty));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => WalletGenerationProtocol.WritePasswordAsync(stream, new byte[WalletGenerationProtocol.MaximumPasswordBytes + 1]));
        Assert.Equal(0, stream.Length);
    }

    [Fact]
    public async Task MissingWorkerPreflightIsSanitizedAndCreatesNoWalletFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "ObserverWorkerPreflight", Guid.NewGuid().ToString("N"));
        await using var host = CreateHost(root);
        var notifications = 0; host.Changed += () => Interlocked.Increment(ref notifications);
        byte[] password = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        try
        {
            var errors = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
                await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(password)))));
            Assert.All(errors, error => Assert.Equal("Wallet worker startup failed: WorkerUnavailable", error.Message));
            Assert.Equal(WalletGenerationState.Faulted, host.Snapshot.State);
            Assert.Equal("WorkerUnavailable", host.Snapshot.Error);
            Assert.Equal(0, host.Snapshot.SavedTotal);
            Assert.True(host.Completion.IsCompletedSuccessfully);
            await Task.WhenAll(host.StopAsync(), host.StopAsync());
            Assert.True(notifications > 0); Assert.False(Directory.Exists(root));
            Assert.Equal((byte)1, password[0]); // The host owns its copy; it must not mutate caller memory.
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    [Fact]
    public async Task ConcurrentShutdownBeforeLaunchIsPermanentAndDoesNotTouchDisk()
    {
        var root = Path.Combine(Path.GetTempPath(), "ObserverWorkerShutdown", Guid.NewGuid().ToString("N"));
        var host = CreateHost(root);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(host.ShutdownAsync)));
        Assert.True(host.IsShutdownRequested);
        byte[] password = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        try
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => host.StartAsync(password));
            await host.DisposeAsync(); await host.DisposeAsync();
            Assert.True(host.Completion.IsCompletedSuccessfully);
            Assert.False(Directory.Exists(root));
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    [Theory]
    [InlineData("VaultUnavailable", "VaultUnavailable")]
    [InlineData("DiskSpaceLow", "DiskSpaceLow")]
    [InlineData("UnexpectedStop", "UnexpectedStop")]
    [InlineData("WorkerDisconnected", "WorkerDisconnected")]
    [InlineData("NoWorkerStatus", "NoWorkerStatus")]
    [InlineData("private diagnostic contents", "WorkerFailed")]
    [InlineData("", "WorkerFailed")]
    public void UnknownErrorTextNeverCrossesTheStatusBoundary(string input, string expected) =>
        Assert.Equal(expected, WalletGenerationProtocol.SafeErrorCode(input));

    [Fact]
    public async Task MissingWorkerHasADurableDiagnosticWithoutTheSecretOrPath()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var records = new List<WalletWorkerExit>();
        await using var host = new WalletGenerationProcess(Path.Combine(root, "missing"),
            Path.Combine(root, "vault.db"), Path.Combine(root, "catalog.db"), Path.Combine(root, "monitor.db"),
            recordExit: records.Add);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartWithoutPasswordAsync());
        Assert.Equal(new WalletWorkerExit(0, 0, "", "WorkerUnavailable", "", null, null, false), Assert.Single(records));
        Assert.Equal("", WalletGenerationProtocol.SafeCause("unexpected private input"));
    }

    private static WalletGenerationProcess CreateHost(string root) => new(Path.Combine(root, "missing-worker"),
        Path.Combine(root, "vault.db"), Path.Combine(root, "catalog.db"), Path.Combine(root, "observer.db"));
}
