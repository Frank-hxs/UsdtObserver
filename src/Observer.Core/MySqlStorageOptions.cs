namespace Observer.Core;

public enum RelationalStoreRole { Monitor, Catalog, Vault, PlainVault, WalletTopology, MainWallet, WalletHistory, DirectPayments, SuffixIndex }

/// <summary>Public connection settings. Database credentials are stored separately with Windows DPAPI.</summary>
public sealed record MySqlStorageOptions(string Server, uint Port, string UserId,
    string MonitorDatabase, string CatalogDatabase, string VaultDatabase, bool WalletPrivateKeysPlaintext = false,
    int WalletShardCount = 1, int WalletGenerationBatchSize = 64, int WalletWriteConcurrency = 2,
    int WalletBatchDelayMilliseconds = 500);
