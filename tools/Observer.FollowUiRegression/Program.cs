using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Data.Sqlite;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.FollowUiRegression;

internal static partial class Program
{
    [STAThread]
    public static int Main()
    {
        var exit = 1;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try { await VerifyAsync(); exit = 0; }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { SqliteConnection.ClearAllPools(); app.Shutdown(); }
        };
        app.Run();
        return exit;
    }

    private static async Task VerifyAsync()
    {
        await VerifyCursorAsync();
        // Every fixture is local and synthetic; this tool never creates an engine or performs an RPC request.
        var directory = Path.Combine(Path.GetTempPath(), "ObserverFollowUiRegression", Guid.NewGuid().ToString("N"));
        var store = new ObserverStore(Path.Combine(directory, "test.db")); store.Initialize();
        await VerifyTaskTransferHistoryAsync(directory);
#if MONITORING_EDITION
        await VerifyMonitoringPanelsAsync(store, directory);
#endif
        var a = Address('1'); var b = Address('2'); var c1 = Address('3'); var c2 = Address('4');
        var config = new MonitorConfig("follow-ui-fixture", "离线回归任务", Chain.Tron, "https://example.invalid", "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t", a, 6, 100);
        await store.AddAsync(config); await store.SetSingleTaskRunningAsync(config.Id, true, false);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); var firstHash = new string('a', 64);
        Transfer first = new("first", config.Id, 100, "h100", firstHash, 0, a, b, "1000000", now, 0);
        await store.CommitAsync(config, new(100, "h100", "h99", now, [first]), default);
        await store.DiscoverFollowLinksAsync(default, now);
        var work = store.FollowWork(now).Single(); var scope = store.AddressScope(work.ScopeId);
        var window = new AddressWindow(scope.Id, work.Config, scope.StartUtc, now + 10000, 105, "h105", null);
        await store.BeginAddressWindowAsync(window, default);
        var second1 = new string('b', 64); var second2 = new string('c', 64);
        await store.CommitAddressPageAsync(window, new([
            new($"{work.Config.Id}:{second1}:0", work.Config.Id, 101, "h101", second1, 0, b, c1, "1000000", now + 1000, 0),
            new($"{work.Config.Id}:{second2}:0", work.Config.Id, 102, "h102", second2, 0, b, c2, "500000", now + 2000, 0)
        ], null, 2), default);

        var vm = new FollowTrackingViewModel(store); await vm.RefreshAsync();
        Check(vm.Rows.Count == 1 && vm.Paths.Count == 2, "fixture-has-one-parent-and-two-C-paths");
        var firstId = vm.Selected!.Id;
        vm.SelectedPath = vm.Paths.Single(p => p.C == c2);
        var rowBefore = vm.Rows[0]; var pathBefore = vm.SelectedPath;
        var resets = 0;
        vm.Rows.CollectionChanged += CountReset; vm.Paths.CollectionChanged += CountReset;
        void CountReset(object? sender, NotifyCollectionChangedEventArgs args) { if (args.Action == NotifyCollectionChangedAction.Reset) resets++; }

        await vm.RefreshLiveAsync();
        Check(vm.Selected?.Id == firstId && vm.SelectedPath?.C == c2, "live-refresh-retains-parent-and-manually-selected-C");
        Check(ReferenceEquals(rowBefore, vm.Rows[0]) && (pathBefore != vm.SelectedPath || ReferenceEquals(pathBefore, vm.SelectedPath)), "unchanged-rows-retain-object-identity");
        Check(resets == 0, "live-refresh-does-not-reset-either-grid");

        vm.Address = "T1";
        Check(vm.HasPendingFilters, "typing-is-explicitly-pending");
        await vm.RefreshLiveAsync();
        Check(vm.Rows.Count == 1 && vm.SelectedPath?.C == c2 && !vm.Message.Contains("至少"), "partial-draft-does-not-affect-live-results");
        try { await vm.RefreshAsync(); throw new InvalidOperationException("invalid-filter-was-accepted"); }
        catch (FormatException) { }
        await vm.RefreshLiveAsync();
        Check(vm.SelectedPath?.C == c2 && vm.HasPendingFilters, "invalid-search-does-not-replace-applied-filter");
        vm.Address = Address('5'); await vm.RefreshLiveAsync();
        Check(vm.Rows.Count == 1, "valid-unsubmitted-draft-also-does-not-change-results");
        await vm.RefreshAsync();
        Check(vm.Empty && !vm.HasPendingFilters, "manual-search-applies-new-filter");
        vm.Address = ""; await vm.RefreshAsync();

        // More than a page of newer first hops must not switch the operator to another chain.
        var recent = Enumerable.Range(0, 105).Select(i => new Transfer($"new-{i}", config.Id, 101, "h101", (i + 1000).ToString("x64"), i, a, b, "1000000", now + 3000, i)).ToArray();
        await store.CommitAsync(config, new(101, "h101", "h100", now + 3000, recent), default);
        for (var i = 0; i < 3; i++) await store.DiscoverFollowLinksAsync(default, now + 3000);
        resets = 0; await vm.RefreshLiveAsync();
        Check(vm.Rows.Count == 100 && vm.Selected?.Id == firstId && vm.IsPinnedSelection, "off-page-parent-is-pinned-within-100-row-bound");
        Check(vm.SelectionStatus.Contains("固定") && vm.Rows[0].Id == firstId && resets == 0, "fixed-parent-is-explained-without-grid-reset");
        var latestId = store.FollowTargets()[0].Id;
        await ExecuteAsync(vm.LatestCommand);
        Check(vm.Rows.Count == 100 && !vm.IsPinnedSelection && vm.Selected?.Id == latestId && vm.Rows.All(r => r.Id != firstId), "return-to-latest-releases-old-parent");
        var newestPage = vm.Rows.Select(row => row.Id).ToArray();
        await ExecuteAsync(vm.TargetPages.NextCommand);
        var olderPage = vm.Rows.Select(row => row.Id).ToArray();
        Check(vm.TargetPages.Number == 2 && olderPage.Length == 6 && !olderPage.Intersect(newestPage).Any(), "next-target-page-is-disjoint-and-bounded");
        await vm.RefreshLiveAsync();
        Check(vm.Rows.Select(row => row.Id).SequenceEqual(olderPage), "live-refresh-keeps-deep-page");
        await ExecuteAsync(vm.TargetPages.PreviousCommand);
        Check(vm.Rows.Select(row => row.Id).SequenceEqual(newestPage), "previous-target-page-restored");

        await vm.ShowAsync(config.Id, b, firstHash, second2, c2);
        Check(vm.Rows.Count == 1 && vm.SelectedPath?.C == c2, "notification-focus-selects-exact-C");
        Check(vm.HasSelectionNotice && vm.SelectionStatus.Contains("定位"), "notification-focus-exposes-selection-notice");
        await ExecuteAsync(vm.LatestCommand);
        Check(!vm.HasSelectionNotice && vm.Rows.Count == 100, "return-to-latest-clears-notification-selection-notice");
        await vm.ShowAsync(config.Id, b, firstHash, second2, c2);
        vm.SelectedPath = vm.Paths.Single(p => p.C == c1);
        await vm.RefreshLiveAsync();
        Check(vm.SelectedPath?.C == c1, "manual-C-choice-wins-after-notification-focus");
        var pending = vm.RefreshLiveAsync(); vm.InvalidateAfterCleanup(); await pending;
        Check(vm.Rows.Count == 0 && vm.Paths.Count == 0 && vm.Selected == null && vm.SelectedPath == null && !vm.Busy, "cleanup-invalidates-in-flight-results");

        var detailWindow = window with { FromUtc = window.ToUtc, ToUtc = window.ToUtc + 2000, BoundaryHeight = 106, BoundaryHash = "h106" };
        var detailHash = new string('e', 64);
        var moreDetails = Enumerable.Range(0, 105).Select(i => new Transfer($"{work.Config.Id}:{detailHash}:{i}", work.Config.Id, 106, "h106", detailHash,
            i, b, c1, "1", detailWindow.FromUtc + 1000)).ToArray();
        await store.BeginAddressWindowAsync(detailWindow, default);
        await store.CommitAddressPageAsync(detailWindow, new(moreDetails, null, 1), default);
        await vm.ShowAsync(config.Id, b, firstHash);
        var firstDetails = vm.Paths.Select(p => p.EventId).ToArray();
        Check(firstDetails.Length == 100 && vm.PathPages.CanNext, "first-detail-page-bounded");
        await ExecuteAsync(vm.PathPages.NextCommand);
        var lastDetails = vm.Paths.Select(p => p.EventId).ToArray();
        Check(lastDetails.Length == 7 && !lastDetails.Intersect(firstDetails).Any(), "detail-pages-disjoint-even-for-tied-timestamp-and-hash");
        await vm.RefreshLiveAsync();
        Check(vm.Paths.Select(p => p.EventId).SequenceEqual(lastDetails), "deep-detail-page-remains-readable");
        await ExecuteAsync(vm.PathPages.PreviousCommand);
        Check(vm.Paths.Select(p => p.EventId).SequenceEqual(firstDetails), "detail-previous-restores-original-page");

        // Removing a task retains its historical evidence. Removing the evidence must never select a different B.
        await vm.ShowAsync(config.Id, b, firstHash);
        await store.RemoveWatchAsync(config.Id); await vm.RefreshLiveAsync();
        Check(vm.Selected?.Id == firstId, "removed-task-retains-selected-historical-chain");
        await store.ClearResultsAsync(DataClearScope.Tracking); await vm.RefreshLiveAsync(); await vm.RefreshLiveAsync();
        Check(vm.Selected == null && vm.Paths.Count == 0 && vm.SelectionStatus.Contains("删除"), "deleted-parent-does-not-jump-to-another-chain");
        Check(vm.HasSelectionNotice && vm.LatestCommand.CanExecute(null), "deleted-parent-keeps-return-to-latest-visible-and-available");
        Console.WriteLine($"PASS: follow UI stability regression; fixture {directory}");
    }

    private static async Task VerifyCursorAsync()
    {
        var rows = Enumerable.Range(1, 122).Reverse().Select(i => (long)i + 3000000000).ToList();
        bool fail = false, delay = false;
        var delayed = new TaskCompletionSource<IReadOnlyList<long>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = 0; var calls = 0;
        var pages = new CursorList<long, long>(long.MaxValue, (key, take, ct) =>
        {
            calls++;
            Check(take == 51, "limit-includes-one-sentinel");
            if (delay) return delayed.Task;
            if (fail) throw new IOException("fixture");
            return Task.FromResult<IReadOnlyList<long>>(rows.Where(x => x < key).Take(take).ToArray());
        }, id => id, _ => errors++);
        await pages.RefreshAsync();
        var first = pages.Rows;
        Check(first.Count == 50 && pages.CanNext && !pages.CanPrevious, "initial-page");
        rows.Insert(0, 4000000000);
        await pages.NextAsync();
        var second = pages.Rows;
        Check(second.Count == 50 && !first.Intersect(second).Any() && first[^1] == second[0] + 1, "seek-survives-insert");
        var priorCalls = calls; await pages.RefreshFirstIfIdleAsync();
        Check(priorCalls == calls, "deep-page-timer-does-no-work");
        fail = true; await pages.NextAsync(); fail = false;
        Check(ReferenceEquals(second, pages.Rows) && pages.CanNext && errors == 1, "failed-read-keeps-page-and-cursor");
        await pages.NextAsync();
        Check(pages.Rows.Count == 22 && !pages.CanNext && pages.CanPrevious, "last-page-is-bounded");
        await pages.PreviousAsync();
        Check(second.SequenceEqual(pages.Rows), "previous-key-returns-same-page");
        delay = true; var stale = pages.NextAsync(); pages.Cancel(); delay = false;
        await pages.FirstAsync(); delayed.SetResult([17L]); await stale;
        Check(pages.Rows[0] == 4000000000 && !pages.CanPrevious && pages.Rows.Count == 50, "cancelled-result-cannot-replace-new-page");
    }
    private static string Address(char digit) => TronAddress.FromHex("41" + new string(digit, 40));
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS: {name}");
    }
    private static async Task ExecuteAsync(ICommand command)
    {
        command.Execute(null);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!command.CanExecute(null) && DateTime.UtcNow < deadline) await Task.Delay(10);
        if (!command.CanExecute(null)) throw new TimeoutException("follow-ui-command-completion");
    }
}
