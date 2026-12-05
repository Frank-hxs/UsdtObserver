using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>Public runtime layout. Credentials remain exclusively in StorageRegistry's provider targets.</summary>
public sealed record WalletShardRegistration(MySqlStorageOptions Options, string MonitoringDatabasePath,
    string CatalogPath, string VaultPath);

public static class WalletShardRegistry
{
    private static readonly ConcurrentDictionary<string, WalletShardRegistration> Vaults = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, WalletShardRegistration> Catalogs = new(StringComparer.OrdinalIgnoreCase);

    public static void Register(MySqlStorageOptions options, string monitoringDatabasePath, string catalogPath, string vaultPath)
    {
        ArgumentNullException.ThrowIfNull(options);
        var registration = new WalletShardRegistration(options, Path.GetFullPath(monitoringDatabasePath),
            Path.GetFullPath(catalogPath), Path.GetFullPath(vaultPath));
        if (Vaults.TryGetValue(registration.VaultPath, out var previous))
            Catalogs.TryRemove(new KeyValuePair<string, WalletShardRegistration>(previous.CatalogPath, previous));
        Vaults[registration.VaultPath] = registration;
        Catalogs[registration.CatalogPath] = registration;
    }

    public static bool TryGetByVault(string path, [NotNullWhen(true)] out WalletShardRegistration? registration) =>
        Vaults.TryGetValue(Path.GetFullPath(path), out registration);

    public static bool TryGetByCatalog(string path, [NotNullWhen(true)] out WalletShardRegistration? registration) =>
        Catalogs.TryGetValue(Path.GetFullPath(path), out registration);

    internal static bool TryGetByWalletMember(string path, [NotNullWhen(true)] out WalletShardRegistration? registration)
    {
        var normalized = Path.GetFullPath(path);
        if (Vaults.TryGetValue(normalized, out registration)) return true;
        foreach (var candidate in Vaults.Values)
            for (var index = 1; index < candidate.Options.WalletShardCount; index++)
                if (string.Equals(normalized, MySqlWalletLayout.GetLogicalPath(candidate.VaultPath, index), StringComparison.OrdinalIgnoreCase))
                { registration = candidate; return true; }
        registration = null; return false;
    }

    public static bool Remove(string vaultPath)
    {
        if (!Vaults.TryRemove(Path.GetFullPath(vaultPath), out var registration)) return false;
        Catalogs.TryRemove(new KeyValuePair<string, WalletShardRegistration>(registration.CatalogPath, registration));
        return true;
    }

    public static void Clear() { Vaults.Clear(); Catalogs.Clear(); }
}
