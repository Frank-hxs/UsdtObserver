using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Observer.Core;

namespace Observer.Desktop;

public partial class DisbursementView : UserControl
{
    public DisbursementView() => InitializeComponent();
}

public sealed class DisbursementLocalTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is long timestamp && timestamp > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", culture)
            : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class DisbursementStateBrushConverter : IValueConverter
{
    private static readonly Brush Ok = new SolidColorBrush(Color.FromRgb(0x67, 0xE8, 0xC3));
    private static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(0xF4, 0xC7, 0x7B));
    private static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(0xFF, 0xB4, 0xB4));
    private static readonly Brush Idle = new SolidColorBrush(Color.FromRgb(0xA9, 0xB7, 0xCB));

    static DisbursementStateBrushConverter()
    {
        Ok.Freeze(); Warn.Freeze(); Bad.Freeze(); Idle.Freeze();
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is DisbursementState state ? state switch
    {
        DisbursementState.Completed => Ok,
        DisbursementState.AwaitingConfirmation or DisbursementState.Paying or DisbursementState.FirstPending
            or DisbursementState.SecondPending => Warn,
        DisbursementState.Unmatched or DisbursementState.InsufficientFunds or DisbursementState.FeeShortage or DisbursementState.Failed
            or DisbursementState.ManualReview => Bad,
        _ => Idle
    } : Idle;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
