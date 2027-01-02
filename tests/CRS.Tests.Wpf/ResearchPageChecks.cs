using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

internal static class ResearchPageChecks
{
    public class PendingReads : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "get_CanManage") return false;
            if (method?.Name is not ("SouthboundAnnualAsync" or "IndexSeriesReportAsync" or "IndustryPeReportAsync"))
                throw new InvalidOperationException("禁止访问非测试接口 " + method?.Name);
            return typeof(PendingReads).GetMethod(nameof(WaitAsync),BindingFlags.NonPublic|BindingFlags.Static)!
                .MakeGenericMethod(method.ReturnType.GenericTypeArguments.Single()).Invoke(null,[args![^1]]);
        }

        private static async Task<T> WaitAsync<T>(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite,token);
            throw new InvalidOperationException();
        }
    }

    internal static async Task RunAsync(string path, string directory)
    {
        Directory.CreateDirectory(directory);
        var plugin = Assembly.LoadFrom(Path.GetFullPath(path));
        var core = Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(plugin.Location)!, "CRS.Plugins.NationalTeam.Core.dll"));
        Type View(string name) => plugin.GetType("CRS.Plugins.NationalTeamWatch.Presentation."+name,true)!;
        Type Domain(string name) => core.GetType("CRS.Plugins.NationalTeamWatch.Domain."+name,true)!;
        object Port(string name) => DispatchProxy.Create(core.GetType("CRS.Plugins.NationalTeamWatch.Application."+name,true)!,
            typeof(PendingReads));
        var workspace=Port("INationalTeamWorkspace");
        var token=CancellationToken.None;
        object Create(string name,params object[] args) => Activator.CreateInstance(View(name),args)!;
        var data=new DateOnly(2026,12,31);
        var report=Activator.CreateInstance(Domain("SectorStudyReport"),data,data,DateTimeOffset.UtcNow,"demo",
            Array.CreateInstance(Domain("SectorStudyRow"),0))!;
        UserControl Page(string prefix)
        {
            var model=prefix switch
            {
                "EquityDirection"=>Create("EquityViewModel",workspace,token),
                "Southbound"=>Create("SouthboundViewModel",Port("ISouthboundWorkspace"),token),
                "SectorResearch"=>Create("SectorResearchViewModel",report,"合成样本"),
                "JointExitStudy"=>Create("JointExitStudyViewModel",workspace,workspace,token),
                _=>Create(prefix+"ViewModel",workspace,token)
            };
            return prefix switch
            {
                "ExitAlert"=>WithData((UserControl)Create("ExitAlertPage",false),model),
                "SectorResearch" or "MarketCycleStudy"=>(UserControl)Create(prefix+"Page",model),
                "MarketBreadth" or "MarketActivityKnowledge" or "EquityDirection"=>WithData((UserControl)Create(prefix+"View"),model),
                _=>(UserControl)Create(prefix+"Page",model,false)
            };
        }
        static UserControl WithData(UserControl page,object model) {page.DataContext=model;return page;}
        var routes=new[] {"Equity","EquityDirection","Southbound","IndustryResearch","IndexResearch","ExitAlert","JointExitStudy",
            "SectorResearch","MarketCycleStudy","MarketBreadth","MarketActivityKnowledge"};
        var window=new Window { Width=1040,Height=640,ShowActivated=false,ShowInTaskbar=false,Opacity=0 };
        var root=new Grid { Background=(Brush)window.FindResource("BrandCanvasBrush") };
        window.Content=root;
        window.Show();
        foreach(var name in routes)
        {
            Console.WriteLine(name);
            root.Children.Clear();
            var page=Page(name);
            root.Children.Add(page);
            await window.Dispatcher.InvokeAsync(()=>{}, DispatcherPriority.ApplicationIdle);
            if (name is "Southbound" or "IndustryResearch" or "IndexResearch")
            {
                var model=page.DataContext;
                var query=(System.Windows.Input.ICommand)model.GetType().GetProperty("QueryCommand")!.GetValue(model)!;
                var cancel=(System.Windows.Input.ICommand)model.GetType().GetProperty("CancelCommand")!.GetValue(model)!;
                var button=WatchEditorChecks.Elements<Button>(page).Single(b=>ReferenceEquals(b.Command,cancel));
                if (button.IsEnabled || cancel.CanExecute(null)) throw new Exception(name+" 空闲仍可取消");
                for(int i=0;i<2;i++)
                {
                    query.Execute(null);
                    await window.Dispatcher.InvokeAsync(()=>{}, DispatcherPriority.ApplicationIdle);
                    if (!button.IsEnabled || query.CanExecute(null)) throw new Exception(name+" 等待期间命令状态错误");
                    cancel.Execute(null);
                    await window.Dispatcher.InvokeAsync(()=>{}, DispatcherPriority.ApplicationIdle);
                    if (button.IsEnabled || !query.CanExecute(null)) throw new Exception(name+" 取消后未恢复查询");
                }
            }
            await WorkspaceWindowChecks.CheckCompactDpiAsync(window,directory,name,()=>
            {
                if(!page.IsVisible || page.ActualHeight<400)throw new Exception(name+" 页面未加载");
                if (name == "Southbound" && WatchEditorChecks.Elements<TextBlock>(page)
                    .Count(t => t.IsVisible && t.Text.Contains("已取消等待")) != 1)
                    throw new Exception("取消反馈重复或缺失");
                foreach(var button in WatchEditorChecks.Elements<Button>(page).Where(b=>b.IsVisible))
                {
                    var pos=button.TranslatePoint(new Point(),page);
                    if(pos.X<0 || pos.X+button.ActualWidth>page.ActualWidth+1)
                        throw new Exception($"{name} 操作越界 {button.Content} {pos.X} / {button.ActualWidth}");
                }
            });
        }
        // 使用正式插件导航组件，只替换页面工厂，不激活前台或触发采集。
        root.Children.Clear();
        var itemType=View("NationalTeamWorkspaceItem");
        var routesForHost=Array.CreateInstance(itemType,3);
        routesForHost.SetValue(Create("NationalTeamWorkspaceItem","direct-equity","holdings","机构直接持股",
            "合成样本",(Func<FrameworkElement>)(()=>Page("Equity"))),0);
        routesForHost.SetValue(Create("NationalTeamWorkspaceItem","industry-pe","industry","全行业公布PE",
            "合成样本",(Func<FrameworkElement>)(()=>Page("IndustryResearch"))),1);
        routesForHost.SetValue(Create("NationalTeamWorkspaceItem","failed","industry","合成异常",
            "合成样本",(Func<FrameworkElement>)(()=>throw new InvalidDataException("合成异常"))),2);
        var shell=(UserControl)Create("NationalTeamWorkspacePage",routesForHost);
        root.Children.Add(shell);
        var shellType=shell.GetType();
        var header=(FrameworkElement)shellType.GetProperty("HeaderContent")!.GetValue(shell)!;
        void Open(string key) => shellType.GetMethod("OpenRoute")!.Invoke(shell,[key]);
        Open("direct-equity");
        shellType.GetMethod("SetHeaderHosted")!.Invoke(shell,[true]);
        if (header.Parent!=null) throw new Exception("移交后仍残留顶栏");
        Open("industry-pe");
        try { Open("failed"); throw new Exception("未报告页面错误"); }
        catch(TargetInvocationException e) when(e.InnerException is InvalidDataException) {}
        if ((string?)shellType.GetProperty("SelectedRouteKey")!.GetValue(shell)!="industry-pe" ||
            header.ToolTip?.ToString()?.Contains("全行业公布PE")!=true) throw new Exception("错误后路径不一致");
        shellType.GetMethod("SetHeaderHosted")!.Invoke(shell,[false]);
        window.Width=1280;
        window.Height=800;
        await window.Dispatcher.InvokeAsync(()=>{}, DispatcherPriority.ApplicationIdle);
        if (!header.IsVisible) throw new Exception("返回独立页面后菜单丢失");
        var categories = WatchEditorChecks.Elements<MenuItem>(header).Where(item => item.Header is StackPanel).ToArray();
        var selected = categories.Single(item => Equals(item.Tag, "Selected"));
        if (categories.Length != 2 || !Equals(selected.Foreground, window.FindResource("BrandWorkspaceLabelBrush")) ||
            selected.Items.OfType<MenuItem>().Single(item => item.IsChecked).Header?.ToString() != "全行业公布PE")
            throw new Exception("导航选中颜色或目标异常");
        WorkspaceWindowChecks.Capture(window,Path.Combine(directory,"research-navigation.png"));
        window.Close();
    }
}
