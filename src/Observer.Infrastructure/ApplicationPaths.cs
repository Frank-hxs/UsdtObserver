using System.Text;

namespace Observer.Infrastructure;

/// <summary>Runtime files stay beside this installation's executable, independently of the working directory.</summary>
public sealed class ApplicationPaths
{
    public ApplicationPaths(string baseDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        BaseDirectory = Path.GetFullPath(baseDirectory);
    }

    public string BaseDirectory { get; }
    public string ConfigurationDirectory => Path.Combine(BaseDirectory, "config");
    public string MySqlConfigurationPath => Path.Combine(ConfigurationDirectory, "mysql-storage.json");
    public string DataDirectory => Path.Combine(BaseDirectory, "data");
    public string MonitoringDatabasePath => Path.Combine(DataDirectory, "observer.db");
    public string CatalogDatabasePath => Path.Combine(DataDirectory, "Wallets", "catalog.db");
    public string WalletDatabasePath => Path.Combine(DataDirectory, "Wallets", "wallet-vault.db");
    public string LogsDirectory => Path.Combine(BaseDirectory, "logs");
    public string DiagnosticLogPath => Path.Combine(LogsDirectory, "diagnostics.log");

    public void EnsureRuntimeDirectories()
    {
        Directory.CreateDirectory(ConfigurationDirectory);
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    /// <summary>Imports one legacy configuration set once; a local configuration always wins.</summary>
    public bool MigrateLegacyConfiguration(string legacyDirectory)
    {
        var marker = Path.Combine(ConfigurationDirectory, "legacy-import.json");
        if (HasLocalConfiguration(marker)) return false;
        var legacy = Path.GetFullPath(legacyDirectory);
        if (string.Equals(legacy.TrimEnd(Path.DirectorySeparatorChar), ConfigurationDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return false;
        var oldActive = Path.Combine(legacy, "mysql-storage.json");
        var oldPending = MySqlStorageConfiguration.PendingPathFor(oldActive);
        if (!File.Exists(oldActive) && !File.Exists(oldPending)) return false;

        using var destinationLease = MySqlStorageConfiguration.AcquireProfileLeaseAsync(MySqlConfigurationPath, CancellationToken.None).GetAwaiter().GetResult();
        if (HasLocalConfiguration(marker)) return false;
        // Old and new settings windows use these same short file leases.
        using var sourceLease = MySqlStorageConfiguration.AcquireProfileLeaseAsync(oldActive, CancellationToken.None).GetAwaiter().GetResult();
        var files = Directory.GetFiles(legacy, "mysql-storage.json.before-*.backup").Order(StringComparer.Ordinal).ToList();
        if (File.Exists(oldPending)) files.Add(oldPending);
        if (File.Exists(oldActive)) files.Add(oldActive);
        if (!files.Any(file => file == oldActive || file == oldPending)) return false;
        // Read the entire set before publication. No configuration is parsed, changed or registered here.
        var snapshots = files.Select(file => (Name: Path.GetFileName(file), Bytes: MySqlStorageConfiguration.ReadBytes(file))).ToArray();
        List<string> published = [];
        try
        {
            foreach (var snapshot in snapshots)
            {
                var target = Path.Combine(ConfigurationDirectory, snapshot.Name);
                if (!File.Exists(target)) { PublishNew(target, snapshot.Bytes); published.Add(target); }
            }
            PublishNew(marker, Encoding.UTF8.GetBytes("{\"Version\":1,\"ImportedLegacyConfiguration\":true}"));
            return true;
        }
        catch
        {
            // Leave an all-or-nothing set for a retry. Pre-existing destination files and all source files stay intact.
            foreach (var target in published.AsEnumerable().Reverse()) File.Delete(target);
            throw;
        }
    }

    private bool HasLocalConfiguration(string marker) => File.Exists(MySqlConfigurationPath)
        || File.Exists(MySqlStorageConfiguration.PendingPathFor(MySqlConfigurationPath)) || File.Exists(marker);

    private static void PublishNew(string path, byte[] bytes)
    {
        var temporary = path + ".importing-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            { stream.Write(bytes); stream.Flush(flushToDisk: true); }
            File.Move(temporary, path, overwrite: false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
