using System.Windows;
using System.Windows.Controls;

namespace CRS.Plugins.XueqiuWatch.Wpf;

// 每个分类持有自己的输入，切换分类时不回写，也不重建已填写的表单。
internal abstract class WatchSettingsForm : StackPanel
{
    internal Func<Task> SaveAsync { get; private protected init; } = null!;
    internal Action? Restore { get; private protected init; }
}
