using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.UiSmoke;

internal static partial class Program
{
    private static async Task VerifyWalletCatalogAsync(ShellViewModel vm, MainWindow window, ObserverStore store,
        string database)
    {
        var checks = new List<string>();
        var directory = Path.GetDirectoryName(Path.GetFullPath(database))!;
        var preview = Path.Combine(directory, "wallet-catalog-preview.png");
        var resultPath = Path.Combine(directory, "wallet-catalog-verification.json");
        var startedMonitor = false;
        try
        {
            var catalog = vm.WalletCatalog;
            var catalogPath = Path.GetFullPath(catalog.DatabasePath);
            var mysql = StorageRegistry.IsMySql(catalogPath);
            bool CatalogInitialized() => mysql ? StorageBackend.HasData(catalogPath) : File.Exists(catalogPath);
            Check(!File.Exists(catalogPath) && !CatalogInitialized() && !catalog.HasDirectory && !catalog.IsBusy,
                "startup-does-not-create-or-check-catalog");
            Check(mysql
                    ? StorageRegistry.TryGet(catalogPath, out var catalogTarget) && StorageRegistry.TryGet(database, out var monitorTarget)
                        && !string.Equals(catalogTarget.DatabaseName, monitorTarget.DatabaseName, StringComparison.OrdinalIgnoreCase)
                    : !string.Equals(catalogPath, Path.GetFullPath(database), StringComparison.OrdinalIgnoreCase)
                        && catalogPath.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                mysql ? "catalog-has-a-separate-mysql-schema-inside-isolated-fixture" : "catalog-has-a-separate-file-inside-offline-fixture");
            var configs = store.Configs().ToArray();
            var recent = store.Recent().ToArray();
            var autoStart = store.AutoStart;

            var tabs = FindChild<TabControl>(window) ?? throw new InvalidOperationException("缺少主导航");
            tabs.Items.OfType<TabItem>().Single(item => Equals(item.Tag, ShellTabs.WalletGeneration)).IsSelected = true;
            window.UpdateLayout();
            await WaitForCatalogAsync(() => vm.SelectedTab == ShellTabs.WalletGeneration);
            var panel = FindChild<OwnWalletCatalogPanel>(window)
                ?? throw new InvalidOperationException("缺少独立公开地址目录面板");
            panel.BringIntoView();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout,
                System.Windows.Threading.DispatcherPriority.ContextIdle);
            Check(ReferenceEquals(panel.DataContext, catalog), "settings-card-binds-to-independent-catalog-model");

            var buttons = CatalogDescendants<Button>(panel).ToArray();
            var initialize = buttons.Single(button => ReferenceEquals(button.Command, catalog.InitializeCommand));
            var check = buttons.Single(button => ReferenceEquals(button.Command, catalog.CheckCommand));
            var stop = buttons.Single(button => ReferenceEquals(button.Command, catalog.StopCommand));
            Check(initialize.IsEnabled && !stop.IsEnabled, "settings-card-offers-initialization-with-idle-stop-disabled");
            Check(buttons.All(button => !Convert.ToString(button.Content)!.Contains("生成", StringComparison.Ordinal)
                && !Convert.ToString(button.Content)!.Contains("匹配", StringComparison.Ordinal)),
                "settings-card-has-no-generation-or-matching-actions");

            ExecuteCatalogButton(initialize);
            await WaitForCatalogAsync(() => !catalog.IsBusy && catalog.HasDirectory && CatalogInitialized());
            if (mysql) Check(!File.Exists(catalogPath), "mysql-catalog-initialization-does-not-create-a-local-db-file");
            window.UpdateLayout();
            Check(catalog.Summary.Contains('0'), "initialized-empty-catalog-shows-zero-public-addresses");
            Check(check.IsEnabled && !stop.IsEnabled, "completed-initialization-enables-check-with-idle-stop-disabled");
            if (mysql && StorageRegistry.TryGet(catalogPath, out var healthyCatalog))
            {
                await CatalogConnectionRetryChecks.VerifyAsync(database, healthyCatalog);
                checks.Add("same-catalog-page-recovers-from-a-startup-connection-failure");
            }
            Check(configs.SequenceEqual(store.Configs()) && recent.SequenceEqual(store.Recent()) && autoStart == store.AutoStart,
                "catalog-initialization-preserves-monitor-configs-ledger-and-run-intent");

            ExecuteCatalogButton(check);
            await WaitForCatalogAsync(() => !catalog.IsBusy && CatalogCheckSucceeded(catalog.Status));
            Check(catalog.HasDirectory && CatalogCheckSucceeded(catalog.Status), "catalog-check-reports-completed-validation");
            Check(configs.SequenceEqual(store.Configs()) && recent.SequenceEqual(store.Recent()) && autoStart == store.AutoStart,
                "catalog-check-preserves-monitor-configs-ledger-and-run-intent");
            Check(!vm.Transactions.HasLoaded && vm.Transactions.Rows.Count == 0,
                "catalog-settings-leave-manual-transactions-unqueried");

            vm.StartCommand.Execute(null);
            await WaitForCatalogAsync(() => !vm.TaskBusy && vm.StartCommand.CanExecute(null) && vm.RunState == "自动运行中");
            startedMonitor = true;
            var runningState = vm.RunState;
            var runningIntent = store.AutoStart;
            var runningConfigs = store.Configs().ToArray();
            var runningRecent = store.Recent().ToArray();
            Check(runningIntent, "offline-monitor-has-running-intent-before-independent-catalog-check");

            ExecuteCatalogButton(check);
            await WaitForCatalogAsync(() => !catalog.IsBusy && CatalogCheckSucceeded(catalog.Status));
            await catalog.StopAsync();
            Check(vm.RunState == runningState && store.AutoStart == runningIntent,
                "catalog-check-and-idle-stop-leave-monitor-running");
            Check(runningConfigs.SequenceEqual(store.Configs()) && runningRecent.SequenceEqual(store.Recent()),
                "catalog-operation-does-not-change-running-monitor-data");

            panel.BringIntoView();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout,
                System.Windows.Threading.DispatcherPriority.ContextIdle);
            var width = checked((int)Math.Ceiling(panel.ActualWidth));
            var height = checked((int)Math.Ceiling(panel.ActualHeight));
            Check(width > 0 && height > 0, "catalog-settings-card-has-renderable-layout");
            var bitmap = RenderCatalogCard(panel, vm, width);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var output = File.Create(preview)) encoder.Save(output);
            Check(File.Exists(preview) && new FileInfo(preview).Length > 0, "catalog-settings-preview-is-saved");
            using (var input = File.OpenRead(preview))
            {
                var decoded = new PngBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                Check(CatalogPreviewHasContent(decoded.Frames[0]), "catalog-settings-preview-has-opaque-card-and-visible-content");
            }

            vm.StopCommand.Execute(null);
            await WaitForCatalogAsync(() => !vm.TaskBusy && vm.StopCommand.CanExecute(null) && vm.RunState == "已暂停");
            startedMonitor = false;
            store.ValidateIntegrity();
            WriteResult(true, null);
        }
        catch (Exception ex)
        {
            Environment.ExitCode = 2;
            WriteResult(false, ex.ToString());
        }
        finally
        {
            if (startedMonitor)
            {
                try
                {
                    vm.StopCommand.Execute(null);
                    await WaitForCatalogAsync(() => !vm.TaskBusy && vm.RunState == "已暂停");
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
            }
            window.Close();
        }

        void Check(bool valid, string name)
        {
            if (!valid) throw new InvalidDataException(name);
            checks.Add(name);
        }

        void WriteResult(bool passed, string? error) => File.WriteAllText(resultPath,
            JsonSerializer.Serialize(new { Passed = passed, Checks = checks, Preview = preview, Error = error },
                new JsonSerializerOptions { WriteIndented = true }));
    }

    private static bool CatalogCheckSucceeded(string status) => status.Contains("检查完成", StringComparison.Ordinal)
        || status.Contains("检查通过", StringComparison.Ordinal) || status.Contains("核验完成", StringComparison.Ordinal);

    private static BitmapSource RenderCatalogCard(UserControl panel, ShellViewModel vm, int width)
    {
        // An off-screen HWND may not have submitted drawing data. Temporarily arrange
        // the actual bound card in a local host, outside its scrolled window ancestors.
        var owner = panel.Parent as Panel ?? throw new InvalidOperationException("目录面板缺少布局容器");
        var index = owner.Children.IndexOf(panel);
        var foreground = panel.Foreground;
        var fontFamily = panel.FontFamily;
        var host = new Border { DataContext = vm, Width = width };
        host.SetValue(System.Windows.Documents.TextElement.ForegroundProperty, foreground);
        host.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, fontFamily);
        owner.Children.Remove(panel);
        try
        {
            host.Child = panel;
            host.Measure(new Size(width, double.PositiveInfinity));
            host.Arrange(new Rect(0, 0, width, host.DesiredSize.Height));
            host.UpdateLayout();
            var bounds = VisualTreeHelper.GetDescendantBounds(host);
            var targetWidth = checked((int)Math.Ceiling(bounds.Width));
            var targetHeight = checked((int)Math.Ceiling(bounds.Height));
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
            {
                var brush = new VisualBrush(host)
                {
                    Viewbox = bounds,
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Stretch = Stretch.Fill
                };
                context.DrawRectangle(brush, null, new Rect(0, 0, targetWidth, targetHeight));
            }
            var bitmap = new RenderTargetBitmap(targetWidth, targetHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(drawing);
            bitmap.Freeze();
            return bitmap;
        }
        finally
        {
            host.Child = null;
            owner.Children.Insert(index, panel);
            owner.UpdateLayout();
        }
    }

    private static bool CatalogPreviewHasContent(BitmapSource source)
    {
        var image = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = checked(image.PixelWidth * 4);
        var pixels = new byte[checked(stride * image.PixelHeight)];
        image.CopyPixels(pixels, stride, 0);
        long opaque = 0, foreground = 0;
        var colors = new HashSet<uint>();
        for (var offset = 0; offset < pixels.Length; offset += 4)
        {
            if (pixels[offset + 3] < 240) continue;
            opaque++;
            if (Math.Max(pixels[offset], Math.Max(pixels[offset + 1], pixels[offset + 2])) >= 80) foreground++;
            if (colors.Count < 24)
                colors.Add((uint)(pixels[offset] | pixels[offset + 1] << 8 | pixels[offset + 2] << 16));
        }
        var total = (long)image.PixelWidth * image.PixelHeight;
        // A transparent bitmap or a single filled rectangle is not visual evidence.
        return total > 0 && opaque >= total * 9 / 10 && foreground >= total / 500 && colors.Count >= 24;
    }

    internal static async Task VerifyGeneratedAddressLookupAsync(OwnWalletCatalogPanel panel, string address)
    {
        var model = (OwnWalletCatalogViewModel)panel.DataContext;
        var input = (TextBox)panel.FindName("ExactAddressInput");
        var display = (TextBox)panel.FindName("ExactAddressPrivateKey");
        var find = (Button)panel.FindName("FindOwnAddress");
        input.Text = address;
        ExecuteCatalogButton(find);
        await WaitForCatalogAsync(() => model.SearchCommand.CanExecute(null));
        if (display.Text.Length != 64 || !display.IsVisible || !display.IsReadOnly || display.IsUndoEnabled)
            throw new InvalidDataException("自有地址查询没有显示可核对的单条私钥");
        var key = Convert.FromHexString(display.Text);
        try
        {
            if (TronWalletGenerator.DeriveAddress(key) != address)
                throw new InvalidDataException("显示的私钥与本次查询地址不符");
        }
        finally { CryptographicOperations.ZeroMemory(key); }

        input.Text = address[^4..];
        if (display.Text.Length != 0 || model.HasSearchPrivateKey)
            throw new InvalidDataException("更换查询地址时仍保留上一次的私钥");
        ExecuteCatalogButton(find);
        await WaitForCatalogAsync(() => model.SearchCommand.CanExecute(null));
        if (display.Text.Length != 0 || !model.SearchResult.Contains("完整 TRON 地址", StringComparison.Ordinal))
            throw new InvalidDataException("不完整地址应显示格式提示并清空私钥");
    }

    private static void ExecuteCatalogButton(Button button)
    {
        var command = button.Command ?? throw new InvalidOperationException("目录按钮没有绑定命令");
        var parameter = button.CommandParameter;
        if (!button.IsEnabled || !command.CanExecute(parameter)) throw new InvalidOperationException("目录按钮当前不可执行");
        command.Execute(parameter);
    }

    private static IEnumerable<T> CatalogDescendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in CatalogDescendants<T>(child)) yield return nested;
        }
    }

    private static async Task WaitForCatalogAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("独立公开地址目录界面未及时完成操作");
            await Task.Delay(20);
        }
    }
}
