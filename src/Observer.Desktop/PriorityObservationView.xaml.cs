using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;

namespace Observer.Desktop;

public partial class PriorityObservationView : UserControl
{
    public PriorityObservationView() => InitializeComponent();
}

public sealed class ObservationLocalTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is long timestamp
            ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp).ToLocalTime().ToString("MM-dd HH:mm:ss", culture)
            : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class ObservationAddressConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string address && address.Length > 14 ? address[..6] + "…" + address[^6..] : value;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
