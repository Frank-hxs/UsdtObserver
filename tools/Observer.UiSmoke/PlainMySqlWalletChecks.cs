using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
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
    private static async Task VerifyPlainMySqlWalletAsync(ShellViewModel vm, MainWindow window, ObserverStore monitor,
        string sourceFile, WalletCheckReader reader)
    {
        var checks = new List<string>(); var root = Path.GetDirectoryName(sourceFile)!;
        var resultPath = Path.Combine(root, "wallet-generation-verification.json");
        var previewPath = Path.Combine(root, "mysql-plain-wallet-preview.png");
        var beforeSource = SHA256.HashData(await File.ReadAllBytesAsync(sourceFile));
        try
        {
            var generation = vm.WalletGeneration;
            var vault = new MySqlPlainWalletStore(generation.DatabasePath);
            var catalog = new OwnWalletCatalogStore(vm.WalletCatalog.DatabasePath, sourceFile);
            Check(generation.PrivateKeysPlaintext && generation.CanStart && !generation.HasVault,
                "mysql-plaintext-mode-is-explicit-and-does-not-create-wallets-on-startup");
            Check(generation.StorageNotice.Contains("明文", StringComparison.Ordinal) && generation.DatabaseLocation.StartsWith("MySQL", StringComparison.Ordinal),
                "wallet-panel-discloses-plaintext-storage-and-mysql-location");
            vm.SelectedTab = ShellTabs.WalletGeneration; window.UpdateLayout();
            var panel = FindChild<WalletGenerationPanel>(window) ?? throw new InvalidDataException("Missing wallet panel.");
            vm.StartCommand.Execute(null);
            await WaitWalletAsync(() => !vm.TaskBusy && vm.RunState == "自动运行中" && monitor.Position("fixture").Height >= 101);
            var start = CatalogDescendants<Button>(panel).Single(button => ReferenceEquals(button.Command, generation.StartCommand));
            start.Command.Execute(null);
            await WaitWalletAsync(() => generation.SavedTotal >= 16 && generation.HasAddress);
            Check(!Application.Current.Windows.OfType<WalletPasswordWindow>().Any(), "plaintext-generation-does-not-open-wallet-password-dialog");
            Check(generation.IsBusy && generation.CanStop && !generation.CanStart, "mysql-worker-generates-in-independent-child-process");
            var sample = (await vault.ReadPageAsync(pageSize: 1)).Rows.Single();
            var key = Convert.FromHexString(await vault.ReadPrivateKeyHexAsync(sample.KeyId));
            try { Check(TronWalletGenerator.DeriveAddress(key) == sample.Address, "mysql-stores-the-actual-private-key-in-readable-hex"); }
            finally { CryptographicOperations.ZeroMemory(key); }
            reader.Head = 125;
            await WaitWalletAsync(() => monitor.Position("fixture").Height >= 105);
            Check(vm.RunState == "自动运行中" && monitor.AutoStart, "mysql-monitor-continues-block-commits-while-wallets-are-generated");
            var reads = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ => (await catalog.ReadPageAsync(pageSize: 10)).Rows.Count));
            Check(reads.All(count => count > 0), "multiple-catalog-connections-read-while-generation-continues");
            await generation.StopAsync().WaitAsync(TimeSpan.FromSeconds(25));
            var saved = (await vault.SummaryAsync()).Count;
            Check(!generation.IsBusy && generation.CanBackup && generation.SavedTotal == saved, "mysql-stop-waits-for-child-and-reports-durable-count");
            await Task.Delay(600);
            Check((await vault.SummaryAsync()).Count == saved, "mysql-wallet-count-does-not-grow-after-stop");
            Check(vm.RunState == "自动运行中" && monitor.AutoStart, "stopping-mysql-wallets-leaves-monitoring-running");
            var backup = Path.Combine(root, "plain-wallet-backup.db");
            await generation.BackupToAsync(backup);
            using (var snapshot = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                snapshot.Open(); using var query = snapshot.CreateCommand(); query.CommandText = "PRAGMA application_id";
                Check(Convert.ToInt32(query.ExecuteScalar()) == 0x57504C4E, "backup-format-is-explicitly-plaintext-not-labelled-encrypted");
                query.CommandText = "SELECT Address,PrivateKeyHex FROM PlainWallets ORDER BY Id LIMIT 1";
                using var row = query.ExecuteReader(); Check(row.Read(), "plaintext-backup-contains-saved-wallet");
                var recovered = Convert.FromHexString(row.GetString(1));
                try { Check(TronWalletGenerator.DeriveAddress(recovered) == row.GetString(0), "plaintext-backup-preserves-usable-private-key-address-pair"); }
                finally { CryptographicOperations.ZeroMemory(recovered); }
            }
            await generation.StartWithoutPasswordAsync();
            await WaitWalletAsync(() => generation.SavedTotal > saved);
            await generation.StopAsync();
            Check((await vault.SummaryAsync()).Count == generation.SavedTotal, "plaintext-restart-appends-without-wallet-password");
            Check((await catalog.SummaryAsync()).Count <= generation.SavedTotal, "public-directory-never-publishes-a-wallet-without-saved-private-key");
            Check(!File.Exists(generation.DatabasePath) && !File.Exists(vm.WalletCatalog.DatabasePath), "wallet-and-catalog-use-mysql-without-creating-local-sqlite-databases");
            var afterSource = SHA256.HashData(await File.ReadAllBytesAsync(sourceFile));
            Check(CryptographicOperations.FixedTimeEquals(beforeSource, afterSource),
                "mysql-runtime-does-not-write-back-to-original-sqlite-file");
            panel.BringIntoView(); window.UpdateLayout();
            var bitmap = RenderCatalogCard(panel, vm, Math.Max(400, (int)Math.Ceiling(panel.ActualWidth)));
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var image = File.Create(previewPath)) encoder.Save(image);
            Check(CatalogPreviewHasContent(bitmap), "mysql-plaintext-panel-renders-visible-mode-and-status");
            await generation.StartWithoutPasswordAsync();
            await vm.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(25));
            var final = (await vault.SummaryAsync()).Count; await Task.Delay(500);
            Check(!generation.IsBusy && !generation.CanStart && (await vault.SummaryAsync()).Count == final, "app-close-stops-mysql-wallet-child-without-orphan-writes");
            monitor.ValidateIntegrity(); WriteResult(true, null);
        }
        catch (Exception exception)
        {
            Environment.ExitCode = 2;
            WriteResult(false, exception.GetType().Name + ": " + exception.Message);
        }
        finally
        {
            await vm.WalletGeneration.ShutdownAsync();
            window.Close();
        }
        void Check(bool result, string name)
        { if (!result) throw new InvalidDataException(name); checks.Add(name); }
        void WriteResult(bool passed, string? error) => File.WriteAllText(resultPath,
            JsonSerializer.Serialize(new { Passed = passed, Checks = checks, Preview = previewPath, Error = error }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
