using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;

namespace Observer.Desktop;

/// <summary>
/// DataGrid 单元格悬停提示：内容为 TextBlock 或字符串时返回其文本；
/// 其他内容（ContentPresenter、CheckBox 等）返回 null，不显示提示。
/// </summary>
public sealed class CellTextConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        TextBlock text => text.Text,
        string text => text,
        _ => null
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException("CellTextConverter 仅用于单向绑定");
}
