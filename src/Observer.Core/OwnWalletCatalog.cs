namespace Observer.Core;

/// <summary>Public wallet metadata supplied by the user. KeyReference is an opaque identifier, never a key or proof of custody.</summary>
public sealed record OwnWalletRegistration(Chain Chain, string Address, string WalletId, string KeyReference);

public sealed record OwnWalletCatalogEntry(long Id, Chain Chain, string Address, string WalletId, string KeyReference, long RegisteredUtc);

/// <summary>Ascending registration order. Pass NextCursor as afterId to read the next bounded page.</summary>
public sealed record OwnWalletCatalogPage(IReadOnlyList<OwnWalletCatalogEntry> Rows, long? NextCursor);

/// <summary>CatalogId identifies a catalog generation and remains stable across registration and reopening.</summary>
public sealed record OwnWalletCatalogSummary(long Count, long LastRegisteredUtc, int SchemaVersion, string CatalogId);

/// <summary>Database health only; does not validate wallet ownership or the referenced key.</summary>
public sealed record OwnWalletCatalogHealth(bool IsHealthy, string Detail, long CheckedUtc);
