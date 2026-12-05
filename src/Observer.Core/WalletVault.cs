namespace Observer.Core;

/// <summary>Temporary signing material owned by the caller, which must clear PrivateKey after saving.</summary>
public sealed record WalletVaultKey(string Address, byte[] PrivateKey);

public sealed record WalletVaultEntry(long Id, Chain Chain, string Address, long CreatedUtc, string SessionId);
public sealed record WalletVaultSummary(string VaultId, long Count, long LastCreatedUtc, int SchemaVersion);
public sealed record WalletVaultPage(IReadOnlyList<WalletVaultEntry> Rows, long? NextCursor);
