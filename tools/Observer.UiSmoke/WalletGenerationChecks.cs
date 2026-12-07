using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.UiSmoke;

internal static partial class Program
{
    private static async Task VerifyWalletGenerationAsync(ShellViewModel vm, MainWindow window, ObserverStore store,
        string database, WalletCheckReader reader)
    {
        var checks = new List<string>();
        var directory = Path.GetDirectoryName(database)!;
        var resultPath = Path.Combine(directory, "wallet-generation-verification.json");
        var previewPath = Path.Combine(directory, "wallet-generation-preview.png");
        var password = RandomNumberGenerator.GetBytes(32);
        for (var i = 0; i < password.Length; i++) password[i] = (byte)('A' + password[i] % 26);
        var startedMonitor = false;
        try
        {
            var generation = vm.WalletGeneration;
            if (!StorageRegistry.IsMySql(generation.DatabasePath))
            {
                Check(!generation.CanStart && !generation.CanBackup && generation.Status.Contains("MySQL", StringComparison.Ordinal),
                    "wallet-panel-requires-a-mysql-profile");
                await generation.StartWithPasswordAsync(password);
                Check(!generation.IsBusy && !File.Exists(generation.DatabasePath),
                    "wallet-start-without-mysql-does-not-create-a-vault");

                await using var process = new WalletGenerationProcess(Path.Combine(AppContext.BaseDirectory, "wallet-worker"),
                    generation.DatabasePath, vm.WalletCatalog.DatabasePath, database);
                try { await process.StartAsync(password).WaitAsync(TimeSpan.FromSeconds(25)); }
                catch (InvalidOperationException) { }
                Check(process.Snapshot is { State: WalletGenerationState.Faulted, Error: "MySqlConfigurationUnavailable" },
                    "wallet-worker-rejects-a-missing-mysql-profile");
                Check(!File.Exists(generation.DatabasePath) && !File.Exists(vm.WalletCatalog.DatabasePath),
                    "wallet-worker-does-not-create-local-wallet-files");

                vm.StartCommand.Execute(null);
                await WaitWalletAsync(() => !vm.TaskBusy && vm.RunState == "自动运行中" && store.Position("fixture").Height >= 101);
                startedMonitor = true;
                Check(store.AutoStart, "wallet-configuration-hold-leaves-monitor-running");

                vm.SelectedTab = ShellTabs.WalletGeneration;
                window.UpdateLayout();
                var unavailablePanel = FindChild<WalletGenerationPanel>(window)
                    ?? throw new InvalidDataException("Missing wallet generation panel.");
                SavePreview(unavailablePanel);
                WriteResult(true, null);
                return;
            }

            Check(!generation.HasVault && !generation.IsBusy && generation.CanStart && !generation.CanBackup,
                "startup-does-not-create-or-unlock-wallet-vault");
            Check(!File.Exists(vm.WalletCatalog.DatabasePath), "startup-does-not-initialize-public-catalog");
            Check(Path.GetFullPath(generation.DatabasePath).StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "wallet-vault-stays-inside-offline-fixture");

            vm.SelectedTab = ShellTabs.WalletGeneration; window.UpdateLayout();
            var panel = FindChild<WalletGenerationPanel>(window) ?? throw new InvalidDataException("Missing wallet generation panel.");
            Check(ReferenceEquals(panel.DataContext, generation), "wallet-panel-binds-to-independent-generator-model");
            var buttons = CatalogDescendants<Button>(panel).ToArray();
            Check(buttons.Single(button => ReferenceEquals(button.Command, generation.StartCommand)).IsEnabled
                && !buttons.Single(button => ReferenceEquals(button.Command, generation.StopCommand)).IsEnabled,
                "wallet-start-and-stop-bindings-reflect-idle-state");
            VerifyPasswordDialog();

            vm.StartCommand.Execute(null);
            await WaitWalletAsync(() => !vm.TaskBusy && vm.RunState == "自动运行中" && store.Position("fixture").Height >= 101);
            startedMonitor = true;
            var monitorConfigs = store.Configs().ToArray();
            var before = store.Position("fixture").Height;
            await generation.StartWithPasswordAsync(password).WaitAsync(TimeSpan.FromSeconds(30));
            await WaitWalletAsync(() => generation.SavedTotal >= WalletGenerationProtocol.BatchSize && generation.HasAddress);
            Check(generation.IsBusy && !generation.CanStart && generation.CanStop && !generation.CanBackup,
                "generation-runs-in-background-and-prevents-overlap-or-live-backup");
            Check(TronAddress.ToHex(generation.LastAddress).Length == 42, "only-valid-public-address-reaches-wallet-panel");
            reader.Head = 125;
            await WaitWalletAsync(() => store.Position("fixture").Height >= 105);
            Check(store.Position("fixture").Height > before && vm.RunState == "自动运行中" && store.AutoStart,
                "real-offline-monitor-polls-and-commits-blocks-while-wallet-child-generates");
            Check(monitorConfigs.SequenceEqual(store.Configs()), "wallet-generation-does-not-add-monitor-tasks");

            await generation.StopAsync().WaitAsync(TimeSpan.FromSeconds(25));
            var stopped = generation.SavedTotal;
            Check(stopped > 0 && !generation.IsBusy && generation.CanStart && generation.CanBackup,
                "stop-waits-for-child-exit-and-enables-encrypted-backup");
            await Task.Delay(1100);
            Check(generation.SavedTotal == stopped, "saved-wallet-count-stays-frozen-after-stop");
            var vault = new WalletVaultStore(generation.DatabasePath, database, vm.WalletCatalog.DatabasePath);
            Check((await vault.SummaryAsync()).Count == stopped, "displayed-final-count-matches-durable-encrypted-vault");
            var catalog = new OwnWalletCatalogStore(vm.WalletCatalog.DatabasePath, database);
            Check((await catalog.SummaryAsync()).Count == stopped, "committed-wallets-are-projected-into-separate-public-catalog");
            Check(vm.RunState == "自动运行中" && store.AutoStart, "stopping-wallet-generation-does-not-stop-monitoring");

            var backup = Path.Combine(directory, "encrypted-wallet-backup.db");
            await generation.BackupToAsync(backup).WaitAsync(TimeSpan.FromSeconds(10));
            Check(File.Exists(backup), "encrypted-wallet-backup-is-published-after-stop");
            var restore = new WalletVaultStore(backup, database, vm.WalletCatalog.DatabasePath);
            await using (var recovered = await restore.UnlockAsync(password))
            {
                var page = await recovered.ReadPageAsync(pageSize: 1);
                var entry = page.Rows.Single();
                var key = await recovered.DecryptKeyAsync(entry.Id, entry.SessionId);
                try { Check(TronWalletGenerator.DeriveAddress(key) == entry.Address, "encrypted-backup-restores-exact-address-private-key-pair"); }
                finally { CryptographicOperations.ZeroMemory(key); }
            }

            var wrongPassword = RandomNumberGenerator.GetBytes(32);
            for (var i = 0; i < wrongPassword.Length; i++) wrongPassword[i] = (byte)('a' + wrongPassword[i] % 26);
            try
            {
                var rejected = false;
                try { await generation.StartWithPasswordAsync(wrongPassword).WaitAsync(TimeSpan.FromSeconds(30)); }
                catch (InvalidOperationException) { rejected = true; }
                Check(rejected && !generation.IsBusy && generation.CanStart, "wrong-password-fails-closed-without-stuck-generator");
            }
            finally { CryptographicOperations.ZeroMemory(wrongPassword); }
            Check((await vault.SummaryAsync()).Count == stopped && vm.RunState == "自动运行中" && store.AutoStart,
                "wrong-password-preserves-wallet-records-and-running-monitor");

            await generation.StartWithPasswordAsync(password).WaitAsync(TimeSpan.FromSeconds(30));
            await WaitWalletAsync(() => generation.SavedTotal > stopped);
            await generation.StopAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Check(generation.SavedTotal > stopped && (await vault.SummaryAsync()).Count == generation.SavedTotal,
                "restart-unlocks-existing-vault-and-appends-with-new-session-key");
            Check((await catalog.SummaryAsync()).Count == generation.SavedTotal, "restart-reconciles-public-catalog-without-duplicate-addresses");
            await vm.WalletCatalog.CheckAsync();
            Check(CatalogCheckSucceeded(vm.WalletCatalog.Status), "public-catalog-can-be-checked-after-generated-wallets-are-saved");

            SavePreview(panel);

            // Closing must cancel an actually running child, rather than just closing the window.
            await generation.StartWithPasswordAsync(password).WaitAsync(TimeSpan.FromSeconds(30));
            await WaitWalletAsync(() => generation.IsBusy);
            await vm.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(25));
            startedMonitor = false;
            Check(!generation.IsBusy && !generation.CanStart, "app-shutdown-waits-for-wallet-child-and-disables-restart");
            var afterShutdown = (await vault.SummaryAsync()).Count;
            await Task.Delay(700);
            Check((await vault.SummaryAsync()).Count == afterShutdown, "no-orphan-worker-continues-writing-after-app-shutdown");
            store.ValidateIntegrity();
            WriteResult(true, null);
        }
        catch (Exception ex)
        {
            Environment.ExitCode = 2;
            WriteResult(false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
            try { await vm.WalletGeneration.ShutdownAsync(); } catch (Exception) { }
            if (startedMonitor)
            {
                vm.StopCommand.Execute(null);
                await WaitWalletAsync(() => !vm.TaskBusy && vm.RunState == "已暂停");
            }
            window.Close();
        }

        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidDataException(name);
            checks.Add(name);
        }
        void SavePreview(WalletGenerationPanel panel)
        {
            panel.BringIntoView(); window.UpdateLayout();
            var bitmap = RenderCatalogCard(panel, vm, Math.Max(400, (int)Math.Ceiling(panel.ActualWidth)));
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var output = File.Create(previewPath)) encoder.Save(output);
            Check(CatalogPreviewHasContent(bitmap), "wallet-generation-card-renders-visible-public-status");
        }

        void WriteResult(bool passed, string? error) => File.WriteAllText(resultPath,
            JsonSerializer.Serialize(new { Passed = passed, Checks = checks, Preview = previewPath, Error = error }, new JsonSerializerOptions { WriteIndented = true }));

        void VerifyPasswordDialog()
        {
            using var dialog = new WalletPasswordWindow(true) { Owner = window };
            Exception? failure = null;
            _ = window.Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    var boxes = CatalogDescendants<PasswordBox>(dialog).ToArray();
                    var accept = CatalogDescendants<Button>(dialog).Single(button => button.IsDefault);
                    boxes[0].Password = "short"; boxes[1].Password = "short";
                    accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(dialog.IsVisible && dialog.DialogResult != true, "password-dialog-rejects-short-password");
                    var text = Encoding.UTF8.GetString(password); // Offline fixture only; production dialog reads SecurePassword directly.
                    boxes[0].Password = text; boxes[1].Password = text + "x";
                    accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(dialog.IsVisible && dialog.DialogResult != true, "password-dialog-rejects-confirmation-mismatch");
                    boxes[1].Password = text; accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception exception) { failure = exception; dialog.Close(); }
            }));
            var accepted = dialog.ShowDialog();
            if (failure != null) throw failure;
            var transferred = dialog.TakePassword();
            try { Check(accepted == true && CryptographicOperations.FixedTimeEquals(password, transferred), "password-dialog-transfers-accepted-utf8-buffer-without-viewmodel-string"); }
            finally { CryptographicOperations.ZeroMemory(transferred); }
        }
    }

    private static async Task WaitWalletAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Wallet generation offline check timed out.");
            await Task.Delay(25);
        }
    }

    private sealed class WalletCheckReader(string sender, string recipient, long firstTime) : IChainReader
    {
        private long _head = 121;
        public long Head { get => Interlocked.Read(ref _head); set => Interlocked.Exchange(ref _head, value); }
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) => Task.FromResult(Head);
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var time = firstTime + (height - 100) * 3000;
            var hash = (height + 100000).ToString("x64");
            return Task.FromResult(new BlockBatch(height, $"h{height}", $"h{height - 1}", time,
                [new($"wallet-monitor-{height}", config.Id, height, $"h{height}", hash, 0, sender, recipient, "2000000", time)]));
        }
    }
}
