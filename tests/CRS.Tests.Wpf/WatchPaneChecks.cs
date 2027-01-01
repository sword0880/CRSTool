using System.IO;
using CRS.Plugins.XueqiuWatch.Core;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static class WatchPaneChecks
{
    private static async Task InspectSettings(Assembly assembly, object client, string directory)
    {
        var type = assembly.GetType("CRS.Xueqiu.Settings.WatchSettingsWindow", true)!;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var settings = (Window)Activator.CreateInstance(type,flags,null,
            [null,client,new CancellationToken(true),"港股",true],null)!;
        ((Panel)settings.Content).Background = (Brush)settings.FindResource("BrandCanvasBrush");
        settings.Opacity=0;
        settings.ShowActivated=false;
        settings.Show();
        settings.UpdateLayout();
        var list=(DataGrid)settings.FindName("ManageList");
        var manage=(FrameworkElement)settings.FindName("PortfolioManager");
        if(!manage.IsVisible) throw new Exception("组合管理未显示");
        var testRows=Enumerable.Range(0,1000).Select(i=>new PortfolioHeader($"ZH{i:D6}",Guid.NewGuid(),
            $"合成组合 {i}","示例主理人","已暂停",Group:"分组")).ToArray();
        var field=type.GetField("managed",flags)!;
        var filter=type.GetMethod("FilterManaged",flags)!;
        foreach(var n in new[]{10,100,1000})
        {
            field.SetValue(settings,testRows[..n]);
            filter.Invoke(settings,null);
            settings.UpdateLayout();
            if(list.Items.Count!=n || !list.EnableRowVirtualization || list.ActualHeight<=207 ||
                list.ItemContainerGenerator.ContainerFromIndex(999)!=null)
                throw new Exception($"组合表格滚动与高度异常 {list.Items.Count} {list.ActualHeight}");
        }
        list.SelectedItems.Add(testRows[0]);
        list.SelectedItems.Add(testRows[1]);
        type.GetMethod("MergeManaged",flags)!.Invoke(settings,[testRows[1] with{Group="新分组",State="预览"},true]);
        if(list.SelectedItems.Count!=2 || ((PortfolioHeader)list.Items[1]).Group!="新分组")
            throw new Exception("合并单条回执丢失多选或更改");
        var confirm=(Button)settings.FindName("ConfirmSelected");
        var count=(TextBlock)settings.FindName("ManageCount");
        if(!confirm.IsEnabled || !count.Text.Contains("可跟踪 1")) throw new Exception("混合状态确认数错误");
        var originalSize=new Size(settings.Width,settings.Height);
        settings.Width=settings.MinWidth;
        settings.Height=settings.MinHeight;
        await WorkspaceWindowChecks.CheckCompactDpiAsync(settings,directory,"mixed-selection",()=>
        {
            var label=new TextBlock { Text=count.Text, FontFamily=count.FontFamily,
                FontSize=count.FontSize, FontWeight=count.FontWeight };
            label.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
            if(label.DesiredSize.Width>count.ActualWidth+1 || !count.Text.Contains("可跟踪 1") ||
                list.SelectedItems.Count!=2 || !confirm.IsEnabled || list.ActualHeight<150)
                throw new Exception($"组合选择摘要或列表异常，摘要需要 {label.DesiredSize.Width}，实际 {count.ActualWidth}");
        });
        settings.Width=originalSize.Width;
        settings.Height=originalSize.Height;
        await settings.Dispatcher.InvokeAsync(()=>{}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        settings.UpdateLayout();
        type.GetMethod("MergeManaged",flags)!.Invoke(settings,[testRows[1] with{State="跟踪中"},false]);
        filter.Invoke(settings,null);
        if(confirm.IsEnabled || list.SelectedItems.Count!=2) throw new Exception("回执后允许重复确认或丢失选择");
        var search=(TextBox)settings.FindName("ManageSearch");
        search.Text="ZH000001";
        if(list.Items.Count!=1 || list.SelectedItems.Count!=1) throw new Exception("筛选后仍操作不可见项");
        search.Text="";
        settings.UpdateLayout();
        var normal=list.ActualHeight;
        Console.WriteLine($"默认表格高度 {normal}");
        foreach(var height in new[]{540,900})
        {
            settings.Height=height;
            settings.Width=height==540?780:1200;
            settings.Dispatcher.Invoke(()=>{}, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            settings.UpdateLayout();
            if(list.Columns.Any(c=>c.ActualWidth<78) || list.ActualHeight<150 ||
                list.ItemContainerGenerator.ContainerFromIndex(3) is not DataGridRow)
                throw new Exception("最小窗口表格列或可见行不足");
            var image=new RenderTargetBitmap((int)settings.ActualWidth,(int)settings.ActualHeight,96,96,PixelFormats.Pbgra32);
            image.Render((Visual)settings.Content);
            var png=new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file=File.Create(Path.Combine(directory,$"manage-{height}.png"));
            png.Save(file);
            Console.WriteLine($"组合管理 {height} 表格高度 {list.ActualHeight}");
            if(height==900 && list.ActualHeight<=normal) throw new Exception("组合列表未随窗体拉伸");
        }
        list.ScrollIntoView(testRows[^1]);
        settings.UpdateLayout();
        if(list.ItemContainerGenerator.ContainerFromIndex(999) is not DataGridRow)
            throw new Exception("未能滚动到第 1000 个组合");
        CheckEditor(assembly,settings,testRows[0]);
        settings.Close();
    }

    private static void CheckEditor(Assembly assembly, Window owner, PortfolioHeader source)
    {
        var type=assembly.GetType("CRS.Plugins.XueqiuWatch.Wpf.PortfolioSettingsEditor",true)!;
        foreach(var state in new[]{"已暂停","已归档"})
        {
            var row=source with{State=state};
            var editor=(Window)Activator.CreateInstance(type,BindingFlags.Instance|BindingFlags.NonPublic,
                null,[owner,"编辑组合",new[]{"分组"},row,false,"保存"],null)!;
            editor.Opacity=0;
            editor.ShowActivated=false;
            editor.Show();
            var fields=WatchEditorChecks.Elements<ScrollViewer>(editor).Select(s=>s.Content).OfType<StackPanel>().Single();
            var text=fields.Children.OfType<TextBox>().ToArray();
            var editable=fields.Children.OfType<ComboBox>().Single().IsEnabled;
            var pin=fields.Children.OfType<CheckBox>().Single();
            var buttons=WatchEditorChecks.Elements<WrapPanel>(editor).Single().Children.OfType<Button>().ToList();
            if(text.Length!=4 || text.Any(x=>!x.IsReadOnly) || text[0].Text!=source.Symbol ||
                editable!=(state!="已归档") || pin.IsEnabled!=editable || buttons.Count!=(editable?2:1) ||
                !buttons[0].IsCancel)
                throw new Exception("组合编辑身份字段、归档只读状态或取消操作错误");
            editor.Close();
        }
    }

    internal static async Task RunAsync(string assemblyPath, string directory)
    {
        // 使用真实的插件视图。预检窗口不加载业务，已取消的会话也不能发出任何请求。
        var assembly = Assembly.LoadFrom(Path.GetFullPath(assemblyPath));
        Type PluginType(string name) => assembly.GetType("CRS.Plugins.XueqiuWatch.Wpf." + name, true)!;
        var client = Activator.CreateInstance(PluginType("WorkerWatchClient"), true);
        var page = (UserControl)Activator.CreateInstance(PluginType("WatchPage"),
            BindingFlags.Instance | BindingFlags.NonPublic, null, [client, new CancellationToken(true)], null)!;
        var factory=(Func<string,Action,FrameworkElement>)page.Resources["CRS.StockMentions.Create.v1"];
        var snapshot=System.Text.Json.JsonSerializer.Serialize(new
        {
            Market="HK",Code="HK.00700",RunId="demo",From="2025-01-01",AsOf="2025-01-30",Days=30,
            Rows=new[]{"2025-01-30T15:59:59Z","2025-01-30T16:00:00Z"}.Select(t=>new
            {Account="123456",Author="合成",Time=t,Kind="提及",Text="样本",Url="https://xueqiu.com/123456/987654"})
        });
        var livePage=(UserControl)Activator.CreateInstance(PluginType("WatchPage"),
            BindingFlags.Instance | BindingFlags.NonPublic,null,[client,CancellationToken.None],null)!;
        var actual=(Func<string,Action,FrameworkElement>)livePage.Resources["CRS.StockMentions.Create.v1"];
        var historicalDetail=(DockPanel)actual(snapshot,()=>{});
        var posts=historicalDetail.Children.OfType<ListBox>().Single();
        if(posts.Items.Count!=1) throw new Exception("历史观点未按北京截止日裁剪");
        ((Action<string>)livePage.Resources["CRS.StockMentions.Live.v1"])(snapshot);
        if(((TextBox)livePage.FindName("StockSearch")).Text!="00700" ||
            ((TabControl)livePage.FindName("MarketTabs")).SelectedIndex!=1)
            throw new Exception("独立观点追踪未保留市场和代码");
        try{factory(snapshot,()=>{}); throw new Exception("已释放会话仍可打开原帖");}
        catch(OperationCanceledException){}
        var window = new Window { Width=1100, Height=720, ShowActivated=false, ShowInTaskbar=false, Opacity=0, Content=page };
        window.Show();
        page.IsEnabled = true;
        Directory.CreateDirectory(directory);
        T Get<T>(string name) where T:class => (T)page.FindName(name);
        void Snapshot(string name)
        {
            window.UpdateLayout();
            var image = new RenderTargetBitmap((int)page.ActualWidth,(int)page.ActualHeight,96,96,PixelFormats.Pbgra32);
            image.Render(page);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(directory,name+".png"));
            png.Save(file);
        }
        foreach (var kind in new[] { "Stock", "Portfolio" })
        {
            if (kind=="Portfolio")
            {
                Get<TabControl>("ViewTabs").SelectedItem=Get<TabItem>("PortfolioTab");
                Get<Grid>("StockView").Visibility=Visibility.Collapsed;
                Get<Grid>("PortfolioView").Visibility=Visibility.Visible;
            }
            window.UpdateLayout();
            var toggle = Get<Button>("Toggle"+kind+"sButton");
            var content = Get<FrameworkElement>(kind+"PaneContent");
            var search = Get<TextBox>(kind+"Search");
            var detail = Get<FrameworkElement>(kind=="Stock" ? "DetailPane" : "PortfolioPane");
            search.Text="合成筛选";
            var before=detail.ActualWidth;
            Snapshot(kind+"-open");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Snapshot(kind+"-closed");
            if (content.IsVisible || !toggle.IsVisible || !toggle.Focusable || detail.ActualWidth<=before+100 ||
                !AutomationProperties.GetName(toggle).StartsWith("展开"))
                throw new Exception(kind+" 收起后正文未扩展或缺少入口");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            if (!content.IsVisible || search.Text!="合成筛选" || Math.Abs(detail.ActualWidth-before)>1 ||
                !AutomationProperties.GetName(toggle).StartsWith("收起"))
                throw new Exception(kind+" 展开后丢失筛选或尺寸");
            window.Width=640;
            Snapshot(kind+"-narrow");
            window.Width=1100;
            window.UpdateLayout();
        }
        await InspectSettings(assembly, client!, directory);
        window.Close();
        Console.WriteLine("PASS 两个侧栏展开、收起、宽度、筛选和可访问名称");
    }
}
