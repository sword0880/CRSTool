using System.Windows.Controls;
using System.Windows;
using System.Windows.Input;
namespace CRS.Plugins.NationalTeamWatch.Presentation;
/// <summary>加载插件XAML并绑定模型，视图不执行解析、计算或数据库操作。</summary>
public partial class EtfPage : UserControl
{
    public EtfPage(EtfViewModel viewModel, bool loadOnStart=true)
    {
        InitializeComponent();DataContext=viewModel;
        if(loadOnStart)Loaded+=async(_,_)=>await viewModel.EnsureInitializedAsync();
    }
    private void OnComparisonMouseMove(object sender,MouseEventArgs e)
    {
        if(sender is not LiveChartsCore.SkiaSharpView.WPF.CartesianChart chart || DataContext is not EtfViewModel model)return;
        var point=e.GetPosition(chart);
        if(point.X<model.ComparisonMargin.Left || point.X>chart.ActualWidth-model.ComparisonMargin.Right){model.ClearComparisonHover();return;}
        var data=chart.ScalePixelsToData(new LiveChartsCore.Drawing.LvcPointD(point.X,point.Y));
        model.HoverComparisonAt(data.X);
    }
    private void OnComparisonMouseLeave(object sender,MouseEventArgs e)
    {
        if(DataContext is EtfViewModel model)model.ClearComparisonHover();
    }
    private void OnEditConfiguration(object sender,RoutedEventArgs e)=>ConfigurationEditor.BringIntoView();
    private void OnConfigurationDoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(e.OriginalSource is DependencyObject origin && ItemsControl.ContainerFromElement(ConfigurationGrid,origin) is DataGridRow)ConfigurationEditor.BringIntoView();
    }
}

/// <summary>只改变单元格显示，保留原始字符串用于排序、核对和导出。</summary>
public sealed class EtfCellConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value,Type targetType,object parameter,System.Globalization.CultureInfo culture)
    {
        if(value is not string text)return value;
        if(parameter is "Shares")
        {
            // 协议使用不随地区变化的小数点，原样保留精度，避免大份额截位。
            var integer=text.Split('.')[0];
            if(integer.Length<4||!integer.All(char.IsAsciiDigit))return text;
            for(var index=integer.Length-3;index>0;index-=3)text=text.Insert(index,",");
            return text;
        }
        return text switch
        {
            "Accepted"=>"已采纳", "Unreviewed"=>"待审核", "Rejected"=>"已拒绝",
            "Pending"=>"待处理", "Superseded"=>"已替代",
            "AcceptedFactVerified"=>"份额事实已核验", "QualityReviewRequired"=>"需要质量复核",
            "NoObservationReturned"=>"未返回观测值", "SourceRequestFailed"=>"来源请求失败", _=>text
        };
    }
    public object ConvertBack(object value,Type targetType,object parameter,System.Globalization.CultureInfo culture)=>throw new NotSupportedException();
}
