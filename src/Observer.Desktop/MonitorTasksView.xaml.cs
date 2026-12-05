using System.Windows.Controls;
using System.Windows.Input;

namespace Observer.Desktop;

public partial class MonitorTasksView : UserControl
{
    public MonitorTasksView() => InitializeComponent();
    private void TaskRow_RightClick(object sender, MouseButtonEventArgs e)
    {
        // Context actions always target the row under the pointer, independently of checkbox selection.
        if (sender is DataGridRow row) { row.IsSelected = true; row.Focus(); }
    }
}
