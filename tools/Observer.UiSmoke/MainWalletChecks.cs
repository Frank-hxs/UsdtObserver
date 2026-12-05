using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.UiSmoke;

internal static partial class Program
{
    private static async Task VerifyMainWalletAsync(ShellViewModel vm, MainWindow window, ObserverStore monitor,
        string sourceFile, WalletCheckReader reader)
    {
        var checks = new List<string>();
        var directory = Path.GetDirectoryName(sourceFile)!;
        var resultPath = Path.Combine(directory, "main-wallet-verification.json");
        var previewPath = Path.Combine(directory, "main-wallet-preview.png");
        using var imported = TronWalletGenerator.Generate();
        using var blocked = TronWalletGenerator.Generate();
        MainWalletImportWindow? dialog = null;
        try
        {
            if (!WalletShardRegistry.TryGetByVault(vm.WalletGeneration.DatabasePath, out var registration) ||
                !System.Text.RegularExpressions.Regex.IsMatch(registration.Options.MonitorDatabase, "^obs_ui_[0-9a-f]{8}_monitor$"))
                throw new InvalidOperationException("Main-wallet checks require an isolated MySQL fixture.");
            var main = vm.MainWallets;
            var shards = new MySqlWalletShardSet(vm.WalletGeneration.DatabasePath);
            Check(main.CanImport && main.Rows.Count == 0 && !main.CanBackup, "startup-allows-main-wallet-import-without-creating-wallet-records");
            Check(main.DatabaseLocation.StartsWith("MySQL", StringComparison.Ordinal), "main-wallet-location-shows-dedicated-mysql-database");
            vm.SelectedTab = ShellTabs.MainWallets; window.UpdateLayout();
            var panel = FindChild<MainWalletPanel>(window) ?? throw new InvalidDataException("Missing main-wallet panel.");
            Check(ReferenceEquals(panel.DataContext, main), "main-wallet-panel-binds-to-independent-model");
            Check(((Button)panel.FindName("ImportMainWalletButton")).IsEnabled, "main-wallet-import-button-is-enabled");
            var table = (DataGrid)panel.FindName("MainWalletList");
            Check(table.Columns.Count == 4 && table.Columns.All(column => column is DataGridTextColumn), "main-wallet-list-has-only-public-display-columns");
            Check(!typeof(MainWalletRow).GetProperties().Any(property => property.Name.Contains("PrivateKey", StringComparison.Ordinal)),
                "main-wallet-list-model-does-not-carry-private-keys");
            Check(!MainWalletViewModel.DescribeFailure(new InvalidOperationException("sensitive-fixture-sentinel")).Contains("sensitive-fixture-sentinel", StringComparison.Ordinal),
                "main-wallet-error-display-discards-raw-exception-messages");
            var unconfigured = new MainWalletViewModel(Path.Combine(directory, "unconfigured-main-wallet.db"));
            try
            {
                await unconfigured.InitializeStorageAsync();
                Check(!unconfigured.CanImport && unconfigured.Rows.Count == 0, "unconfigured-main-wallet-panel-does-not-create-local-storage");
            }
            finally { await unconfigured.ShutdownAsync(); }
            var generatedBefore = await CountGeneratedAsync(shards);
            vm.StartCommand.Execute(null);
            await WaitWalletAsync(() => !vm.TaskBusy && vm.RunState == "自动运行中" && monitor.Position("fixture").Height >= 101);
            var monitorBefore = monitor.Position("fixture").Height;

            dialog = new MainWalletImportWindow(main) { Owner = window, ShowActivated = false, ShowInTaskbar = false };
            dialog.Show();
            var input = (PasswordBox)dialog.FindName("MainWalletKeyInput");
            var save = (Button)dialog.FindName("SaveMainWalletButton");
            var label = (TextBox)dialog.FindName("MainWalletLabelInput");
            input.Password = "1234";
            Check(dialog.PreviewAddress.Length == 0 && !save.IsEnabled, "import-dialog-rejects-short-private-key");
            input.Password = new string('0', 64);
            Check(dialog.PreviewAddress.Length == 0 && !save.IsEnabled, "import-dialog-rejects-zero-private-key");
            input.Password = new string('f', 64);
            Check(dialog.PreviewAddress.Length == 0 && !save.IsEnabled, "import-dialog-rejects-out-of-range-private-key");
            input.Password = new string('g', 64);
            Check(dialog.PreviewAddress.Length == 0 && !save.IsEnabled, "import-dialog-rejects-non-hex-private-key");
            // Fixture keys only: this test string never belongs to a user wallet and is never logged.
            input.Password = " 0x" + Convert.ToHexString(imported.PrivateKey) + " ";
            Check(dialog.PreviewAddress == imported.Address && save.IsEnabled, "import-dialog-derives-address-from-uppercase-hex-prefix-and-whitespace");
            input.Password = Convert.ToHexString(imported.PrivateKey).ToLowerInvariant();
            Check(dialog.PreviewAddress == imported.Address, "import-dialog-accepts-lowercase-hex-private-key");
            label.Text = "离线验收主钱包";
            var accepted = await dialog.SaveAsync();
            Check(accepted && dialog.ImportSucceeded && !dialog.IsVisible, "import-dialog-saves-and-closes-after-success");
            using (var cleared = input.SecurePassword) Check(cleared.Length == 0, "import-dialog-clears-private-key-after-save");
            Check(main.Rows.Count == 1 && main.Rows[0].Address == imported.Address && main.Rows[0].KeyStatus == "私钥已保存",
                "main-wallet-list-shows-imported-public-address-and-key-status");
            Check(main.LastImportedAddress == imported.Address && main.HasImportedAddress && main.CanBackup,
                "recent-main-wallet-address-remains-visible-and-backup-is-enabled");
            Check(await CountGeneratedAsync(shards) == generatedBefore, "main-wallet-import-leaves-generated-wallets-and-catalog-counts-unchanged");
            Check(!await main.ImportPrivateKeyAsync("重复验收", imported.PrivateKey) && main.Status.Contains("已经导入", StringComparison.Ordinal),
                "duplicate-main-wallet-import-has-clear-safe-message");
            Check(main.Rows.Count == 1 && !main.IsBusy && main.CanImport, "duplicate-import-does-not-stall-main-wallet-panel");
            await main.RefreshAsync();
            Check(main.Rows.Count == 1 && main.Rows[0].Address == imported.Address, "refresh-loads-durable-main-wallet-record");
            var reopened = new MainWalletViewModel(vm.WalletGeneration.DatabasePath);
            try
            {
                await reopened.InitializeStorageAsync();
                Check(reopened.Rows.Count == 1 && reopened.Rows[0].Address == imported.Address, "new-main-wallet-model-restores-imported-wallet-from-mysql");
            }
            finally { await reopened.ShutdownAsync(); }
            reader.Head = 135;
            await WaitWalletAsync(() => monitor.Position("fixture").Height > monitorBefore);
            Check(vm.RunState == "自动运行中" && monitor.AutoStart, "monitor-continues-reading-and-committing-during-main-wallet-import");
            await vm.WalletGeneration.StartWithoutPasswordAsync();
            await WaitWalletAsync(() => vm.WalletGeneration.SavedTotal >= 16 && vm.WalletGeneration.HasAddress);
            Check(!await main.ImportPrivateKeyAsync("正在生成时导入", blocked.PrivateKey) && main.Status.Contains("先停止钱包生成", StringComparison.Ordinal),
                "live-generation-lock-rejects-main-wallet-import-with-actionable-message");
            Check(vm.RunState == "自动运行中" && monitor.AutoStart && vm.WalletGeneration.IsBusy,
                "rejected-import-keeps-monitor-and-generator-running");
            await vm.WalletGeneration.StopAsync();
            Check(!vm.WalletGeneration.IsBusy && vm.WalletGeneration.SavedTotal > 0, "generated-wallet-worker-remains-usable-after-main-wallet-import");
            foreach (var shard in shards.Shards)
            {
                Check(await shard.Catalog.FindAsync(Chain.Tron, imported.Address) == null, $"main-wallet-is-absent-from-generated-address-directory-{shard.Index:00}");
            }
            await main.RefreshAsync();
            Check(main.Rows.Count == 1, "generation-does-not-change-imported-main-wallets");
            var backupPath = Path.Combine(directory, "main-wallet-backup.db");
            await main.BackupToAsync(backupPath);
            Check(File.Exists(backupPath), "main-wallet-backup-is-exported-separately");
            using (var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                backup.Open(); using var query = backup.CreateCommand();
                query.CommandText = "SELECT Address,PrivateKeyHex FROM MainWallets ORDER BY Id LIMIT 1";
                using var row = query.ExecuteReader();
                Check(row.Read(), "main-wallet-backup-contains-imported-wallet");
                var recovered = Convert.FromHexString(row.GetString(1));
                try { Check(row.GetString(0) == imported.Address && CryptographicOperations.FixedTimeEquals(recovered, imported.PrivateKey), "main-wallet-backup-preserves-original-private-key-address-pair"); }
                finally { CryptographicOperations.ZeroMemory(recovered); }
            }
            panel.BringIntoView();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, System.Windows.Threading.DispatcherPriority.Render);
            // Keep the real bound card, but render it outside the scroll viewer's clipping ancestors.
            // Hidden HWNDs do not reliably retain drawing data for off-screen descendants.
            var bitmap = RenderCatalogCard(panel, vm, Math.Max(400, (int)Math.Ceiling(panel.ActualWidth)));
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var image = File.Create(previewPath)) encoder.Save(image);
            Check(CatalogPreviewHasContent(bitmap), "main-wallet-panel-renders-public-wallet-management-ui");
            await main.ShutdownAsync();
            Check(!main.CanImport && !main.CanBackup && !main.CanRefresh && vm.RunState == "自动运行中", "main-wallet-shutdown-is-independent-of-monitoring");
            monitor.ValidateIntegrity();
            WriteResult(true, null);
        }
        catch (Exception exception)
        {
            Environment.ExitCode = 2;
            // Never persist original provider messages from a private-key workflow.
            WriteResult(false, exception is InvalidDataException ? exception.Message : exception.GetType().Name);
        }
        finally
        {
            if (dialog?.IsVisible == true) dialog.Close();
            await vm.ShutdownAsync();
            window.Close();
        }

        void Check(bool success, string name)
        { if (!success) throw new InvalidDataException(name); checks.Add(name); }
        void WriteResult(bool passed, string? error) => File.WriteAllText(resultPath,
            JsonSerializer.Serialize(new { Passed = passed, Checks = checks, Preview = previewPath, Error = error }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task<(long Wallets, long Catalog)> CountGeneratedAsync(MySqlWalletShardSet shards)
    {
        long wallets = 0, catalog = 0;
        foreach (var shard in shards.Shards)
        {
            wallets += await CountAsync(shard.Wallet.DatabasePath, "PlainWallets");
            catalog += await CountAsync(shard.Catalog.DatabasePath, "OwnWallets");
        }
        return (wallets, catalog);
        static async Task<long> CountAsync(string path, string table)
        {
            if (!StorageRegistry.TryGet(path, out var target)) throw new InvalidOperationException("Fixture target missing.");
            await using var connection = new MySqlConnection(target.ConnectionString); await connection.OpenAsync();
            await using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM " + MySqlSchema.Quote(table);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }
    }
}
