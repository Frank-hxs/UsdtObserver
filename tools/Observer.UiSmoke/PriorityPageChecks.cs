using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using Observer.Core;
using Observer.Desktop;
using Observer.Infrastructure;

namespace Observer.UiSmoke;

internal static partial class Program
{
    private static async Task VerifyPriorityPageAsync(ShellViewModel vm, MainWindow window, ObserverStore store,
        string b, long firstTime, string database, bool preview)
    {
        var checks = new List<string>();
        try
        {
            var tabs = FindChild<TabControl>(window) ?? throw new InvalidOperationException("缺少主导航");
            var entry = tabs.Items.OfType<TabItem>().Single(item => item.Header?.ToString()?.Contains("重点观察") == true);
            entry.IsSelected = true;
            var page = vm.PriorityObservations;
            await WaitUntilAsync(() => page.Rows.Count == 1);
            var row = page.Rows[0];
            Check(vm.SelectedTab == ShellTabs.Priority && row.WindowMinutes == 5 && row.B == b, "navigation-shows-completed-five-minute-dual-quiet-result");
            Check(!vm.Transactions.HasLoaded && vm.Transactions.Rows.Count == 0, "priority-page-leaves-public-transactions-unqueried");
            if (preview) return;

            page.Watch = "second";
            await WaitUntilAsync(() => page.Empty);
            Check(page.Rows.Count == 0 && page.Selected == null, "task-filter-clears-previous-results-and-details");
            page.Watch = row.WatchId;
            await WaitUntilAsync(() => !page.IsLoading && page.Rows.Count == 1);
            page.WindowFilter = 0;
            await WaitUntilAsync(() => !page.IsLoading);
            Check(page.WindowMinutes == null && page.Rows[0].WindowMinutes == 5, "all-windows-filter-displays-the-original-duration");

            page.Selected = row;
            await page.RefreshAsync();
            Check(page.Selected?.ObservationId == row.ObservationId, "refresh-preserves-selected-observation");
            page.ShowPathCommand.Execute(null);
            await WaitUntilAsync(() => vm.SelectedTab == 2 && vm.Follow.SelectedPath?.SecondHash == row.SecondHash);
            Check(vm.Follow.Selected?.FirstHash == row.FirstHash && vm.Follow.SelectedPath?.C == row.C, "row-opens-matching-first-and-second-hop");
            entry.IsSelected = true;
            await page.RefreshAsync();

            // Publish a late, positive B→same-C transfer in the original five-minute window.
            var bWork = store.FollowWork(firstTime).Single(work => work.Config.Address == b);
            var scope = store.AddressScope(bWork.ScopeId);
            var windowEnd = firstTime + 301000;
            var evidence = new AddressWindow(scope.Id, bWork.Config, scope.StartUtc, windowEnd, 400, "h400", null);
            var hash = new string('a', 64);
            var outgoing = new Transfer($"{bWork.Config.Id}:{hash}:0", bWork.Config.Id, 150, "h150", hash, 0, b, row.C, "1", firstTime + 120000, 0);
            await store.BeginAddressWindowAsync(evidence, default);
            await store.CommitAddressPageAsync(evidence, new([outgoing], null, 1), default);
            await WaitUntilAsync(() => !page.IsLoading && page.Rows.All(item => item.ObservationId != row.ObservationId));
            Check(page.Rows.All(item => item.ObservationId != row.ObservationId) && page.Selected?.ObservationId != row.ObservationId,
                "late-repeat-payment-to-same-C-withdraws-row-and-details");
            Check(store.Configs().Count == 2 && !vm.Transactions.HasLoaded, "priority-page-keeps-workbench-and-manual-transaction-scope");
            WriteResult(true, null);
        }
        catch (Exception ex)
        {
            Environment.ExitCode = 2;
            WriteResult(false, ex.ToString());
        }
        window.Close();

        void Check(bool valid, string check)
        {
            if (!valid) throw new InvalidDataException(check);
            checks.Add(check);
        }
        void WriteResult(bool passed, string? error) => File.WriteAllText(Path.Combine(Path.GetDirectoryName(database)!, "priority-verification.json"),
            JsonSerializer.Serialize(new { Passed = passed, Checks = checks, Error = error }));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow.AddSeconds(8);
        while (!condition())
        {
            if (DateTime.UtcNow >= timeout) throw new TimeoutException("重点观察页面未及时完成加载或定位");
            await Task.Delay(20);
        }
    }
}
