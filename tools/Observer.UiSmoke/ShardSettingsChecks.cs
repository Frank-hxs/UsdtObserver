using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Controls;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.UiSmoke;

internal static partial class Program
{
    /// <summary>Offline GUI validation: no server connection, schema creation, or active runtime registration.</summary>
    internal static async Task<IReadOnlyList<string>> RunShardSettingsFieldChecksAsync()
    {
        var identity = "shard-settings-" + Guid.NewGuid().ToString("N");
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ObserverUiSmoke"));
        var directory = Path.Combine(parent, identity);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "mysql-storage.json");
        var checks = new List<string>();
        try
        {
            var options = new MySqlStorageOptions("127.0.0.1", 3306, "fixture", "obs_ui_shard_monitor",
                "obs_ui_shard_catalog", "obs_ui_shard_wallet", true, 4, 80, 2, 750);
            var window = new MySqlSettingsWindow(path);
            await RunSettingsDialogAsync(window, async () =>
            {
                SetSettingsFields(window, options);
                SettingsControl<TextBox>(window, "MySqlWalletShardCountInput").Text = "4";
                SettingsControl<TextBox>(window, "MySqlWalletBatchSizeInput").Text = "80";
                SettingsControl<TextBox>(window, "MySqlWalletConcurrencyInput").Text = "2";
                SettingsControl<TextBox>(window, "MySqlWalletBatchDelayInput").Text = "750";
                var preview = SettingsControl<TextBox>(window, "MySqlShardPreview").Text;
                Check(preview.Contains("obs_ui_shard_catalog_s03", StringComparison.Ordinal)
                    && preview.Contains("obs_ui_shard_wallet_s03", StringComparison.Ordinal)
                    && preview.Contains("obs_ui_shard_wallet_topology", StringComparison.Ordinal),
                    "shard-settings-preview-includes-last-shard-and-topology-database");

                await Reject("MySqlWalletShardCountInput", "3", "分片数量", "invalid-shard-count-is-rejected-before-network-or-profile-write");
                SettingsControl<TextBox>(window, "MySqlWalletShardCountInput").Text = "4";
                await Reject("MySqlWalletBatchSizeInput", "0", "每批生成数量", "invalid-wallet-batch-size-is-rejected-before-network");
                SettingsControl<TextBox>(window, "MySqlWalletBatchSizeInput").Text = "80";
                await Reject("MySqlWalletConcurrencyInput", "9", "同时写入分片数", "unbounded-wallet-write-concurrency-is-rejected");
                SettingsControl<TextBox>(window, "MySqlWalletConcurrencyInput").Text = "2";
                await Reject("MySqlWalletBatchDelayInput", "0", "批次间隔", "wallet-generation-delay-is-bounded-in-gui");
                Check(!File.Exists(path) && !File.Exists(window.PendingProfilePath), "invalid-shard-settings-create-no-configuration");

                async Task Reject(string field, string value, string expected, string name)
                {
                    SettingsControl<TextBox>(window, field).Text = value;
                    await ClickSettingsButtonAsync(window, "MySqlSaveButton");
                    Check(!window.SavedPending && window.StatusText.Contains(expected, StringComparison.Ordinal), name);
                }
            });

            var secret = Encoding.UTF8.GetBytes("disposable-shard-ui-password");
            try { MySqlStorageConfiguration.Save(path, options, secret); }
            finally { CryptographicOperations.ZeroMemory(secret); }
            var reopened = new MySqlSettingsWindow(path);
            await RunSettingsDialogAsync(reopened, async () =>
            {
                var count = SettingsControl<TextBox>(reopened, "MySqlWalletShardCountInput");
                Check(count.IsReadOnly && count.Text == "4", "saved-wallet-shard-count-is-locked-for-existing-layout");
                Check(SettingsControl<TextBox>(reopened, "MySqlWalletBatchSizeInput").Text == "80"
                    && SettingsControl<TextBox>(reopened, "MySqlWalletConcurrencyInput").Text == "2"
                    && SettingsControl<TextBox>(reopened, "MySqlWalletBatchDelayInput").Text == "750",
                    "saved-wallet-generation-controls-are-prefilled");
                Check(SettingsControl<PasswordBox>(reopened, "MySqlPasswordInput").Password.Length == 0,
                    "shard-profile-keeps-protected-password-out-of-gui");
                SettingsControl<TextBox>(reopened, "MySqlWalletDatabaseInput").Text = "obs_ui_other_wallet";
                Check(!count.IsReadOnly, "new-wallet-group-can-select-its-own-shard-count");
                count.Text = "2";
                SettingsControl<TextBox>(reopened, "MySqlWalletDatabaseInput").Text = options.VaultDatabase;
                Check(count.IsReadOnly && count.Text == "4", "returning-to-existing-group-restores-fixed-shard-count");
                await ClickSettingsButtonAsync(reopened, "MySqlCancelButton");
            });
            Check(!File.Exists(MySqlStorageConfiguration.PendingPathFor(path)), "canceling-shard-editor-does-not-save-pending-settings");
            return checks;
        }
        finally
        {
            var resolved = Path.GetFullPath(directory);
            if (!resolved.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(resolved) != identity)
                throw new InvalidOperationException("Invalid shard settings fixture cleanup path.");
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }

        void Check(bool condition, string name)
        {
            if (!condition) throw new DatabaseSettingsCheckException(name);
            checks.Add(name);
        }
    }
}
