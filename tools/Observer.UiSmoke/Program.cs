using System.Windows;
using System.IO;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.UiSmoke;

internal static partial class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--database-settings-check") || args.Contains("--table-check"))
        {
            var settingsApp = new Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown,
                Resources = new ResourceDictionary { Source = new Uri("pack://application:,,,/Observer.Desktop;component/Theme.xaml") }
            };
            settingsApp.Startup += async (_, _) =>
            {
                try
                {
                    var index = Array.IndexOf(args, "--table-check");
                    if (index >= 0)
                        await RunTableChecksAsync(args[index + 1]);
                    else await RunDatabaseSettingsChecksAsync();
                }
                catch (Exception exception) { Console.Error.WriteLine(exception.GetType().Name); Environment.ExitCode = 2; }
                finally { settingsApp.Shutdown(Environment.ExitCode); }
            };
            settingsApp.Run();
            return;
        }
        var path = Path.Combine(Path.GetTempPath(), "ObserverUiSmoke", Guid.NewGuid().ToString("N"), "test.db");
        var store = new ObserverStore(path); store.Initialize();
        var address = TronAddress.FromHex("41" + new string('1', 40)); var recipient = TronAddress.FromHex("41" + new string('2', 40));
        var config = new MonitorConfig("fixture", "模拟任务 · 非真实交易", Chain.Tron, "https://example.org", "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", address, 6, 100);
        store.AddAsync(config).GetAwaiter().GetResult();
        var priorityFixture = args.Contains("--priority-check") || args.Contains("--priority-preview");
        var now = priorityFixture ? DateTimeOffset.UtcNow.AddMinutes(-7).ToUnixTimeMilliseconds() : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000;
        var events = Enumerable.Range(0, 130).Select(i => new Transfer($"mock-{i}", config.Id, 100, "h100", i.ToString("x64"), i, i % 2 == 0 ? address : recipient, i % 2 == 0 ? recipient : address, (15673397 + i).ToString(), now)).ToArray();
        store.CommitAsync(config, new(100, "h100", "h99", now, events), default).GetAwaiter().GetResult();
        store.SaveNotificationSettingsAsync(new(false, false)).GetAwaiter().GetResult();
        if (args.Contains("--verify-only") || args.Contains("--tasks") || priorityFixture)
            store.AddAsync(config with { Id = "second", Label = "第二任务 · 右键目标", Address = recipient, Enabled = false }).GetAwaiter().GetResult();
        if (args.Contains("--follow") || args.Contains("--observe") || priorityFixture) SeedFollowAsync(store, config, recipient, now).GetAwaiter().GetResult();
        if (args.Contains("--observe") || priorityFixture) SeedQuietAsync(store, config, recipient, now).GetAwaiter().GetResult();
        var mySqlArgument = Array.IndexOf(args, "--mysql-profile");
        if (mySqlArgument >= 0)
        {
            if (mySqlArgument + 1 >= args.Length) throw new ArgumentException("Missing test MySQL profile.");
            _ = ReadIsolatedSettingsOptions(File.ReadAllBytes(args[mySqlArgument + 1]));
            MySqlStorageConfiguration.Load(args[mySqlArgument + 1], path,
                Path.Combine(Path.GetDirectoryName(path)!, "Wallets", "catalog.db"),
                Path.Combine(Path.GetDirectoryName(path)!, "Wallets", "wallet-vault.db"));
            if (!StorageRegistry.TryGet(path, out var target)) throw new InvalidOperationException("MySQL test mapping missing.");
            if (!System.Text.RegularExpressions.Regex.IsMatch(target.DatabaseName, "^obs_ui_[0-9a-f]{8}_monitor$"))
                throw new InvalidOperationException("Only an isolated test profile can receive UI fixtures.");
            var credentialFile = Environment.GetEnvironmentVariable("USDTOBSERVER_MYSQL_ADMIN_FILE")
                ?? throw new InvalidOperationException("A protected test administrator credential file is required.");
            var secret = System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(credentialFile), null,
                System.Security.Cryptography.DataProtectionScope.CurrentUser);
            MySqlConnector.MySqlConnectionStringBuilder admin;
            try { admin = new(target.ConnectionString) { UserID = "root", Password = System.Text.Encoding.UTF8.GetString(secret), Pooling = false }; }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(secret); }
            using var database = new MySqlConnector.MySqlConnection(admin.ConnectionString); database.Open();
            MySqlMigrationService.ImportSqliteAsync(path, database, RelationalStoreRole.Monitor).GetAwaiter().GetResult();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
        var app = new Application { Resources = new ResourceDictionary { Source = new Uri("pack://application:,,,/Observer.Desktop;component/Theme.xaml") } };
        var walletReader = args.Contains("--wallet-generation-check") || args.Contains("--main-wallet-check") ? new WalletCheckReader(config.Address, recipient, now) : null;
        var dashboardIndex = Array.IndexOf(args, "--wallet-dashboard-check");
        var dashboardNode = dashboardIndex >= 0 ? new DashboardNode() : null;
        using var dashboardHttp = dashboardNode != null ? new System.Net.Http.HttpClient(dashboardNode) : null;
        var dashboardRequests = dashboardHttp != null ? new ReadOnlyRequestDispatcher(dashboardHttp) : null;
        var vm = new ShellViewModel(store, new MonitorEngine(store, (IChainReader?)walletReader ?? new OfflineReader(), requests: dashboardRequests));
        var window = new MainWindow(vm) { Title = "界面验收 · 澄镜（模拟数据，无网络）" }; app.MainWindow = window;
        if (args.Contains("--hidden"))
        {
            window.ShowActivated = false; window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000; window.Top = -20000;
        }
        DesktopNotificationService? notifier = null;
        window.Loaded += async (_, _) =>
        {
            await vm.InitializeAsync();
            if (dashboardNode != null)
            {
                await CheckWalletDashboardAsync(vm, window, dashboardNode, dashboardRequests!, args[dashboardIndex + 1]);
                window.Close(); return;
            }
            if (args.Contains("--main-wallet-check"))
            {
                await VerifyMainWalletAsync(vm, window, store, path, walletReader!);
                return;
            }
            if (walletReader != null)
            {
                if (WalletShardRegistry.TryGetByVault(vm.WalletGeneration.DatabasePath, out var walletRegistration)
                    && walletRegistration.Options.WalletShardCount > 1)
                    await VerifyShardedMySqlWalletAsync(vm, window, store, path, walletReader);
                else if (vm.WalletGeneration.PrivateKeysPlaintext)
                    await VerifyPlainMySqlWalletAsync(vm, window, store, path, walletReader);
                else await VerifyWalletGenerationAsync(vm, window, store, path, walletReader);
                return;
            }
            if (priorityFixture)
            {
                await VerifyPriorityPageAsync(vm, window, store, recipient, now, path, args.Contains("--priority-preview"));
                return;
            }
            if (args.Contains("--wallet-catalog-check"))
            {
                await VerifyWalletCatalogAsync(vm, window, store, path);
                return;
            }
            if (args.Contains("--verify-only"))
            {
                var results = new List<string>();
                try
                {
                    void Check(bool condition, string name) { if (!condition) throw new InvalidDataException(name); results.Add(name); }
                    Check(window.IsLoaded, "main-window-opens-without-code-address-configuration");
                    Check(!vm.Transactions.HasLoaded && vm.Transactions.Rows.Count == 0, "transactions-start-without-query");
                    Check(!vm.Notifications.ShowHistorical, "notifications-default-to-current-alerts-without-historical-backfill");
                    vm.SelectedTab = 1; vm.SelectedTab = 0; vm.SelectedTab = 1;
                    Check(!vm.Transactions.HasLoaded && vm.Transactions.Rows.Count == 0, "opening-tab-does-not-query");
                    await vm.Transactions.ApplyAsync();
                    Check(vm.Transactions.Rows.Count == 100 && vm.Transactions.CanNext, "first-page-100");
                    await vm.Transactions.NextPageAsync(); Check(vm.Transactions.Rows.Count == 30 && vm.Transactions.CanPrevious && !vm.Transactions.CanNext, "last-page-30");
                    await vm.Transactions.PreviousPageAsync(); Check(vm.Transactions.Rows.Count == 100 && !vm.Transactions.CanPrevious, "previous-page-100");
                    vm.Transactions.Keyword = 129.ToString("x64"); await vm.Transactions.ApplyAsync(); Check(vm.Transactions.Rows.Count == 1, "hash-search-one");
                    vm.Transactions.Keyword = new string('f', 64); await vm.Transactions.ApplyAsync(); Check(vm.Transactions.Empty && !vm.Transactions.CanNext, "empty-results");
                    await vm.Notifications.PollAsync(); Check(vm.Notifications.HasBanner && vm.Notifications.Badge == "通知 130", "notification-banner-and-unread");
                    vm.SelectedTab = 0; window.UpdateLayout(); await Task.Delay(50);
                    var first = vm.Monitors.Single(r => r.Id == config.Id); var second = vm.Monitors.Single(r => r.Id == "second");
                    vm.SelectedMonitor = first;
                    async Task Run(System.Windows.Input.ICommand command, object? parameter = null)
                    {
                        command.Execute(parameter);
                        var deadline = DateTime.UtcNow.AddSeconds(10);
                        while ((vm.TaskBusy || !command.CanExecute(parameter)) && DateTime.UtcNow < deadline) await Task.Delay(10);
                        if (vm.TaskBusy || !command.CanExecute(parameter)) throw new TimeoutException("lifecycle-command-completed");
                    }
                    Check(vm.AllChecked == null && vm.CheckedCount == 1, "initial-mixed-selection");
                    first.ApplySnapshot(new(first.Id, first.Label, first.Network, first.Address, "测试更新", 101, 120, "更新", "更新", RecentCoverage: "首屏已核验 · 区间未齐"));
                    Check(first.RecentCoverage.Contains("区间未齐"), "latest-status-is-independent-from-historical-coverage");
                    Check(ReferenceEquals(first, vm.Monitors[0]) && ReferenceEquals(first, vm.SelectedMonitor) && first.IsChecked, "snapshot-keeps-stable-row-and-check");
                    await Run(vm.ToggleTaskCheckCommand, first);
                    Check(!first.IsChecked && vm.CheckedCount == 0 && !store.Configs().Any(c => c.Enabled), "single-click-uncheck-disables-task");
                    await Run(vm.StartCommand);
                    Check(vm.RunState == "已暂停" && !store.AutoStart, "start-empty-selection-does-not-run");
                    await Run(vm.ToggleTaskCheckCommand, second);
                    Check(second.IsChecked && !second.Enabled && !store.AutoStart, "checking-does-not-start");
                    await Run(vm.StartCommand);
                    Check(vm.RunState == "自动运行中" && second.Enabled && !first.Enabled, "starts-only-checked");
                    await Run(vm.ToggleTaskCheckCommand, first);
                    Check(first.IsChecked && !first.Enabled && second.Enabled, "new-check-waits-while-other-runs");
                    await Run(vm.StopCommand);
                    Check(vm.CheckedCount == 2 && !store.AutoStart && vm.RunState == "已暂停", "pause-keeps-selection");
                    await Run(vm.StartTaskCommand, first);
                    Check(first.Enabled && !second.Enabled && vm.CheckedCount == 2, "single-start-targets-parameter");
                    await Run(vm.PauseTaskCommand, first);
                    Check(first.IsChecked && !first.Enabled && !store.AutoStart, "single-pause-keeps-checkbox");
                    await Run(vm.CheckAllCommand);
                    Check(vm.AllChecked == true && !store.AutoStart, "select-all-does-not-start");
                    window.UpdateLayout();
                    var view = FindChild<MonitorTasksView>(window)!;
                    var grid = (System.Windows.Controls.DataGrid)view.FindName("TasksGrid");
                    Check(grid.Columns.Any(c => (string?)c.Header == "近期查询状态") && grid.Columns.Any(c => (string?)c.Header == "历史完整覆盖至"), "workbench-separates-recent-and-contiguous-history");
                    grid.ScrollIntoView(second); grid.UpdateLayout();
                    var container = (System.Windows.Controls.DataGridRow)grid.ItemContainerGenerator.ContainerFromItem(second);
                    var menu = container.ContextMenu; menu.PlacementTarget = container; menu.IsOpen = true;
                    await Task.Delay(50);
                    var edit = (System.Windows.Controls.MenuItem)menu.Items[0]; var delete = (System.Windows.Controls.MenuItem)menu.Items[1];
                    Check(ReferenceEquals(edit.Command, vm.EditCommand) && ReferenceEquals(delete.Command, vm.DeleteCommand)
                        && ReferenceEquals(edit.CommandParameter, second) && ReferenceEquals(delete.CommandParameter, second), "context-edit-delete-bind-right-clicked-row");
                    menu.IsOpen = false;
                    await Run(vm.ViewTaskTransactionsCommand, second);
                    Check(vm.Transactions.Watch == second.Id && vm.SelectedTab == 1 && ReferenceEquals(vm.SelectedMonitor, first), "context-view-ignores-other-highlighted-row");
                    await Run(vm.ClearChecksCommand);
                    Check(vm.AllChecked == false && vm.CheckedCount == 0 && !store.AutoStart && store.SearchTransactions(new(WatchId: second.Id)).Rows.Count == 100, "clear-stops-and-keeps-history");
                    await SeedFollowAsync(store, config, recipient, now);
                    await vm.Follow.ReloadTasksAsync(); await vm.Follow.RefreshAsync();
                    var followDeadline = DateTime.UtcNow.AddSeconds(3);
                    while (vm.Follow.Paths.Count == 0 && DateTime.UtcNow < followDeadline) await Task.Delay(20);
                    Check(vm.Follow.Rows.Count == 65 && vm.Follow.Rows.All(r => r.Outgoing == 1), "follow-targets-and-confirmed-outgoing");
                    Check(vm.Follow.Paths.Count == 1 && vm.Follow.Paths[0].C == TronAddress.FromHex("41" + new string('3', 40)), "follow-shows-c-and-both-hashes");
                    vm.Follow.Address = TronAddress.FromHex("41" + new string('4', 40)); await vm.Follow.RefreshAsync();
                    Check(vm.Follow.Empty, "follow-address-search-empty");
                    await vm.Notifications.RefreshAsync(); vm.Notifications.Selected = vm.Notifications.Rows.Single(r => r.FirstHash.Length > 0);
                    Check(vm.Notifications.CanViewFollow && vm.Notifications.Details.Contains("关联首跳"), "follow-alert-explains-root-and-second-hop");
                    await Run(vm.ViewAlertFollowCommand);
                    Check(vm.SelectedTab == 2 && vm.Follow.Address == recipient && vm.Follow.Rows.Count == 1, "follow-notification-jump-filters-b");
                    await store.SetTaskChecksAsync([config.Id], false); await vm.Follow.RefreshAsync();
                    Check(vm.Follow.Rows.All(r => r.State == "父任务已暂停"), "follow-parent-stop-visible");
                    vm.SelectedTab = 1; var frozenIds = vm.Transactions.Rows.Select(r => r.Id).ToArray();
                    await Run(vm.StartTaskCommand, first);
                    var freshHash = new string('d', 64);
                    await store.CommitAsync(config, new(101, "h101", "h100", now + 20000,
                        [new("manual-fresh", config.Id, 101, "h101", freshHash, 0, address, recipient, "1000000", now + 20000)]), default);
                    await Task.Delay(5500);
                    Check(frozenIds.SequenceEqual(vm.Transactions.Rows.Select(r => r.Id)), "monitor-timer-does-not-refresh-transactions");
                    await Run(vm.Transactions.LatestCommand);
                    Check(vm.Transactions.Rows.Any(r => r.Hash == freshHash), "explicit-latest-fetches-new-local-record");
                    await Run(vm.Transactions.ResetCommand);
                    Check(!vm.Transactions.HasLoaded && vm.Transactions.Rows.Count == 0, "reset-clears-without-fetch");
                    await Run(vm.StopCommand);
                    var taskCountBeforeAutoC = store.Configs().Count;
                    await SeedQuietAsync(store, config, recipient, now);
                    Check(store.Configs().Count == taskCountBeforeAutoC && vm.Monitors.Count == taskCountBeforeAutoC, "auto-c-does-not-add-workbench-tasks");
                    Check(!store.Configs().Any(c => c.Address == TronAddress.FromHex("41" + new string('3', 40))), "c-observation-requires-no-workbench-c-registration");
                    await vm.Follow.ShowAsync(config.Id, recipient);
                    followDeadline = DateTime.UtcNow.AddSeconds(3);
                    while ((vm.Follow.Paths.Count == 0 || !vm.Follow.Paths[0].Observation.Contains("未见C转出")) && DateTime.UtcNow < followDeadline) await Task.Delay(20);
                    Check(vm.Follow.Paths.Count == 1 && vm.Follow.Paths[0].Observation.Contains("未见C转出"), "c-observation-quiet-shown-with-deadline");
                    Check(vm.Follow.Details.Contains("B已核验至") && vm.Follow.Details.Contains("C已核验至") && vm.Follow.Details.Contains("核验进度") && vm.Follow.Message.Contains("C观察 5 分钟"), "auto-c-both-coverages-and-progress-visible-in-paths");
                    Check(vm.Follow.Paths[0].BCoverage.Length > 0 && vm.Follow.Paths[0].CCoverage.Length > 0 && vm.Follow.Paths[0].Progress.Length > 0, "completed-observation-exposes-both-coverage-summaries-and-progress");
                    var fixedDeadlineBeforeSettings = vm.Follow.Paths[0].Deadline;
                    var settingsDialog = new FollowSettingsWindow(store.FollowSettings()) { Owner = window };
                    Exception? dialogError = null;
                    _ = settingsDialog.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            var panel = (System.Windows.Controls.StackPanel)((System.Windows.Controls.ScrollViewer)settingsDialog.Content).Content;
                            var save = panel.Children.OfType<System.Windows.Controls.Button>().Single();
                            Check(panel.Children.OfType<System.Windows.Controls.TextBox>().Count() == 5, "follow-settings-independent-c-duration-and-queue-fields");
                            Check(panel.Children.OfType<System.Windows.Controls.TextBlock>().Any(t => t.Text.Contains("无需逐个登记地址")), "follow-settings-explains-no-address-configuration");
                            var minutes = panel.Children.OfType<System.Windows.Controls.TextBox>().Single(t => t.Name == "FirstHopMinutesInput");
                            var cMinutes = panel.Children.OfType<System.Windows.Controls.TextBox>().Single(t => t.Name == "CObservationMinutesInput");
                            Check(cMinutes.Text == "5", "c-observation-duration-defaults-to-five-minutes");
                            Check(panel.Children.OfType<System.Windows.Controls.TextBlock>().Any(t => t.Text.Contains("分钟")), "follow-window-label-is-minutes");
                            var presets = panel.Children.OfType<System.Windows.Controls.WrapPanel>().Single(p => p.Name == "FirstHopMinutePresets");
                            presets.Children.OfType<System.Windows.Controls.Button>().Single(b => (string)b.Content == "5 分钟").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                            Check(minutes.Text == "5", "follow-minute-preset-fills-five-without-saving");
                            var cPresets = panel.Children.OfType<System.Windows.Controls.WrapPanel>().Single(p => p.Name == "CObservationMinutePresets");
                            Check(cPresets.Children.OfType<System.Windows.Controls.Button>().Select(b => (string)b.Content).SequenceEqual(new[] { "1 分钟", "3 分钟", "5 分钟", "10 分钟", "15 分钟", "30 分钟" }), "c-observation-duration-presets");
                            cMinutes.Text = "1441";
                            save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                            Check(settingsDialog.IsVisible && settingsDialog.Options == null, "c-observation-duration-range-error-keeps-dialog-open");
                            cPresets.Children.OfType<System.Windows.Controls.Button>().Single(b => (string)b.Content == "3 分钟").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                            Check(cMinutes.Text == "3" && minutes.Text == "5", "c-duration-preset-does-not-change-first-hop-duration");
                            save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                        }
                        catch (Exception ex) { dialogError = ex; settingsDialog.Close(); }
                    }));
                    var saved = settingsDialog.ShowDialog(); if (dialogError != null) throw dialogError;
                    Check(saved == true && settingsDialog.Options is { } savedOptions && (savedOptions with { WindowMinutes = store.FollowSettings().WindowMinutes, CObservationMinutes = store.FollowSettings().CObservationMinutes }) == store.FollowSettings(), "follow-settings-preserves-queue-and-enable-policy");
                    Check(settingsDialog.Options?.WindowMinutes == 5, "follow-window-accepts-five-minutes");
                    Check(settingsDialog.Options?.CObservationMinutes == 3, "c-observation-duration-saves-independently");
                    await store.SaveFollowSettingsAsync(settingsDialog.Options!); await vm.Follow.RefreshAsync();
                    followDeadline = DateTime.UtcNow.AddSeconds(3);
                    while (vm.Follow.Paths.Count == 0 && DateTime.UtcNow < followDeadline) await Task.Delay(20);
                    Check(vm.Follow.Paths.Single().Deadline == fixedDeadlineBeforeSettings && vm.Follow.Message.Contains("C观察 3 分钟"), "duration-change-keeps-existing-observation-deadline-and-updates-new-default");
                    for (var poll = 0; poll < 10 && !vm.Notifications.IsPriority; poll++) await vm.Notifications.PollAsync();
                    Check(vm.Notifications.IsPriority && vm.Notifications.Banner.Contains("未见C转出"), "c-observation-priority-banner");
                    Check(vm.Notifications.Rows.All(r => r.Kind != "CObservation"), "off-tab-banner-arrives-without-reloading-grid");
                    vm.SelectedTab = ShellTabs.Notifications;
                    await vm.Notifications.RefreshAsync();
                    vm.Notifications.Selected = vm.Notifications.Rows.Single(r => r.Kind == "CObservation");
                    Check(vm.Notifications.Selected.Category == "规则观察" && vm.Notifications.Details.Contains("不是新转账"), "observation-not-misrepresented-as-transfer");
                    await Run(vm.ViewAlertFollowCommand);
                    followDeadline = DateTime.UtcNow.AddSeconds(3);
                    while (vm.Follow.SelectedPath?.SecondHash != vm.Notifications.Selected.Hash && DateTime.UtcNow < followDeadline) await Task.Delay(20);
                    Check(vm.Follow.Rows.Count == 1 && vm.Follow.SelectedPath?.SecondHash == vm.Notifications.Selected.Hash, "observation-notification-focuses-exact-linked-transfer");
                    var bWork = store.FollowWork(now).Single(w => w.Config.Address == recipient); var bScope = store.AddressScope(bWork.ScopeId);
                    var lateWindow = new AddressWindow(bScope.Id, bWork.Config, bScope.StartUtc, now + 301000, 400, "h400", null);
                    await store.BeginAddressWindowAsync(lateWindow, default);
                    var divertedHash = new string('c', 64); var destination = TronAddress.FromHex("41" + new string('4', 40));
                    await store.CommitAddressPageAsync(lateWindow, new([new($"{bWork.Config.Id}:{divertedHash}:0", bWork.Config.Id, 150, "h150", divertedHash, 0, recipient, destination, "1", now + 100000, 0)], null, 1), default);
                    await store.EvaluateCObservationsAsync(default, now + 301002); await vm.Follow.RefreshAsync();
                    followDeadline = DateTime.UtcNow.AddSeconds(3);
                    var originalC = TronAddress.FromHex("41" + new string('3', 40));
                    while ((!vm.Follow.Paths.Any(r => r.C == originalC && r.Observation.Contains("放弃")) || !vm.Follow.Paths.Any(r => r.C == destination && r.Observation.Contains("放弃"))) && DateTime.UtcNow < followDeadline) await Task.Delay(20);
                    Check(vm.Follow.Paths.Any(r => r.C == originalC && r.Observation.Contains("放弃") && r.ReasonHash == divertedHash && r.ReasonAddress == destination), "b-diversion-abandons-original-c-and-retains-evidence");
                    Check(vm.Follow.Paths.Any(r => r.C == destination && r.Observation.Contains("放弃") && r.ReasonHash == divertedHash), "b-diversion-also-labels-new-c-as-abandoned");
                    Check(store.FollowTargets().Where(r => r.B == recipient).All(r => r.State.Contains("放弃") && r.Error.Contains(divertedHash)), "b-diversion-abandons-applicable-first-hop-links-with-reason");
                    Check(!store.FollowWork(now + 301002).Any(w => w.Config.Address == recipient), "abandoned-chain-stops-b-query");
                    Check(!store.AutomaticCWork(now + 301002).Any(w => w.Config.Address == originalC || w.Config.Address == destination), "abandoned-chain-stops-original-and-new-c-query");
                    vm.SelectedTab = ShellTabs.Notifications;
                    await vm.Notifications.RefreshAsync();
                    Check(vm.Notifications.Rows.Any(r => r.Kind == "CObservation" && r.Direction.Contains("未见") && r.State.Contains("失效")), "quiet-notification-withdrawn-after-late-evidence");
                    Check(!vm.Notifications.IsPriority && !vm.Notifications.Banner.Contains("未见C转出"), "revoked-quiet-banner-is-withdrawn-before-next-delivery");
                    await store.MarkAlertsReadAsync(vm.Notifications.Rows[0].Id);
                    vm.Notifications.UnreadOnly = true;
                    var filterDeadline = DateTime.UtcNow.AddSeconds(3);
                    while (vm.Notifications.Rows.Any(r => !r.Unread) && DateTime.UtcNow < filterDeadline) await Task.Delay(20);
                    Check(vm.Notifications.Rows.All(r => r.Unread), "unread-filter-applies-without-manual-refresh");
                    vm.Notifications.UnreadOnly = false;
                    filterDeadline = DateTime.UtcNow.AddSeconds(3);
                    while (!vm.Notifications.Rows.Any(r => !r.Unread) && DateTime.UtcNow < filterDeadline) await Task.Delay(20);
                    Check(vm.Notifications.Rows.Any(r => !r.Unread), "clearing-unread-filter-restores-read-records-without-manual-refresh");
                    var ledgerCount = store.SearchTransactions(new(WatchId: "")).Rows.Count;
                    vm.Transactions.ClearViewCommand.Execute(null);
                    Check(!vm.Transactions.HasLoaded && vm.Transactions.Rows.Count == 0 && store.SearchTransactions(new(WatchId: "")).Rows.Count == ledgerCount, "clear-transaction-view-preserves-ledger-and-manual-query");
                    var beforeCancel = store.PreviewCleanup(DataClearScope.AllResults);
                    async Task Cleanup(System.Windows.Input.ICommand command, bool confirm, bool backup)
                    {
                        Exception? interactionError = null; bool handled = false;
                        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
                        timer.Tick += (_, _) =>
                        {
                            var dialog = Application.Current.Windows.OfType<DataMaintenanceWindow>().SingleOrDefault();
                            if (dialog == null) return;
                            timer.Stop(); handled = true;
                            try
                            {
                                var panel = (System.Windows.Controls.StackPanel)((System.Windows.Controls.ScrollViewer)dialog.Content).Content;
                                var checkbox = panel.Children.OfType<System.Windows.Controls.CheckBox>().Single();
                                Check(checkbox.IsChecked == true, "cleanup-backup-default-" + results.Count);
                                Check(panel.Children.OfType<System.Windows.Controls.TextBlock>().Any(t => t.Text.Contains("交易账本保留")), "cleanup-explicit-ledger-preservation-" + results.Count);
                                if (!confirm) { dialog.Close(); return; }
                                checkbox.IsChecked = backup;
                                var actions = panel.Children.OfType<System.Windows.Controls.StackPanel>().Single();
                                actions.Children.OfType<System.Windows.Controls.Button>().Single(b => (string)b.Content == "确认清空").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                            }
                            catch (Exception ex) { interactionError = ex; dialog.Close(); }
                        };
                        timer.Start();
                        try { await Run(command); }
                        finally { timer.Stop(); }
                        if (interactionError != null) throw interactionError;
                        Check(handled, "cleanup-confirmation-was-shown-" + results.Count);
                    }
                    await Cleanup(vm.ClearAllResultsCommand, false, false);
                    Check(beforeCancel == store.PreviewCleanup(DataClearScope.AllResults), "cleanup-cancel-leaves-all-data");
                    await Cleanup(vm.ClearNotificationsCommand, true, false);
                    Check(vm.Notifications.Rows.Count == 0 && vm.Notifications.Badge == "通知 0" && !vm.Notifications.HasBanner, "cleanup-notifications-refreshes-count-and-banner");
                    Check(store.FollowTargets().Count > 0, "notification-cleanup-keeps-tracking");
                    await Run(vm.StartCommand); var wasRunningBeforeCleanup = vm.RunState == "自动运行中";
                    var taskCountBeforeCleanup = store.Configs().Count;
                    await Cleanup(vm.ClearTrackingCommand, true, false);
                    Check(vm.Follow.Rows.Count == 0 && vm.Follow.Paths.Count == 0 && store.FollowTargets().Count == 0, "tracking-cleanup-clears-both-grids-and-database");
                    Check(wasRunningBeforeCleanup && vm.RunState == "自动运行中" && taskCountBeforeCleanup == store.Configs().Count, "tracking-cleanup-restores-running-tasks");
                    await Cleanup(vm.ClearAllResultsCommand, true, true);
                    Check(store.LastCleanup()?.Scope == DataClearScope.AllResults && store.PreviewCleanup(DataClearScope.AllResults).Total == 0 && !vm.CleanupRunning && vm.TaskControlsEnabled, "all-result-cleanup-finishes-and-enables-controls");
                    Check(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(path)!, "backups"), "before-cleanup-*.db").Length == 1 && vm.LastCleanupMessage.Contains("备份") && File.Exists(vm.LastCleanupBackupPath), "cleanup-creates-complete-backup-and-shows-path");
                    Check(store.SearchTransactions(new(WatchId: "")).Rows.Count == ledgerCount && !vm.Transactions.HasLoaded, "all-cleanup-preserves-ledger-and-does-not-fetch-transactions");
                    Check(store.LastCleanup()?.BackupPath == vm.LastCleanupBackupPath, "cleanup-receipt-is-persisted-with-backup-path");
                    await Run(vm.StopCommand);
                    store.ValidateIntegrity();
                    File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "verification.json"), System.Text.Json.JsonSerializer.Serialize(new { Passed = true, Checks = results }));
                }
                catch (Exception ex)
                {
                    Environment.ExitCode = 2;
                    File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "verification.json"), System.Text.Json.JsonSerializer.Serialize(new { Passed = false, Checks = results, Error = ex.GetType().Name + ": " + ex.Message }));
                }
                window.Close(); return;
            }
            if (args.Contains("--observe")) for (var poll = 0; poll < 10 && !vm.Notifications.IsPriority; poll++) await vm.Notifications.PollAsync();
            vm.SelectedTab = args.Contains("--follow") || args.Contains("--observe") ? 2 : args.Contains("--tasks") ? 0 : 1;
            notifier = new DesktopNotificationService(vm.Notifications, () => { window.Activate(); vm.SelectedTab = 4; });
        };
        app.Exit += (_, _) => { notifier?.Dispose(); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); };
        app.Run(window);
    }
    private static async Task SeedFollowAsync(ObserverStore store, MonitorConfig config, string recipient, long time)
    {
        await store.SetSingleTaskRunningAsync(config.Id, true, false);
        await store.DiscoverFollowLinksAsync(default, time);
        await store.DiscoverFollowLinksAsync(default, time);
        var work = store.FollowWork(time).Single(w => w.Config.Address == recipient);
        var scope = store.AddressScope(work.ScopeId);
        var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, time + 10000, 200, "h200", null);
        await store.BeginAddressWindowAsync(window, default);
        var hash = new string('e', 64);
        Transfer second = new($"{work.Config.Id}:{hash}:0", work.Config.Id, 101, "h101", hash, 0, recipient, TronAddress.FromHex("41" + new string('3', 40)), "1234567", time + 1000, 0);
        await store.CommitAddressPageAsync(window, new([second], null, 1), default);
    }
    private static async Task SeedQuietAsync(ObserverStore store, MonitorConfig config, string b, long time)
    {
        await store.SetSingleTaskRunningAsync(config.Id, true, false);
        var c = TronAddress.FromHex("41" + new string('3', 40));
        await store.EvaluateCObservationsAsync(default, time + 2000);
        var cWork = store.AutomaticCWork(time + 2000).Single();
        var cScope = store.AddressScope(cWork.ScopeId);
        var bWork = store.FollowWork(time).Single(w => w.Config.Address == b);
        var deadline = time + 1000 + store.FollowSettings().CObservationMinutes * 60000L;
        foreach (var pair in new[] { (bWork.ScopeId, bWork.Config), (cScope.Id, bWork.Config with { Address = c }) })
        {
            var scope = store.AddressScope(pair.Item1);
            var window = new AddressWindow(scope.Id, pair.Item2, scope.StartUtc, deadline, 400, "h400", null);
            await store.BeginAddressWindowAsync(window, default); await store.CommitAddressPageAsync(window, new([], null, 0), default);
        }
        await store.EvaluateCObservationsAsync(default, deadline + 1);
    }
    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T result) return result;
            if (FindChild<T>(child) is { } nested) return nested;
        }
        return null;
    }
    private sealed class OfflineReader : IChainReader
    {
        public Task<long> GetHeadAsync(MonitorConfig config, CancellationToken token) => throw new InvalidOperationException("模拟实例禁止联网");
        public Task<BlockBatch> ReadBlockAsync(MonitorConfig config, long height, CancellationToken token) => throw new InvalidOperationException("模拟实例禁止联网");
    }
}
