using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Observer.Core;

public enum WalletGenerationState { Idle, Starting, Running, Stopping, Stopped, Completed, Faulted }

public sealed record WalletGenerationSnapshot(WalletGenerationState State, long SavedTotal = 0,
    string LastAddress = "", string Message = "", string Error = "", long OperationId = 0, bool CountVerified = true);

public sealed record WalletGenerationConfiguration(string VaultPath, string CatalogPath, string MonitoringDatabasePath,
    string? MySqlConfigurationPath = null);
public sealed record WalletGenerationMessage(string Kind, long SavedTotal = 0, string LastAddress = "", string Code = "", bool CountVerified = true)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Cause { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MySqlNumber { get; init; }
}

/// <summary>Framing for a local authenticated pipe. Passwords use the raw frame methods, never JSON.</summary>
public static class WalletGenerationProtocol
{
    public const int MaximumPasswordBytes = 4096;
    public const int BatchSize = 16;
    public const int BatchDelayMilliseconds = 500;
    public const long DiskReserveBytes = 2L * 1024 * 1024 * 1024;
    private const int MaximumPublicMessageBytes = 32768;

    public static Task WritePasswordAsync(Stream stream, ReadOnlyMemory<byte> passwordUtf8, CancellationToken token = default)
    {
        if (passwordUtf8.Length is < 1 or > MaximumPasswordBytes) throw new ArgumentOutOfRangeException(nameof(passwordUtf8));
        return WriteFrameAsync(stream, passwordUtf8, token);
    }

    /// <summary>The caller owns the returned buffer and must zero it after unlocking the vault.</summary>
    public static Task<byte[]> ReadPasswordAsync(Stream stream, CancellationToken token = default) => ReadFrameAsync(stream, MaximumPasswordBytes, token);

    public static async Task WritePublicAsync<T>(Stream stream, T message, CancellationToken token = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length > MaximumPublicMessageBytes) throw new InvalidDataException("Public message is too large.");
        await WriteFrameAsync(stream, payload, token).ConfigureAwait(false);
    }

    public static async Task<T> ReadPublicAsync<T>(Stream stream, CancellationToken token = default)
    {
        var payload = await ReadFrameAsync(stream, MaximumPublicMessageBytes, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload) ?? throw new InvalidDataException("Invalid public message.");
    }

    public static string SafeErrorCode(string code) => code switch
    {
        "WorkerUnavailable" or "StartupFailed" or "ProtocolError" or "ParentDisconnected" or
        "VaultUnavailable" or "CatalogUnavailable" or "MySqlConfigurationUnavailable" or "DiskSpaceLow" or "AlreadyRunning" or
        "MainWalletPermissionDenied" or "MainWalletUnavailable" or "MainWalletConflict" or
        "WorkerFailed" or "StopTimedOut" or "TerminationFailed" or "NoWorkerStatus" or
        "WorkerDisconnected" or "UnexpectedStop" => code,
        _ => "WorkerFailed"
    };

    public static string SafeCause(string? cause) => cause switch
    {
        "MySql" or "Timeout" or "Canceled" or "OutOfMemory" or "IO" or "Other" => cause,
        _ => ""
    };

    private static async Task WriteFrameAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        var prefix = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, payload.Length);
        await stream.WriteAsync(prefix, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadFrameAsync(Stream stream, int maximumBytes, CancellationToken token)
    {
        var prefix = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length < 1 || length > maximumBytes) throw new InvalidDataException("Invalid frame length.");
        var payload = new byte[length];
        try { await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false); return payload; }
        catch { CryptographicOperations.ZeroMemory(payload); throw; }
    }
}
