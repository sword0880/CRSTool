using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace CRS.DesktopClient.Services;

/// <summary>品牌栏和插件以导航控件的实际宽度为唯一布局依据。</summary>
public sealed class PaneInsetConverter : IValueConverter
{
    public object Convert(object value, Type type, object parameter, CultureInfo culture) =>
        value is double width ? new Thickness(width, 0, 0, 0) : DependencyProperty.UnsetValue;

    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
