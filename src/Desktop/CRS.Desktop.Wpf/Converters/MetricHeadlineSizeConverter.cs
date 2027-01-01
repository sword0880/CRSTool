using System.Globalization;
using System.Windows.Data;

namespace CRS.DesktopClient.Converters;

/// <summary>按四列指标区实际宽度统一字号，侧栏展开及 DPI 变化后重新排版。</summary>
public sealed class MetricHeadlineSizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is double width && double.IsFinite(width)
            ? Math.Clamp(Math.Floor((width - 128) / 34), 19, 26) : 19d;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
