using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.UiSmoke;

internal static partial class Program
{
    internal static async Task RunDatabaseSettingsChecksAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ObserverUiSmoke", "database-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var checks = new List<string>();
        var resultPath = Path.Combine(directory, "database-settings-verification.json");
        var previewPath = Path.Combine(directory, "database-settings-preview.png");
        var activePath = Path.Combine(directory, "mysql-storage.json");
        var monitorPath = Path.Combine(directory, "observer.db");
        var catalogPath = Path.Combine(directory, "Wallets", "catalog.db");
        var walletPath = Path.Combine(directory, "Wallets", "wallet-vault.db");
        var logicalPaths = new[] { monitorPath, catalogPath, walletPath };
        var previousShutdown = Application.Current.ShutdownMode;
        var hadRealMySql = false;
        string? error = null;
        Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            checks.AddRange(await RunShardSettingsFieldChecksAsync());
            var initialActivePath = MySqlStorageConfiguration.ActiveConfigurationPath;
            var offline = new MySqlSettingsWindow(activePath);
            var pendingPath = offline.PendingProfilePath;
            await RunSettingsDialogAsync(offline, async () =>
            {
                Check(SettingsControl<PasswordBox>(offline, "MySqlPasswordInput").Password.Length == 0,
                    "new-settings-window-does-not-prepopulate-password");
                SetSettingsFields(offline, new("127.0.0.1", 3306, "fixture", "obs_ui_offline_monitor",
                    "obs_ui_offline_catalog", "obs_ui_offline_wallet", WalletPrivateKeysPlaintext: true));
                SettingsControl<PasswordBox>(offline, "MySqlPasswordInput").Password = "disposable-ui-test-password";
                SettingsControl<TextBox>(offline, "MySqlUserInput").Text = "";
                await ClickSettingsButtonAsync(offline, "MySqlSaveButton");
                Check(!offline.SavedPending && offline.StatusText.Contains("用户名", StringComparison.Ordinal)
                    && !File.Exists(activePath) && !File.Exists(pendingPath),
                    "empty-required-field-is-rejected-without-writing-configuration");

                SettingsControl<TextBox>(offline, "MySqlUserInput").Text = "fixture";
                SettingsControl<TextBox>(offline, "MySqlPortInput").Text = "invalid-port";
                await ClickSettingsButtonAsync(offline, "MySqlSaveButton");
                Check(!offline.SavedPending && offline.StatusText.Contains("端口", StringComparison.Ordinal)
                    && !File.Exists(pendingPath), "invalid-port-is-reported-before-any-network-or-save");

                SettingsControl<TextBox>(offline, "MySqlPortInput").Text = "3306";
                SettingsControl<TextBox>(offline, "MySqlCatalogDatabaseInput").Text = "obs_ui_offline_monitor";
                await ClickSettingsButtonAsync(offline, "MySqlSaveButton");
                Check(!offline.SavedPending && offline.StatusText.Contains("不同", StringComparison.Ordinal)
                    && !File.Exists(pendingPath), "duplicate-role-databases-cannot-be-saved");
                Check(MySqlStorageConfiguration.ActiveConfigurationPath == initialActivePath
                    && logicalPaths.All(path => !StorageRegistry.IsMySql(path)),
                    "invalid-settings-do-not-register-database-targets-or-switch-worker-profile");

                SettingsControl<PasswordBox>(offline, "MySqlPasswordInput").Clear();
                CaptureSettingsPreview(offline, previewPath);
                Check(File.Exists(previewPath), "settings-window-preview-has-visible-content");
                await ClickSettingsButtonAsync(offline, "MySqlCancelButton");
            });
            Check(!offline.SavedPending && !File.Exists(activePath) && !File.Exists(pendingPath),
                "cancel-closes-new-settings-without-creating-active-or-pending-profile");

