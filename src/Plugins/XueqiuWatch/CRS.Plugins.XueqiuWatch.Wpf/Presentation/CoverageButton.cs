using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace CRS.Plugins.XueqiuWatch.Wpf;

internal sealed class CoverageButton : Button
{
    private readonly Ellipse signal = new() { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };

    public CoverageButton()
    {
        MinHeight = 28;
        Padding = new(8, 2, 8, 2);
        VerticalAlignment = VerticalAlignment.Center;
        SetResourceReference(StyleProperty, "UiGhostButton");
        var title = new TextBlock { Text = "采集状态", FontSize = 12, Margin = new(5, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "BrandTextHintBrush");
        Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { signal, title } };
        Update("暂无检查");
    }

    internal void Update(string summary, bool warning = false, bool normal = false)
    {
        signal.SetResourceReference(Shape.FillProperty, warning ? "BrandStatusWarningBrush" :
            normal ? "BrandStatusSuccessBrush" : "BrandStatusInfoBrush");
        ToolTip = $"打开采集监控（北京时间）\n{summary}";
        AutomationProperties.SetName(this, $"打开采集监控，{summary}");
    }
}
