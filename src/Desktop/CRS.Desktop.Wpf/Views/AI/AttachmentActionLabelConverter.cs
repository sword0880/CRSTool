using System.Globalization;
using System.Windows.Data;

namespace CRS.DesktopClient.Views.AI;

// 不同目录可存在同名附件。只使用列表序号和已展示的文件名，不暴露路径或正文。
public sealed class AttachmentActionLabelConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [int index, string fileName] && index >= 0
            ? $"移除第 {index + 1} 个附件，{fileName}"
            : "移除此附件";

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