            var arguments = Environment.GetCommandLineArgs();
            var profileIndex = Array.IndexOf(arguments, "--database-settings-profile");
            if (profileIndex >= 0)
            {
                if (profileIndex + 1 >= arguments.Length) throw new InvalidDataException("Missing isolated database settings profile.");
                var sourcePath = Path.GetFullPath(arguments[profileIndex + 1]);
                var sourceBytes = await File.ReadAllBytesAsync(sourcePath);
                var options = ReadIsolatedSettingsOptions(sourceBytes);
                var expectedTargetCount = MySqlWalletLayout.EnumerateTargets(options).Count;
                var readyText = expectedTargetCount == 3 ? "三个数据库均已就绪" : "全部数据库均已就绪";
                var sourceDigest = SHA256.HashData(sourceBytes);
                await File.WriteAllBytesAsync(activePath, sourceBytes);
                MySqlStorageConfiguration.Load(activePath, monitorPath, catalogPath, walletPath);
                var registered = logicalPaths.Select(path => StorageRegistry.TryGet(path, out var target) ? target : null).ToArray();
                Check(registered.All(target => target != null), "isolated-active-profile-maps-all-three-database-roles");
                var activeDigest = SHA256.HashData(await File.ReadAllBytesAsync(activePath));
                var workerProfile = MySqlStorageConfiguration.ActiveConfigurationPath;

                var existing = new MySqlSettingsWindow(activePath, options.WalletPrivateKeysPlaintext);
                await RunSettingsDialogAsync(existing, async () =>
                {
                    Check(SettingsControl<PasswordBox>(existing, "MySqlPasswordInput").Password.Length == 0,
                        "existing-settings-reuse-protected-credential-with-an-empty-password-box");
                    Check(SettingsControl<TextBox>(existing, "MySqlMonitorDatabaseInput").Text == options.MonitorDatabase
                        && SettingsControl<TextBox>(existing, "MySqlCatalogDatabaseInput").Text == options.CatalogDatabase
                        && SettingsControl<TextBox>(existing, "MySqlWalletDatabaseInput").Text == options.VaultDatabase,
                        "existing-profile-prefills-three-public-database-names");
                    await ClickSettingsButtonAsync(existing, "MySqlTestButton");
                    Check(!existing.IsBusy && !existing.SavedPending
                        && existing.StatusText.Contains(readyText, StringComparison.Ordinal)
                        && !File.Exists(existing.PendingProfilePath),
                        "connection-test-with-reused-credential-does-not-save-a-profile");
                    Check(SettingsControl<ItemsControl>(existing, "MySqlTargetResults").Items.Count == expectedTargetCount,
                        "connection-test-reports-every-isolated-target-including-wallet-shards-and-topology");
                    Check(ActiveSettingsUnchanged(), "connection-test-keeps-active-profile-registry-and-worker-profile");
                    SettingsControl<TextBox>(existing, "MySqlHostInput").Text = "localhost";
                    Check(SettingsControl<ItemsControl>(existing, "MySqlTargetResults").Items.Count == 0
                        && existing.StatusText.Contains("重新测试", StringComparison.Ordinal),
                        "editing-tested-fields-invalidates-the-previous-connection-result");
                    await ClickSettingsButtonAsync(existing, "MySqlSaveButton");
                    Check(existing.SavedPending && existing.PendingOptions?.Server == "localhost"
                        && File.Exists(existing.PendingProfilePath),
                        "saving-existing-settings-writes-a-pending-profile");
                });
                Check(ActiveSettingsUnchanged(), "saving-pending-does-not-change-active-targets-or-worker-profile");
                Check(logicalPaths.All(path => !File.Exists(path)), "database-settings-do-not-create-local-sqlite-files");
                var pendingDigest = SHA256.HashData(await File.ReadAllBytesAsync(existing.PendingProfilePath));

                var reopened = new MySqlSettingsWindow(activePath, options.WalletPrivateKeysPlaintext);
                await RunSettingsDialogAsync(reopened, async () =>
                {
                    Check(SettingsControl<PasswordBox>(reopened, "MySqlPasswordInput").Password.Length == 0,
                        "reopened-pending-settings-keep-password-box-empty");
                    Check(SettingsControl<TextBox>(reopened, "MySqlHostInput").Text == "localhost",
                        "reopened-editor-prefills-the-new-pending-options");
                    await ClickSettingsButtonAsync(reopened, "MySqlTestButton");
                    Check(SettingsControl<ItemsControl>(reopened, "MySqlTargetResults").Items.Count == expectedTargetCount
                        && !reopened.IsBusy && reopened.StatusText.Contains(readyText, StringComparison.Ordinal),
                        "saved-pending-profile-can-reuse-its-protected-credential");
                    await ClickSettingsButtonAsync(reopened, "MySqlCancelButton");
                });
                var pendingAfterCancel = await File.ReadAllBytesAsync(existing.PendingProfilePath);
                Check(ActiveSettingsUnchanged() && CryptographicOperations.FixedTimeEquals(pendingDigest,
                    SHA256.HashData(pendingAfterCancel)),
                    "canceling-pending-editor-keeps-active-and-pending-configurations");
                var sourceAfter = await File.ReadAllBytesAsync(sourcePath);
                Check(CryptographicOperations.FixedTimeEquals(sourceDigest, SHA256.HashData(sourceAfter)),
                    "original-isolated-profile-remains-byte-for-byte-unchanged");
                hadRealMySql = true;

                bool ActiveSettingsUnchanged() =>
                    CryptographicOperations.FixedTimeEquals(activeDigest, SHA256.HashData(File.ReadAllBytes(activePath)))
                    && workerProfile == MySqlStorageConfiguration.ActiveConfigurationPath
                    && logicalPaths.Select((path, index) => StorageRegistry.TryGet(path, out var target)
                        && ReferenceEquals(target, registered[index])).All(value => value);
            }
        }
        catch (Exception exception)
        {
            Environment.ExitCode = 2;
            // Never serialize provider messages, configuration contents, passwords, or connection strings.
            error = exception is DatabaseSettingsCheckException ? exception.Message : exception.GetType().Name;
        }
        finally
        {
            foreach (var window in Application.Current.Windows.OfType<MySqlSettingsWindow>().ToArray()) window.Close();
            foreach (var path in logicalPaths) StorageRegistry.Remove(path);
            File.WriteAllText(resultPath, JsonSerializer.Serialize(new
            {
                Passed = error == null, RealMySql = hadRealMySql, Checks = checks,
                Preview = previewPath, Error = error
            }, new JsonSerializerOptions { WriteIndented = true }));
            Application.Current.ShutdownMode = previousShutdown;
        }

        void Check(bool condition, string name)
        {
            if (!condition) throw new DatabaseSettingsCheckException(name);
            checks.Add(name);
        }
    }

    private sealed class DatabaseSettingsCheckException(string assertion) : Exception(assertion) { }

    private static MySqlStorageOptions ReadIsolatedSettingsOptions(byte[] profile)
    {
        using var json = JsonDocument.Parse(profile);
        var options = json.RootElement.GetProperty("Options").Deserialize<MySqlStorageOptions>()
            ?? throw new InvalidDataException("Isolated settings profile options are missing.");
        var match = Regex.Match(options.MonitorDatabase, "^(obs_ui_[0-9a-f]{8})_monitor$", RegexOptions.CultureInvariant);
        if (!match.Success || options.CatalogDatabase != match.Groups[1].Value + "_catalog"
            || options.VaultDatabase != match.Groups[1].Value + "_wallet"
            || options.Server != "127.0.0.1" || options.Port != 3306)
            throw new InvalidDataException("Only a local isolated obs_ui_ profile may be tested.");
        return options;
    }

    private static async Task RunSettingsDialogAsync(MySqlSettingsWindow window, Func<Task> body)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
        window.Loaded += async (_, _) =>
        {
            try { await body(); completed.TrySetResult(); }
            catch (Exception exception) { completed.TrySetException(exception); }
            finally { if (window.IsVisible) window.Close(); }
        };
        window.ShowDialog();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    private static async Task ClickSettingsButtonAsync(MySqlSettingsWindow window, string name)
    {
        var button = SettingsControl<Button>(window, name);
        if (!button.IsEnabled) throw new InvalidDataException("Database settings button is unexpectedly disabled: " + name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        await window.CurrentOperation.WaitAsync(TimeSpan.FromSeconds(45));
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (window.IsBusy) throw new InvalidDataException("Database settings operation did not clear its busy state.");
    }

    private static T SettingsControl<T>(MySqlSettingsWindow window, string name) where T : FrameworkElement =>
        window.FindName(name) as T ?? throw new InvalidDataException("Missing database settings control: " + name);

    private static void SetSettingsFields(MySqlSettingsWindow window, MySqlStorageOptions options)
    {
        SettingsControl<TextBox>(window, "MySqlHostInput").Text = options.Server;
        SettingsControl<TextBox>(window, "MySqlPortInput").Text = options.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SettingsControl<TextBox>(window, "MySqlUserInput").Text = options.UserId;
        SettingsControl<TextBox>(window, "MySqlMonitorDatabaseInput").Text = options.MonitorDatabase;
        SettingsControl<TextBox>(window, "MySqlCatalogDatabaseInput").Text = options.CatalogDatabase;
        SettingsControl<TextBox>(window, "MySqlWalletDatabaseInput").Text = options.VaultDatabase;
    }

    private static void CaptureSettingsPreview(MySqlSettingsWindow window, string path)
    {
        var content = window.Content as FrameworkElement ?? throw new InvalidDataException("Database settings content is missing.");
        window.Content = null;
        var host = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(12, 18, 32)), Child = content,
            DataContext = window.DataContext, Resources = window.Resources
        };
        TextElement.SetForeground(host, window.Foreground);
        TextElement.SetFontFamily(host, window.FontFamily);
        TextElement.SetFontSize(host, window.FontSize);
        try
        {
            const int width = 850;
            const int height = 1020;
            host.Measure(new Size(width, height));
            host.Arrange(new Rect(0, 0, width, height));
            host.UpdateLayout();
            var visual = new DrawingVisual();
            using (var draw = visual.RenderOpen()) draw.DrawRectangle(new VisualBrush(host), null, new Rect(0, 0, width, height));
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            if (!CatalogPreviewHasContent(bitmap)) throw new InvalidDataException("Database settings preview is blank.");
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var destination = File.Create(path); encoder.Save(destination);
        }
        finally
        {
            host.Child = null;
            window.Content = content;
            window.UpdateLayout();
        }
    }
}
