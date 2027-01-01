using System.Collections;
using System.Windows;
using System.Windows.Controls;
namespace CRS.DesktopClient.Controls;
/// <summary>复用后台底稿投影，不复制业务数据或计算逻辑。</summary>
public partial class ResultTabs : UserControl
{
    public static readonly DependencyProperty SectionsProperty = DependencyProperty.Register(nameof(Sections), typeof(IEnumerable), typeof(ResultTabs));
    public IEnumerable? Sections { get => (IEnumerable?)GetValue(SectionsProperty); set => SetValue(SectionsProperty, value); }
    public ResultTabs()
    {
        InitializeComponent();
        // 空结果异步补入第一张表时，已加载的 TabControl 可能仍没有选中项。
        ((System.Collections.Specialized.INotifyCollectionChanged)ResultSections.Items).CollectionChanged += (_, _) =>
        {
            if (!ResultSections.HasItems || ResultSections.SelectedIndex >= 0) return;
            Dispatcher.InvokeAsync(() =>
            {
                if (ResultSections.HasItems && ResultSections.SelectedIndex < 0)
                    ResultSections.SelectedIndex = 0;
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        };
    }
}
