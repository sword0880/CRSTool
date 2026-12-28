using System.Windows;
using System.Windows.Controls;

namespace CRS.Plugins.XueqiuWatch.Wpf;

// 两个清单共用设置页的忙碌、关闭保护和错误反馈。仅单条编辑或确认才打开对话框。
internal abstract class DirectoryPanel(Func<Func<Task>, Task> run, Action changed) : UserControl
{
    protected void NotifyChanged() => changed();
    protected Task WithFeedbackAsync(Func<Task> action, CancellationToken lifetime) =>
        lifetime.IsCancellationRequested ? Task.CompletedTask : run(action);

    protected static Button Action(string label, Action handler)
    {
        var button = new Button { Content = label, Margin = new(6, 0, 0, 0) };
        button.SetResourceReference(StyleProperty, "UiSecondaryButton");
        button.Click += (_, _) => handler();
        return button;
    }

    protected static Button AsyncAction(string label, Func<Task> handler) =>
        Action(label, async () => await handler());

    protected static TextBlock Heading(string text)
    {
        var title = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(StyleProperty, "UiSectionTitle");
        return title;
    }
}
