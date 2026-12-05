using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.UiSmoke;

internal static partial class Program
{
    private static async Task VerifyShardedMySqlWalletAsync(ShellViewModel vm, MainWindow window, ObserverStore monitor,
        string sourceFile, WalletCheckReader reader)
    {
        var checks = new List<string>();
        var root = Path.GetDirectoryName(sourceFile)!;
        var resultPath = Path.Combine(root, "wallet-generation-verification.json");
        var previewPath = Path.Combine(root, "mysql-sharded-wallet-preview.png");
        var beforeSource = SHA256.HashData(await File.ReadAllBytesAsync(sourceFile));
        try
        {
            var generation = vm.WalletGeneration;
            var shards = new MySqlWalletShardSet(generation.DatabasePath);
            var options = shards.Registration.Options;
            var match = Regex.Match(options.MonitorDatabase, "^(obs_ui_[0-9a-f]{8})_monitor$", RegexOptions.CultureInvariant);
            Check(match.Success && options.Server == "127.0.0.1" && options.Port == 3306
                && options.CatalogDatabase == match.Groups[1].Value + "_catalog"
                && options.VaultDatabase == match.Groups[1].Value + "_wallet" && options.WalletShardCount > 1,
                "sharded-ui-test-is-restricted-to-an-isolated-local-obs-ui-profile");
            var initial = await shards.SummaryAsync();
            Check(generation.PrivateKeysPlaintext && generation.CanStart && !generation.IsBusy
                && generation.ShardCount == shards.Shards.Count && generation.SavedTotal == initial.Count,
                "sharded-wallet-startup-shows-the-durable-aggregate-without-starting-generation");
            await Task.Delay(300);
            Check((await shards.SummaryAsync()).Count == initial.Count, "opening-the-wallet-panel-does-not-generate-wallets");
            Check(generation.StorageNotice.Contains("明文", StringComparison.Ordinal)
                && generation.GenerationSettings.Contains($"每批 {options.WalletGenerationBatchSize} 个", StringComparison.Ordinal)
                && generation.GenerationSettings.Contains($"最多 {Math.Min(options.WalletShardCount, options.WalletWriteConcurrency)} 个分片", StringComparison.Ordinal)
                && shards.Shards.All(shard => generation.DatabaseLocation.Contains(MySqlWalletLayout.GetVaultDatabase(options, shard.Index), StringComparison.Ordinal)),
                "wallet-panel-shows-all-shards-plaintext-storage-batch-and-write-concurrency");
            Check(vm.WalletCatalog.ShardCount == shards.Shards.Count && shards.Shards.All(shard =>
                vm.WalletCatalog.DatabaseLocation.Contains(MySqlWalletLayout.GetCatalogDatabase(options, shard.Index), StringComparison.Ordinal)),
                "catalog-panel-shows-every-public-address-shard");

            vm.SelectedTab = ShellTabs.WalletGeneration; window.UpdateLayout();
            var panel = FindChild<WalletGenerationPanel>(window) ?? throw new ShardedWalletCheckException("wallet-panel-is-visible");
            var start = (Button)panel.FindName("StartGenerationButton");
            var stop = (Button)panel.FindName("StopGenerationButton");
            var backupButton = (Button)panel.FindName("BackupVaultButton");
            Check(ReferenceEquals(start.Command, generation.StartCommand) && ReferenceEquals(stop.Command, generation.StopCommand)
                && ReferenceEquals(backupButton.Command, generation.BackupCommand) && Equals(backupButton.Content, "备份全部分片"),
                "visible-buttons-bind-start-stop-and-all-shard-backup-actions");
            vm.StartCommand.Execute(null);
            await WaitWalletAsync(() => !vm.TaskBusy && vm.RunState == "自动运行中" && monitor.Position("fixture").Height >= 101);
            start.Command.Execute(null);
            await WaitWalletAsync(() => generation.SavedTotal > initial.Count && generation.HasAddress);
            await WaitForShardDataAsync(shards);
            window.UpdateLayout();
            Check(!Application.Current.Windows.OfType<WalletPasswordWindow>().Any() && generation.IsBusy
                && stop.IsEnabled && !start.IsEnabled && !backupButton.IsEnabled,
                "generation-runs-without-a-password-dialog-and-disables-backup-until-stopped");
            var perShard = await ReadShardCountsAsync(shards);
            Check(perShard.All(count => count > 0), "each-physical-wallet-shard-receives-generated-wallets");
            var publicPages = await Task.WhenAll(shards.Shards.Select(shard => shard.Catalog.ReadPageAsync(pageSize: 4)));
            Check(publicPages.All(page => page.Rows.Count > 0), "public-catalog-shards-remain-readable-during-generation");
            var catalogPanel = FindChild<OwnWalletCatalogPanel>(window) ?? throw new ShardedWalletCheckException("catalog-panel-is-visible");
            await VerifyGeneratedAddressLookupAsync(catalogPanel, publicPages[^1].Rows[0].Address);
            checks.Add("exact-search-shows-only-the-selected-generated-wallet-key-and-clears-it-on-edit");
            var previousHeight = monitor.Position("fixture").Height;
            reader.Head = previousHeight + 25;
            await WaitWalletAsync(() => monitor.Position("fixture").Height > previousHeight);
            Check(vm.RunState == "自动运行中" && monitor.AutoStart,
                "mock-monitor-continues-committing-blocks-during-concurrent-shard-writes");

            stop.Command.Execute(null);
            await WaitWalletAsync(() => !generation.IsBusy && generation.CanStart);
            var saved = (await shards.SummaryAsync()).Count;
            window.UpdateLayout();
            Check(generation.SavedTotal == saved && backupButton.IsEnabled && !stop.IsEnabled,
                "stop-button-waits-for-the-worker-and-displays-the-durable-total-across-all-shards");
            await Task.Delay(600);
            Check((await shards.SummaryAsync()).Count == saved, "stopped-shards-have-no-late-or-orphan-writes");
            previousHeight = monitor.Position("fixture").Height;
            reader.Head = previousHeight + 25;
            await WaitWalletAsync(() => monitor.Position("fixture").Height > previousHeight);
            Check(vm.RunState == "自动运行中" && monitor.AutoStart, "stopping-wallet-generation-does-not-stop-monitoring");

            var backup = Path.Combine(root, "all-wallet-shards.wallet.zip");
            await generation.BackupToAsync(backup).WaitAsync(TimeSpan.FromSeconds(45));
            using (var archive = ZipFile.OpenRead(backup))
            {
                var manifestEntry = archive.GetEntry("manifest.json") ?? throw new ShardedWalletCheckException("backup-manifest-is-present");
                await using var manifestStream = manifestEntry.Open();
                using var manifest = await JsonDocument.ParseAsync(manifestStream);
                var content = manifest.RootElement;
                Check(content.GetProperty("Format").GetString() == "UsdtObserver.WalletShards"
                    && content.GetProperty("ShardCount").GetInt32() == shards.Shards.Count
                    && content.GetProperty("SavedCount").GetInt64() == saved
                    && content.GetProperty("PrivateKeysPlaintext").GetBoolean(),
                    "zip-manifest-identifies-plaintext-all-shard-backup-and-exact-durable-count");
                var members = content.GetProperty("Shards").EnumerateArray().ToArray();
                Check(members.Length == shards.Shards.Count && archive.Entries.Count == shards.Shards.Count * 2 + 1
                    && members.Select(member => member.GetProperty("Index").GetInt32()).Order().SequenceEqual(Enumerable.Range(0, shards.Shards.Count)),
                    "backup-includes-shard-zero-every-other-shard-and-their-public-catalogs");
                long exportedCount = 0;
                foreach (var member in members)
                {
                    var index = member.GetProperty("Index").GetInt32();
                    var relative = "shard-" + index.ToString("D2", CultureInfo.InvariantCulture);
                    foreach (var role in new[] { "Wallet", "Catalog" })
                    {
                        var entry = archive.GetEntry(relative + "/" + role.ToLowerInvariant() + ".db")
                            ?? throw new ShardedWalletCheckException("all-declared-shard-files-are-in-the-zip");
                        var inspectionPath = Path.Combine(root, "inspect-" + index.ToString(CultureInfo.InvariantCulture) + "-" + role + ".db");
                        await using (var input = entry.Open())
                        await using (var output = new FileStream(inspectionPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            await input.CopyToAsync(output);
                        await using (var input = File.OpenRead(inspectionPath))
                            Check(Convert.ToHexString(await SHA256.HashDataAsync(input)) == member.GetProperty(role + "Sha256").GetString(),
                                "backup-" + relative + "-" + role.ToLowerInvariant() + "-digest-matches-manifest");
                        // Inspect only counts, never fetch or print a private key.
                        using var snapshot = new SqliteConnection(new SqliteConnectionStringBuilder
                            { DataSource = inspectionPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                        snapshot.Open();
                        using var query = snapshot.CreateCommand();
                        query.CommandText = role == "Wallet" ? "SELECT COUNT(*) FROM PlainWallets" : "SELECT COUNT(*) FROM OwnWallets";
                        var count = Convert.ToInt64(query.ExecuteScalar(), CultureInfo.InvariantCulture);
                        Check(role == "Wallet" ? count == member.GetProperty("SavedCount").GetInt64() : count <= member.GetProperty("SavedCount").GetInt64(),
                            "backup-" + relative + "-" + role.ToLowerInvariant() + "-count-is-consistent");
                        if (role == "Wallet") exportedCount += count;
                    }
                }
                Check(exportedCount == saved, "all-shard-zip-preserves-the-complete-durable-wallet-count");
            }
            Check((await shards.SummaryAsync()).Count == saved && generation.SavedTotal == saved && generation.CanStart,
                "backup-completes-without-mutating-wallets-or-blocking-restart");

            start.Command.Execute(null);
            await WaitWalletAsync(() => generation.SavedTotal > saved);
            await generation.StopAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Check((await shards.SummaryAsync()).Count == generation.SavedTotal && generation.SavedTotal > saved,
                "restart-appends-to-the-same-shards-without-resetting-total");
            await vm.WalletCatalog.CheckAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Check(!vm.WalletCatalog.IsBusy && vm.WalletCatalog.Summary.Contains($"{shards.Shards.Count} 个目录分片", StringComparison.Ordinal),
                "public-catalog-check-reports-the-aggregate-for-every-shard");
            Check(shards.Shards.All(shard => !File.Exists(shard.Wallet.DatabasePath) && !File.Exists(shard.Catalog.DatabasePath)),
                "mysql-generation-creates-no-local-wallet-or-catalog-sqlite-files");
            var afterSource = SHA256.HashData(await File.ReadAllBytesAsync(sourceFile));
            Check(CryptographicOperations.FixedTimeEquals(beforeSource, afterSource),
                "original-monitoring-sqlite-fixture-is-not-modified-by-mysql-runtime");
            panel.BringIntoView(); window.UpdateLayout();
            var bitmap = RenderCatalogCard(panel, vm, Math.Max(400, (int)Math.Ceiling(panel.ActualWidth)));
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var image = File.Create(previewPath)) encoder.Save(image);
            Check(CatalogPreviewHasContent(bitmap), "all-shard-wallet-panel-renders-visible-controls-and-status");
            var beforeClosing = generation.SavedTotal;
            await generation.StartWithoutPasswordAsync();
            await WaitWalletAsync(() => generation.SavedTotal > beforeClosing);
            await vm.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(25));
            var final = (await shards.SummaryAsync()).Count;
            await Task.Delay(600);
            Check(!generation.IsBusy && !generation.CanStart && (await shards.SummaryAsync()).Count == final,
                "app-close-joins-the-sharded-worker-and-leaves-no-orphan-writes");
            monitor.ValidateIntegrity();
            WriteResult(true, null);
        }
        catch (Exception exception)
        {
            Environment.ExitCode = 2;
            // Provider errors may contain connection details. Only our own fixed assertion names are exported.
            WriteResult(false, exception is ShardedWalletCheckException ? exception.Message : exception.GetType().Name);
        }
        finally
        {
            try { await vm.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(25)); } catch (Exception) { }
            window.Close();
        }

        void Check(bool result, string name)
        { if (!result) throw new ShardedWalletCheckException(name); checks.Add(name); }
        void WriteResult(bool passed, string? error) => File.WriteAllText(resultPath,
            JsonSerializer.Serialize(new { Passed = passed, Checks = checks, Preview = previewPath, Error = error }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task<long[]> ReadShardCountsAsync(MySqlWalletShardSet shards)
    {
        var counts = new long[shards.Shards.Count];
        await Parallel.ForEachAsync(shards.Shards, new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (shard, token) =>
            counts[shard.Index] = await shard.Wallet.HasDataAsync(token) ? (await shard.Wallet.SummaryAsync(token)).Count : 0);
        return counts;
    }

    private static async Task WaitForShardDataAsync(MySqlWalletShardSet shards)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var wallets = await ReadShardCountsAsync(shards);
            var catalogs = new long[shards.Shards.Count];
            await Parallel.ForEachAsync(shards.Shards, new ParallelOptions { MaxDegreeOfParallelism = 2 }, async (shard, token) =>
                catalogs[shard.Index] = (await shard.Catalog.SummaryAsync(token)).Count);
            if (wallets.All(count => count > 0) && catalogs.All(count => count > 0)) return;
            if (DateTime.UtcNow >= deadline) throw new ShardedWalletCheckException("all-shards-receive-wallets-and-catalog-rows-before-deadline");
            await Task.Delay(100);
        }
    }

    private sealed class ShardedWalletCheckException(string assertion) : Exception(assertion) { }
}
