using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;
using CRS.Plugin.Wpf;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using ContextMenu = System.Windows.Controls.ContextMenu;
using TextBlock = System.Windows.Controls.TextBlock;

/// <summary>使用真实窗口及合成工作区，关闭插件和正式服务启动。</summary>
internal static class CompactNavigationChecks
{
    internal static void Run(string directory)
    {
        Exception? failure=null;
        var thread=new Thread(()=>
        {
            var app=new System.Windows.Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary{Theme=Wpf.Ui.Appearance.ApplicationTheme.Light});
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
            foreach(var name in new[]{"BrandPalette","SharedStyles"})
                app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri($"pack://application:,,,/CRS.Desktop.Wpf;component/Styles/{name}.xaml")});
            Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(((SolidColorBrush)app.FindResource("BrandWorkspaceActionBrush")).Color,Wpf.Ui.Appearance.ApplicationTheme.Light);
            var shell=new MainWindow(new ShellViewModel(new FakeUseCases(),new SilentInteraction()), startWorkspace:false, readPane:()=>null, savePane:_=>{});
            shell.IsNavigationExpanded=false;
            var layout=(FrameworkElement)shell.Content;
            var host=shell;
            host.Width=1040;
            host.Height=700;
            var frame = new System.Windows.Threading.DispatcherFrame();
            host.Closed+=(_,_)=>frame.Continue=false;
            Directory.CreateDirectory(directory);
            host.ContentRendered+=async(_,_)=>
            {
                try
                {
                    var records=(NavigationViewItem)shell.FindName("RecordsGroup");
                    var tax=(NavigationViewItem)shell.FindName("TaxGroup");
                    var extensions=(NavigationViewItem)shell.FindName("ExtensionsGroup");
                    var tasks=(NavigationViewItem)shell.FindName("TasksGroup");
                    var toggle=(System.Windows.Controls.Button)shell.FindName("NavigationToggleButton");
                    var pluginSurface=(FrameworkElement)shell.FindName("PluginSurface");
                    var navigation=(NavigationView)shell.FindName("Navigation");
                    var menuItems=navigation.MenuItems.OfType<NavigationViewItem>().ToArray();
                    Check(menuItems.Select(x=>x.Content).SequenceEqual(new[]{"概览","投资账户","投资绩效","导入与记录","税务与报表","我的助手","投资研究","扩展工具","系统管理"}),
                        "我的助手固定在扩展工具上方");
                    Check(menuItems.Where(x=>x.Visibility==Visibility.Visible).Select(x=>x.Content)
                        .SequenceEqual(new[]{"概览","投资账户","投资绩效","导入与记录","税务与报表","我的助手","系统管理"}),"常用一级入口与分类顺序");
                    Check(shell.Navigate("dashboard"), "首次加载概览");
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    host.UpdateLayout();
                    Capture(layout, Path.Combine(directory, "first-compact.png"));
                    double Top(NavigationViewItem item) => item.TranslatePoint(new Point(), navigation).Y;
                    var step = Top(menuItems[2]) - Top(menuItems[1]);
                    Check(step > 0 && !records.IsExpanded && Math.Abs(Top(tax) - Top(records) - step) <= 2,
                        $"首次折叠无隐藏子菜单占位，标准间距 {step}，记录至税务间距 {Top(tax) - Top(records)}");
                    var assistantPanel=(FrameworkElement)typeof(MainWindow).GetField("aiPanel",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(shell)!;
                    var prompt=(System.Windows.Controls.TextBox)assistantPanel.FindName("PromptInput")!;
                    Check(prompt.MinLines==1&&prompt.MaxLines==6&&prompt.AcceptsReturn&&prompt.BorderThickness==new Thickness(0),
                        "助手输入区支持多行扩展并使用无边框组合样式");
                    Check(records.MenuItems.OfType<NavigationViewItem>().Select(x=>x.Content)
                        .SequenceEqual(new[]{"数据导入","导入历史","交易记录"}),"导入历史与数据导入同组");
                    Check(tasks.MenuItems.OfType<NavigationViewItem>().Select(x=>x.Content)
                        .SequenceEqual(new[]{"任务中心"}),"后台任务和服务状态共用一个入口");
                    Check(shell.Navigate("trades"),"原有内置路由可打开");await Task.Delay(200);
                    Check(!shell.IsNavigationExpanded&&records.IsActive&&records.ToolTip?.ToString()=="导入与记录","折叠分类高亮与悬停名称");
                    var initialWidth=layout.ActualWidth;var initialOffset=pluginSurface.Margin.Left;
                    Invoke(tax);await Task.Delay(120);
                    var menu=Menu(shell);
                    Check(menu is {IsOpen:true}&&menu.Tag?.ToString()=="税务与报表"&&menu.Items.Count==5,"分类浮层显示标题和完整子菜单");
                    Check(menu!.Items.OfType<MenuItem>().Select(x=>x.Header)
                        .SequenceEqual(new[]{"税务核算","核对与复核","报表导出","FIFO 明细","汇率管理"}),"税务流程和辅助查询顺序");
                    Check(!shell.IsNavigationExpanded&&layout.ActualWidth==initialWidth&&pluginSurface.Margin.Left==initialOffset,"浮层不展开侧栏或挤动页面");
                    Capture(menu!,Path.Combine(directory,"tax-flyout.png"));
                    Invoke(menu!.Items.OfType<MenuItem>().Single(x=>Equals(x.Header,"汇率管理")));await Task.Delay(120);
                    Check(Menu(shell) is null&&!shell.IsNavigationExpanded&&tax.IsActive&&!records.IsActive,
                        "选择子项后关闭浮层并只高亮当前分类");
                    Check(navigation.SelectedItem is NavigationViewItem {TargetPageType:var type}&&type==MainWindow.PageTypes["rates"],"浮层进入原有页面");
                    Invoke(tax);await Task.Delay(80);menu=Menu(shell)!;
                    Check(menu.Items.OfType<MenuItem>().Single(x=>Equals(x.Header,"汇率管理")).IsChecked,"重新打开浮层标识当前页面");
                    menu.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(host)!,Environment.TickCount,Key.Escape)
                        {RoutedEvent=Keyboard.PreviewKeyDownEvent});
                    Check(Menu(shell) is null&&tax.IsKeyboardFocused,"Esc关闭并恢复分类焦点");
                    Invoke(tax);await Task.Delay(80);var oldMenu=Menu(shell)!;
                    Invoke(records);await Task.Delay(80);
                    Check(!oldMenu.IsOpen&&Menu(shell)?.Tag?.ToString()=="导入与记录"&&tax.IsActive,"切换分类只保留一个浮层且不改变当前页面");
                    Invoke(toggle);await Task.Delay(240);
                    Check(shell.IsNavigationExpanded&&Menu(shell) is null&&tax.IsExpanded,"手动展开关闭浮层并展开当前分类");
                    Invoke(records);await Task.Delay(100);
                    Check(records.IsExpanded&&!tax.IsExpanded&&Menu(shell) is null,"展开态继续使用互斥的内联菜单树");
                    Invoke(toggle);await Task.Delay(240);
                    var down=new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left)
                        {RoutedEvent=UIElement.PreviewMouseLeftButtonDownEvent};
                    records.RaiseEvent(down);
                    var up=new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left)
                        {RoutedEvent=UIElement.PreviewMouseLeftButtonUpEvent};
                    records.RaiseEvent(up);await Task.Delay(80);
                    Check(down.Handled&&up.Handled&&Menu(shell)?.Tag?.ToString()=="导入与记录","鼠标输入由分类浮层接管");
                    Invoke(toggle);await Task.Delay(220);Invoke(toggle);await Task.Delay(220);
                    records.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(host)!,Environment.TickCount,Key.Right)
                        {RoutedEvent=Keyboard.PreviewKeyDownEvent});await Task.Delay(80);
                    Check(Menu(shell)?.Tag?.ToString()=="导入与记录","右方向键可打开分类浮层");
                    // 模拟按插件契约动态添加的入口，原 Click 处理器仍接收同一菜单对象。
                    var dynamicItem=new NavigationViewItem{Content="合成插件页面",Icon=new SymbolIcon{Symbol=SymbolRegular.Apps24}};
                    var opened=0;
                    dynamicItem.Click+=(_,_)=>
                    {
                        opened++;
                        Method("ShowHostedPage").Invoke(shell,[new Border{Child=new TextBlock{Text="合成插件页面"}},"test.dynamic"]);
                    };
                    Method("RegisterNavigationLeaf").Invoke(shell,[dynamicItem]);extensions.MenuItems.Add(dynamicItem);extensions.Visibility=Visibility.Visible;
                    Invoke(extensions);await Task.Delay(80);
                    Check(Menu(shell)?.Items.Count==1,"动态扩展自动出现在分类浮层");
                    Invoke(Menu(shell)!.Items.OfType<MenuItem>().Single());await Task.Delay(80);
                    Check(opened==1&&extensions.IsActive&&!tax.IsActive&&Menu(shell) is null&&pluginSurface.Visibility==Visibility.Visible,
                        "动态菜单沿用原处理器并同步高亮");
                    Check(ActivePlugin(shell)=="test.dynamic","动态插件页面标识用于热更新空闲门禁");
                    Invoke(toggle);await Task.Delay(240);
                    Check(extensions.IsExpanded&&dynamicItem.IsActive&&!tax.IsExpanded,"展开后显示当前插件而非上次内置页面");
                    Invoke(toggle);await Task.Delay(240);
                    Check(extensions.IsActive&&!tax.IsActive&&!records.IsActive,"再次折叠后仅高亮插件所属分类");
                    Check(shell.Navigate("history"),"插件页可返回内置页面");await Task.Delay(100);
                    Check(pluginSurface.Visibility==Visibility.Collapsed&&!extensions.IsActive&&!shell.IsNavigationExpanded,"返回内置页面清除插件选中且保持折叠");
                    Check(ActivePlugin(shell) is null,"离开插件页面解除热更新空闲门禁");
                    var headerSlot=(ContentControl)shell.FindName("PluginHeaderContent");var fixture=new HeaderFixture();
                    var path=(TextBlock)shell.FindName("CurrentNavigationPath");
                    Check(path.IsVisible && path.Text=="导入与记录  ›  导入历史","折叠侧栏仍显示完整当前位置");
                    Method("ShowHostedPage").Invoke(shell,[fixture,"test.header"]);await Task.Delay(80);host.UpdateLayout();
                    Check(ReferenceEquals(headerSlot.Content,fixture.HeaderContent)&&fixture.Hosted,"插件菜单移交实际窗口顶栏");
                    Check(!path.IsVisible && !path.IsHitTestVisible,"当前位置为插件菜单让位且不截获标题栏输入");
                    foreach(var width in new[]{1040,1280})
                    {
                        host.Width=width;await Task.Delay(80);host.UpdateLayout();
                        var point=fixture.HeaderContent.TranslatePoint(new Point(),layout);
                        Check(point.Y>=0&&point.Y+fixture.HeaderContent.ActualHeight<=41&&point.X+fixture.HeaderContent.ActualWidth<layout.ActualWidth-145,
                            $"{width}DIP菜单保持在40DIP顶栏且避开窗口按钮");
                        Invoke((System.Windows.Controls.Button)fixture.HeaderContent);
                        await Task.Delay(80);
                        Capture(layout,Path.Combine(directory,$"plugin-header-{width}.png"));
                    }
                    Check(fixture.Clicks==2,"顶栏菜单保留可点击交互");
                    Method("ShowHostedPage").Invoke(shell,[new Border(),"test.other"]);
                    Check(headerSlot.Content is null&&!fixture.Hosted,"切换不提供顶栏的插件清空旧菜单并恢复所有权");
                    Check(path.Text.Length==0,"无导航归属的临时页面不沿用旧路径");
                    Method("ShowHostedPage").Invoke(shell,[fixture,"test.header"]);shell.Navigate("history");
                    Check(headerSlot.Content is null&&!fixture.Hosted,"返回普通页面清理顶栏引用");
                    await Task.Delay(80);
                    Check(path.IsVisible && path.Text=="导入与记录  ›  导入历史","返回内置页面恢复当前位置");
                    Invoke(records);await Task.Delay(80);menu=Menu(shell)!;
                    var disabled=(NavigationViewItem)records.MenuItems[0]!;disabled.IsEnabled=false;
                    await Task.Delay(50);
                    Check(!menu.Items.OfType<MenuItem>().First().IsEnabled,"浮层保留原菜单的禁用状态");
                    disabled.IsEnabled=true;
                    Capture(menu,Path.Combine(directory,"records-flyout.png"));
                    Capture(layout,Path.Combine(directory,"collapsed-shell.png"));
                    shell.PrepareLock();
                    Check(Menu(shell) is null,"锁定时关闭浮层并清除菜单引用");
                }
                catch(Exception error){failure=error;}
                finally
                {
                    if (shell.DataContext is not null) shell.PrepareLock();
                    shell.Close();
                }
            };
            host.Show();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
            app.Shutdown();
            Console.WriteLine("PASS 折叠菜单：测试窗口关闭");
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();thread.Join();
        if(failure is not null)throw new InvalidOperationException("折叠导航验证失败。",failure);
    }

    private static MethodInfo Method(string name)=>typeof(MainWindow).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!;
    private sealed class HeaderFixture:UserControl,IPluginShellHeader
    {
        private readonly StackPanel body=new();
        public FrameworkElement HeaderContent{get;}=new System.Windows.Controls.Button{Content="合成插件菜单",Height=32,Padding=new Thickness(12,4,12,4)};
        public bool Hosted{get;private set;}
        public int Clicks{get;private set;}
        public HeaderFixture(){Content=body;body.Children.Add(HeaderContent);((System.Windows.Controls.Button)HeaderContent).Click+=(_,_)=>Clicks++;}
        public void SetHeaderHosted(bool hosted)
        {if(hosted)body.Children.Remove(HeaderContent);else if(!body.Children.Contains(HeaderContent))body.Children.Add(HeaderContent);Hosted=hosted;}
    }
    private static string? ActivePlugin(MainWindow shell)=>(string?)typeof(MainWindow)
        .GetField("activeHostedPluginId",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(shell);
    private static ContextMenu? Menu(MainWindow shell)=>(ContextMenu?)typeof(MainWindow)
        .GetField("compactNavigationMenu",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(shell);
    private static void Invoke(UIElement item)
    {
        // 隔离窗口不接管前台，通过与鼠标和键盘共用的 Click 路由验证浮层子项。
        if (item is MenuItem row)
        {
            row.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, row));
            return;
        }
        var peer=UIElementAutomationPeer.CreatePeerForElement(item)??throw new Exception("缺少控件自动化入口。");
        if(peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke){invoke.Invoke();return;}
        // WPF-UI 分类仅公开 ExpandCollapse 模式；执行其真实 OnClick 以覆盖展开态的内部切换及 Click 路由。
        if(item is NavigationViewItem navigationItem)
        {typeof(NavigationViewItem).GetMethod("OnClick",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(navigationItem,null);return;}
        throw new Exception("控件不支持调用。");
    }
    private static void Check(bool condition,string scenario)
    {if(!condition)throw new Exception(scenario);Console.WriteLine("PASS 折叠菜单："+scenario);}
    private static void Capture(FrameworkElement element,string path)
    {
        element.UpdateLayout();
        var bitmap=new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth),(int)Math.Ceiling(element.ActualHeight),96,96,PixelFormats.Pbgra32);
        bitmap.Render(element);var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output=File.Create(path);encoder.Save(output);
    }
}
