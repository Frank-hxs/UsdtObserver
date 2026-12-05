using System.Text.Json.Serialization;

namespace Observer.Core;

public enum MySqlCredentialMode { Provided, ReuseStored, Empty }
public enum MySqlTargetStatus { ManagedReady, Empty, Missing, PermissionDenied, Rejected, Unreachable }

/// <summary>The caller owns NewPasswordUtf8 and clears it after the operation. It is never serialized.</summary>
public sealed class MySqlConnectionRequest(MySqlStorageOptions options, byte[]? newPasswordUtf8 = null, bool explicitEmptyPassword = false)
{
    public MySqlStorageOptions Options { get; } = options;
    [JsonIgnore] public byte[]? NewPasswordUtf8 { get; } = newPasswordUtf8;
    public bool ExplicitEmptyPassword { get; } = explicitEmptyPassword;
    public override string ToString() => "MySQL connection request";
}

public sealed record MySqlTargetInspection(RelationalStoreRole Role, string Database, MySqlTargetStatus Status, string DetailCode);
public sealed record MySqlConnectionInspection(bool Connected, bool CanUse, IReadOnlyList<MySqlTargetInspection> Targets,
    string ErrorCode = "", string? ProfileSha256 = null);
public sealed record MySqlConfigurationSaveResult(bool Saved, string PendingProfilePath, MySqlConnectionInspection Inspection, string ErrorCode = "");
public sealed record MySqlPendingPromotionResult(bool Promoted, string? ActiveBackupPath, string ErrorCode = "", bool PendingRetained = false);
