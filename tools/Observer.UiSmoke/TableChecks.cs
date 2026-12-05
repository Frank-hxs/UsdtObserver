using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Observer.Core;
using Observer.Desktop;

namespace Observer.UiSmoke;

internal static partial class Program
{
    private static async Task RunTableChecksAsync(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var wallet = new MainWalletViewModel(Path.Combine(outputDirectory, "unregistered"));
        var now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        var first = new MainWalletRow(new(1, Chain.Tron, "T…K7pQ（示例）", "日常收款", false, now));
        var second = new MainWalletRow(new(2, Chain.Tron, "T…r9Vw（示例）", "备用收款", false, now));
        var third = new MainWalletRow(new(3, Chain.Tron, "T…H2Fm（示例）", "对账钱包", false, now));
        first.ApplyBalance("121.92", "68.217383");
        var lastRead = first.BalanceTime;
        first.MarkBalanceUnverified("查询失败");
        second.MarkBalanceUnverified("余额未核实");
        third.ApplyBalance("0", "0");
        wallet.Rows.Add(first);
        wallet.Rows.Add(second);
        wallet.Rows.Add(third);

        var panel = new MainWalletPanel { DataContext = wallet };
        var grid = (DataGrid)panel.FindName("MainWalletList");
        var window = new Window
        {
            Content = panel, Width = 890, Height = 720, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -16000, Top = 0,
            FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 14
        };

        var results = new List<string>();
        void Check(bool good, string name)
        {
            if (!good) throw new InvalidDataException(name);
            results.Add(name);
        }
        async Task LayoutAsync()
        {
            window.UpdateLayout();
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        }
        DataGridColumnHeader Header(DataGridColumn column) =>
            CatalogDescendants<DataGridColumnHeader>(grid).Single(h => h.Column == column);
        static Thumb Handle(DataGridColumnHeader header, string name)
        {
            header.ApplyTemplate();
            return (Thumb)header.Template.FindName("PART_" + name + "HeaderGripper", header);
        }
        static void Drag(Thumb grip, double delta)
        {
            grip.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            grip.RaiseEvent(new DragDeltaEventArgs(delta, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            grip.RaiseEvent(new DragCompletedEventArgs(delta, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
        }

        try
        {
            window.Show();
            await LayoutAsync();
            Check(first.UsdtBalance == "121.92" && first.TrxBalance == "68.217383" && first.BalanceTime == lastRead
                && first.BalanceStatus.Contains("显示上次结果"), "a failed refresh preserves the previous balances and timestamp");
            Check(second.UsdtBalance == "—" && second.BalanceTime == "—" && second.BalanceStatus == "余额未核实",
                "a failed first query has no invented zero or timestamp");
            Check(third.UsdtBalance == "0" && third.BalanceStatus == "已取得余额", "confirmed zero is shown");
            Check(grid.GridLinesVisibility == DataGridGridLinesVisibility.All && grid.EnableRowVirtualization
                && grid.EnableColumnVirtualization, "gridlines and row and column virtualization are enabled");
            var scroll = CatalogDescendants<ScrollViewer>(grid).First();
            Check(scroll.ScrollableWidth > 0 && grid.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto,
                "wide tables overflow horizontally");

            var col = grid.Columns[0];
            var neighbor = grid.Columns[1];
            double initial = col.ActualWidth, neighborWidth = neighbor.ActualWidth;
            var header = Header(col);
            var right = Handle(header, "Right");
            var left = Handle(Header(neighbor), "Left");
            Check(right.IsVisible && left.IsVisible && right.ActualWidth >= 8 && left.ActualWidth >= 8
                && right.Cursor == Cursors.SizeWE, "the divider can be grabbed from either side");
            var edge = header.InputHitTest(new Point(header.ActualWidth - 4, header.ActualHeight / 2)) as DependencyObject;
            Check(edge != null && (edge == right || right.IsAncestorOf(edge)), "edge hit-testing reaches the resize handle");
            Drag(right, 52);
            await LayoutAsync();
            Check(Math.Abs(col.ActualWidth - initial - 52) < 1 && Math.Abs(neighbor.ActualWidth - neighborWidth) < 1,
                "drag resizes only the chosen column");
            Drag(left, -24);
            await LayoutAsync();
            Check(Math.Abs(col.ActualWidth - initial - 28) < 1, "the next header can resize the same divider");
            right.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
            await LayoutAsync();
            Check(col.Width.IsAuto, "double-click restores content-based width");
            col.Width = new DataGridLength(initial);
            col.SortDirection = ListSortDirection.Ascending;
            Check(((UIElement)header.Template.FindName("SortMark", header)).Visibility == Visibility.Visible, "the sort indicator is visible");
            col.SortDirection = null;

            var last = grid.Columns[^1];
            grid.ScrollIntoView(first, last);
            await LayoutAsync();
            double lastWidth = last.ActualWidth;
            Drag(Handle(Header(last), "Right"), 44);
            await LayoutAsync();
            Check(Math.Abs(last.ActualWidth - lastWidth - 44) < 1, "the last column can be resized after scrolling");
            last.Width = new DataGridLength(lastWidth);
            ((Panel)grid.Parent).Children.Remove(grid);
            grid.DataContext = wallet;
            grid.Margin = new Thickness(0);
            grid.VerticalAlignment = VerticalAlignment.Top;
            window.Content = grid;
            window.Width = grid.Columns.Sum(c => c.ActualWidth) + 20;
            scroll.ScrollToLeftEnd();
            await LayoutAsync();
            var bounds = new Rect(0, 0, grid.ActualWidth, grid.ActualHeight);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width), (int)Math.Ceiling(bounds.Height), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(grid);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var image = File.Create(Path.Combine(outputDirectory, "tables.png"));
            encoder.Save(image);
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(outputDirectory, "table-checks.txt"), string.Join(Environment.NewLine, results.Append("FAIL " + error)));
            throw;
        }
        finally { window.Close(); }
        File.WriteAllLines(Path.Combine(outputDirectory, "table-checks.txt"), results);
    }
}
