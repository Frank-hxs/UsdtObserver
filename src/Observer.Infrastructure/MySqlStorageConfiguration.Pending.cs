using System.Security.Cryptography;
using System.Text.Json;
using MySqlConnector;
using Observer.Core;

namespace Observer.Infrastructure;

public static partial class MySqlStorageConfiguration
{
    public static string PendingPathFor(string activeProfilePath)
    {
        var active = Path.GetFullPath(activeProfilePath);
        return Path.Combine(Path.GetDirectoryName(active)!, Path.GetFileNameWithoutExtension(active) + ".pending" + Path.GetExtension(active));
    }

    public static MySqlStorageOptions ReadOptions(string configurationPath)
    { var profile = Parse(ReadBytes(configurationPath)); Validate(profile.Options); return profile.Options; }

    public static Task<MySqlConnectionInspection> InspectProfileAsync(string profilePath, CancellationToken token = default) =>
        MySqlConnectionSetupService.InspectStoredProfileAsync(profilePath, token);

    public static Task<MySqlConfigurationSaveResult> SavePendingAsync(string activeProfilePath, MySqlConnectionRequest request, CancellationToken token = default) =>
        new MySqlConnectionSetupService(activeProfilePath).SavePendingAsync(request, token);

    public static async Task<MySqlPendingPromotionResult> PromotePendingAsync(string activeProfilePath, string expectedSha256, CancellationToken token = default)
    {
        var active = Path.GetFullPath(activeProfilePath); var pending = PendingPathFor(active);
        string? backup = null;
        try
        {
            using var lease = await AcquireProfileLeaseAsync(active, token).ConfigureAwait(false);
            var bytes = ReadBytes(pending);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expectedSha256, StringComparison.OrdinalIgnoreCase))
                return new(false, null, "CandidateChanged");
            var inspection = await MySqlConnectionSetupService.InspectBytesAsync(bytes, token).ConfigureAwait(false);
            if (!inspection.Connected || !inspection.CanUse) return new(false, null, inspection.ErrorCode.Length > 0 ? inspection.ErrorCode : "TargetsNotReady");
            token.ThrowIfCancellationRequested();
            if (File.Exists(active))
            {
                backup = active + ".before-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".backup";
                WriteAtomic(backup, ReadBytes(active), overwrite: false, token);
            }
            WriteAtomic(active, bytes, overwrite: true, token);
            // Publishing is the commit point. A cancellation or cleanup problem after it must not report failure.
            try { File.Delete(pending); return new(true, backup); }
            catch (IOException) { return new(true, backup, "PendingCleanupDeferred", PendingRetained: true); }
            catch (UnauthorizedAccessException) { return new(true, backup, "PendingCleanupDeferred", PendingRetained: true); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) { return new(false, backup, SafeConfigurationError(ex)); }
    }

    internal static byte[] ReadBytes(string path)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        if (!file.Exists) throw new FileNotFoundException("Database profile was not found.");
        if (file.Length is < 1 or > 65536) throw new InvalidDataException("Database profile is invalid.");
        return File.ReadAllBytes(file.FullName);
    }

    private static Profile Parse(byte[] bytes)
    {
        var profile = JsonSerializer.Deserialize<Profile>(bytes);
        return profile is { Version: 1 } ? profile : throw new InvalidDataException("Database profile version is unsupported.");
    }

    internal static OwnedMySqlCredentials DecodeCredentials(byte[] bytes)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var profile = Parse(bytes); Validate(profile.Options);
        var password = ProtectedData.Unprotect(Convert.FromBase64String(profile.ProtectedPassword), null, DataProtectionScope.CurrentUser);
        try
        {
            if (password.Length > 4096) throw new InvalidDataException("Database credential is invalid.");
            _ = StrictUtf8.GetCharCount(password);
            return new(profile.Options, password);
        }
        catch { CryptographicOperations.ZeroMemory(password); throw; }
    }

    internal static OwnedMySqlCredentials CaptureCredentials(MySqlConnectionRequest request, string activePath)
    {
        ArgumentNullException.ThrowIfNull(request); Validate(request.Options);
        if (request.ExplicitEmptyPassword)
        {
            if (request.NewPasswordUtf8 is { Length: > 0 }) throw new ArgumentException("Conflicting credential choices.");
            return new(request.Options, []);
        }
        if (request.NewPasswordUtf8 is { Length: > 0 } provided)
        {
            if (provided.Length > 4096) throw new ArgumentException("Database credential is too long.");
            _ = StrictUtf8.GetCharCount(provided);
            return new(request.Options, provided.ToArray());
        }
        var pending = PendingPathFor(activePath);
        if (File.Exists(pending))
        {
            byte[]? candidateBytes = null;
            try
            {
                candidateBytes = ReadBytes(pending);
                var candidateProfile = Parse(candidateBytes); Validate(candidateProfile.Options);
            }
            catch (Exception ex) when (File.Exists(activePath) && ex is JsonException or InvalidDataException or ArgumentException or IOException)
            { candidateBytes = null; }
            if (candidateBytes != null)
            {
                // Valid public pending settings choose the pending credential. A broken DPAPI blob needs a new password.
                using var candidate = DecodeCredentials(candidateBytes);
                return new(request.Options, candidate.Password.ToArray());
            }
        }
        using var previous = DecodeCredentials(ReadBytes(activePath));
        return new(request.Options, previous.Password.ToArray());
    }

    internal static MySqlConnection CreateInspectionConnection(MySqlStorageOptions options, byte[] password, string database = "")
    {
        var target = Target(options, RelationalStoreRole.Monitor, database, StrictUtf8.GetString(password));
        var builder = new MySqlConnectionStringBuilder(target.ConnectionString)
        { Pooling = false, ConnectionTimeout = 8, DefaultCommandTimeout = 10 };
        return new(builder.ConnectionString);
    }

    internal static void SavePendingBytes(string pending, MySqlStorageOptions options, byte[] password, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var encrypted = ProtectedData.Protect(password, null, DataProtectionScope.CurrentUser);
        WriteAtomic(pending, JsonSerializer.SerializeToUtf8Bytes(new Profile(1, options, Convert.ToBase64String(encrypted))), overwrite: true, token);
    }

    internal static async Task<FileStream> AcquireProfileLeaseAsync(string active, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(active)!);
        var path = active + ".settings.lock";
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) when (started.Elapsed < TimeSpan.FromSeconds(10)) { await Task.Delay(50, token).ConfigureAwait(false); }
        }
    }

    private static void WriteAtomic(string path, byte[] bytes, bool overwrite, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".writing-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { file.Write(bytes); file.Flush(flushToDisk: true); }
            token.ThrowIfCancellationRequested(); File.Move(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static string SafeConfigurationError(Exception error) => error switch
    {
        FileNotFoundException => "StoredCredentialMissing",
        ArgumentException => "InvalidSettings",
        CryptographicException or JsonException or InvalidDataException or FormatException => "ProfileInvalid",
        UnauthorizedAccessException => "ProfileAccessDenied",
        IOException => "ProfileIoFailed",
        _ => "ConfigurationFailed"
    };
}

internal sealed class OwnedMySqlCredentials(MySqlStorageOptions options, byte[] password) : IDisposable
{
    public MySqlStorageOptions Options { get; } = options;
    internal byte[] Password { get; } = password;
    public void Dispose() => CryptographicOperations.ZeroMemory(Password);
    public override string ToString() => "Protected MySQL credentials";
}
