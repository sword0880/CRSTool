using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CRS.Application.Abstractions;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.Views;
using CRS.DesktopClient.Views.Settings;
using CRS.DesktopClient.Views.Pages;
using CRS.Worker.Ipc;
using CRS.Maintenance;

internal static class CleanupTaskViewChecks
{
    private sealed class Settings:IDesktopSettingsService
    {public DesktopSettings Load()=>new("D:\\synthetic-data","D:\\synthetic-logs");public Task SaveAsync(DesktopSettings settings)=>Task.CompletedTask;}
    internal static void Run(string directory)
    {
        Exception? failure=null;
        var thread=new Thread(()=>
        {
            var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary{Theme=Wpf.Ui.Appearance.ApplicationTheme.Light});
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
            app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/CRS.Desktop.Wpf;component/Styles/BrandPalette.xaml")});
            app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/CRS.Desktop.Wpf;component/Styles/SharedStyles.xaml")});
            using var stop=new CancellationTokenSource();var pipe="CRS.CleanupTaskView."+Guid.NewGuid().ToString("N");
            var control=new Control();var server=new BackgroundPipeServer(control,pipe).RunAsync(stop.Token);
            var gateway=new CleanupTaskModelChecks.Gateway();var shell=new ShellViewModel(new FakeUseCases(),new SilentInteraction(),new Settings(),cleanup:gateway,workerClient:new(pipe));
            var window=new MainWindow(shell,false,()=>null,_=>{});Directory.CreateDirectory(directory);
            window.Loaded+=async(_,_)=>
            {
                try{shell.StatusBar.Start(stop.Token);await VerifyAsync(window,shell,gateway,directory,pipe,control);}
                catch(Exception error){failure=error;Console.Error.WriteLine(error);}
                finally
                {
                    // 先停止轮询并在 STA 消息循环内等待窗口和管道收尾，再允许 WPF 关闭。
                    try
                    {
                        shell.StatusBar.Stop();
                        shell.Settings!.Cleanup.StopTaskMonitoring();
                        stop.Cancel();
                        foreach(var child in app.Windows.OfType<Window>().Where(x=>x!=window).ToArray())
                            if(child.IsLoaded) child.Close();
                        window.Close();
                        await window.CloseCleanup.WaitAsync(TimeSpan.FromSeconds(10));
                        try { await server.WaitAsync(TimeSpan.FromSeconds(10)); }
                        catch(OperationCanceledException) when(server.IsCanceled) { }
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        if(app.Windows.Count!=0 || !server.IsCompleted)
                            throw new Exception("窗口或测试管道未完成关闭。");
                        Console.WriteLine("PASS 窗口、管道及调度器收尾");
                    }
                    catch(Exception error){failure??=error;Console.Error.WriteLine(error);}
                    finally{app.Shutdown();}
                }
            };
            app.Run(window);
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();thread.Join();
        if(failure is not null)throw new InvalidOperationException("后台清理任务界面验收失败。",failure);
        Console.WriteLine("PASS 底栏仅显示运行/等待总数，清理计入对应数量；任务中心显示清理核验及实际扫描量；完成提醒、确认收起及640/1040 DIP布局通过，未连接正式后台。");
    }
    private static async Task VerifyAsync(MainWindow window,ShellViewModel shell,CleanupTaskModelChecks.Gateway gateway,string directory,string pipe,Control control)
    {
        var model=shell.Settings!.Cleanup;await model.SubmitTaskCommand.ExecuteAsync(null);
        var until=DateTimeOffset.UtcNow.AddSeconds(10);
        while(shell.StatusBar.TaskLabel!="运行 0 · 等待 1")
        {if(DateTimeOffset.UtcNow>until)throw new Exception("排队中的清理被误算为运行中，或底栏未取得状态。");await Task.Delay(20);}
        window.Width=1040;Capture(window,Path.Combine(directory,"main-cleanup-queued-1040.png"));
        var cleanupStarted=CRS.Timing.BeijingClock.Now.AddMinutes(-2);
        gateway.Overview=gateway.Overview with{Current=gateway.Overview.Current! with{State="Scanning",SubmittedAt=cleanupStarted.AddSeconds(-5),StartedAt=cleanupStarted,Progress=new("VerifyingBackups",null,859,119382731,VerifiedBytes:4096)}};
        await model.RefreshTaskCommand.ExecuteAsync(null);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var footer=(Wpf.Ui.Controls.Button)window.FindName("FooterTasksButton");
        if(footer.Content?.ToString()!="运行 1 · 等待 0"||shell.StatusBar.TaskLabel!="运行 1 · 等待 0")throw new Exception("扫描清理没有立即计入底栏总运行数，或额外显示了清理名称与阶段。");
        Capture(window,Path.Combine(directory,"main-cleanup-verifying-1040.png"));
        using(var lifetime=new CancellationTokenSource())
        {
            gateway.Overview=gateway.Overview with{AutomaticPlan=new("Running",CRS.Timing.BeijingClock.Now.AddHours(1),0,30,86400,3600,14,1)
                {Cron="0 0 3 * * ?",TimeZoneId=CRS.Timing.BeijingClock.ZoneId}};
            var activity=new BackgroundServiceViewModel(lifetime.Token,new(pipe),model);await activity.RefreshTaskActivityAsync();
            var tasks=new BackgroundServicePage(activity);tasks.ShowCurrentTasks();
            var taskWindow=new Window{Content=tasks,Width=1040,Height=760,Background=(Brush)Application.Current.Resources["BrandCanvasBrush"]};
            try
            {
                taskWindow.Show();await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var grid=(DataGrid)tasks.FindName("RunningTasksGrid");
                if(grid.Items.Count!=1||activity.RunningTasks[0].ReasonText.Contains("859")!=true)throw new Exception("实际任务中心没有列出清理核验进展。");
                if(!grid.IsVisible||grid.FrozenColumnCount!=1||grid.Columns[1].GetCellContent(grid.Items[0]) is not TextBlock progress
                    ||progress.TextWrapping!=TextWrapping.Wrap||progress.ActualHeight<30)
                    throw new Exception("窄窗口未固定任务列或清理进度无法换行。");
                if(((DataGrid)tasks.FindName("WaitingTasksGrid")).IsVisible||!((TextBlock)tasks.FindName("EmptyWaiting")).IsVisible)
                    throw new Exception("空队列应收起表头并显示提示。");
                Capture(taskWindow,Path.Combine(directory,"task-center-cleanup-verifying-1040.png"));
                var observed=CRS.Timing.BeijingClock.Now;
                control.Running=new("crs.equity-research","verify-filings","年报核验（合成）",
                    "Running","Executing",StartedAt:observed.AddMinutes(-6))
                {
                    LastProgressAt=observed.AddMinutes(-4),RunnerContactAt=observed,
                    LatestProgress=new("RequestStarted"){Work=new(CRS.Worker.Abstractions.WorkPhase.Download,2,10,1)}
                };
                await activity.RefreshTaskActivityAsync();
                grid.UpdateLayout();
                var sample=activity.RunningTasks.Single(x=>x.Row.JobId=="verify-filings");
                if(!activity.ActivityStatus.Contains("执行中 2") ||
                    !activity.RunningTasks.Single(x=>x.Row.JobId==DataCleanupTask.JobId).TimeSummary.StartsWith("00:02:",StringComparison.Ordinal))
                    throw new Exception("未合并清理时长与运行计数。");
                if (grid.Columns[1].GetCellContent(sample) is not TextBlock stage ||
                    !stage.Text.Contains("下载") || !stage.Text.Contains("2/10") || !stage.Text.Contains("失败 1") ||
                    grid.Columns[2].GetCellContent(sample) is not TextBlock timing ||
                    !timing.Text.Contains("00:06:00") || !timing.Text.Contains("插件通信") ||
                    !timing.Text.Contains("4 分钟无新回报") || timing.ActualHeight<30)
                    throw new Exception("窄窗口缺少阶段、计数或独立的进程通信和停滞提示。");
                Capture(taskWindow,Path.Combine(directory,"task-center-progress-1040.png"));
                control.Running=null;
                await activity.RefreshTaskActivityAsync();
                grid.Items.Filter=_=>false;
                taskWindow.UpdateLayout();
                if(!grid.IsVisible||grid.HasItems)throw new Exception("列筛选无匹配时必须保留用于重置筛选的表头。");
                grid.Items.Filter=null;
                tasks.ShowServicePlans();
                var lastStarted=new DateTimeOffset(2026,11,9,23,15,0,TimeSpan.FromHours(8));
                activity.Jobs.Add(new("crs.national-team","official-share-sync","官方ETF份额同步（合成）","0 15 23 * * ?","China Standard Time",true,3,false)
                    {LastStartedAt=lastStarted,LastResult="Failed",PlanState="Retry"});
                activity.Jobs.Add(new("crs.national-team","evidence-integrity","证据完整性巡检（合成）","0 30 2 * * ?","China Standard Time",true,2,false));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var plans=(DataGrid)tasks.FindName("PlansGrid");
                CheckPlanCornerWidth(plans);
                var maintenance=activity.PlanRows.Single(x=>x.IsMaintenance);
                if(tasks.FindName("AutomaticCleanupPlanCard") is not null||!plans.Items.Contains(maintenance)||maintenance.Cron!="0 0 3 * * ?"||maintenance.NextDueText=="未确认")throw new Exception("统一任务列表没有显示自动清理的 Cron 与下次执行。");
                var shares=activity.PlanRows.Single(x=>x.JobId=="official-share-sync");
                if(!plans.Columns.Any(x=>Equals(x.Header,"上次执行时间（北京时间）"))||!plans.Columns.Any(x=>Equals(x.Header,"下次执行时间（北京时间）"))
                    ||shares.LastStartedText!="2026-11-09 23:15:00"
                    ||shares.StateText!="等待重试"||maintenance.StateText!="执行中")throw new Exception("服务计划没有统一状态和上次执行时间。");
                activity.SelectedPlan=maintenance;
                if(activity.PauseCommand.CanExecute(null)||activity.ResumeCommand.CanExecute(null))throw new Exception("维护任务错误地允许发送插件启停命令。");
                Capture(taskWindow,Path.Combine(directory,"task-center-maintenance-plan-1040.png"));
                var detail=new MaintenancePlanWindow(maintenance,lifetime.Token){Owner=taskWindow};
                try
                {
                    detail.Show();await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    var cron=(TextBox)detail.FindName("PlanCron");
                    if(detail.Title!="任务详情"||!cron.IsReadOnly||cron.Text!="0 0 3 * * ?"
                        ||((TextBlock)detail.FindName("PlanLastStarted")).Text!=cleanupStarted.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss",System.Globalization.CultureInfo.InvariantCulture)
                        ||((TextBlock)detail.FindName("PlanNextDue")).Text!=maintenance.NextDueText
                        ||!((TextBlock)detail.FindName("PlanRetention")).Text.Contains("日志保留 14 天"))
                        throw new Exception("清理详情没有按任务详情布局显示只读 Cron、执行时间和清理规则。");
                    Capture(detail,Path.Combine(directory,"maintenance-plan-detail-720.png"));
                    detail.Width=620;Capture(detail,Path.Combine(directory,"maintenance-plan-detail-620.png"));
                }
                finally{detail.Close();}
            }
            finally{lifetime.Cancel();taskWindow.Close();}
        }
        gateway.Complete();await model.RefreshTaskCommand.ExecuteAsync(null);
        if(shell.StatusBar.TaskLabel!="运行 0 · 等待 0")throw new Exception("清理完成后底栏没有撤回运行状态。");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var notice=(Border)window.FindName("CleanupTaskNotification");
        if(notice.Visibility!=Visibility.Visible||!model.HasTaskNotification)throw new Exception("设置窗口关闭时主窗口没有完成提醒。");
        window.Width=1040;Capture(window,Path.Combine(directory,"main-notification-1040.png"));
        var page=new DataCleanupSettingsView{DataContext=shell.Settings,Margin=new Thickness(24)};
        var host=new Window{Content=new ScrollViewer{Content=page},Width=640,Height=720,Background=(Brush)Application.Current.Resources["BrandCanvasBrush"]};host.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var content=(StackPanel)page.Content;
        if(content.Children.OfType<Button>().Count()!=1||content.Children.OfType<ProgressBar>().Any()||content.Children.OfType<ItemsControl>().Any())throw new Exception("设置窗体仍显示清理进度或结果控件。");
        if(content.Children.OfType<TextBlock>().Any(x=>x.Text.Contains("17 个文件")))throw new Exception("后台完成结果出现在设置窗体。");
        Capture(host,Path.Combine(directory,"storage-initial-640.png"));
        var requests=gateway.Requests.Count;
        var fixture=new DataCleanupViewModel(gateway)
        {
            ReadInventory=_=>Task.FromResult(new StorageInventory(DateTimeOffset.Now,
                [new("版本安装包","%LOCALAPPDATA%/CRSTool","需要核对安装和回滚引用。",true,12345678,3),
                 new("恢复缓存","%ProgramFiles%/CRS","保护最近两代恢复文件。",false,56789012,9)],1,0,"安装事务待核对。"))
        };
        page.DataContext=new { Cleanup=fixture };
        await fixture.RefreshTasksAsync(default);
        await fixture.InspectStorageCommand.ExecuteAsync(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if(!fixture.HasStorageRows || !fixture.InventorySummary.Contains("未完整统计") ||
            gateway.Requests.Count!=requests || page.FindName("InspectStorageButton") is not Button { IsEnabled:true } ||
            page.FindName("StorageRowsList") is not ItemsControl { Items.Count:2,IsVisible:true })
            throw new Exception("只读盘点必须显示保留项和未完整统计提示，不触发后台清理。");
        // 等待展开动画和布局结束，截图应包含两个分类。
        await Task.Delay(450);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Capture(host,Path.Combine(directory,"storage-preview-640.png"));
        var retention=(Expander)page.FindName("SetupPolicyExpander");
        retention.IsExpanded=true;
        await Task.Delay(450);
        retention.BringIntoView();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if(page.FindName("ApplySetupPlanButton") is not Button {IsEnabled:false} ||
            page.FindName("PreviewSetupsButton") is not Button {IsEnabled:true})
            throw new Exception("安装包维护不得在预览确认前执行。");
        Capture(host,Path.Combine(directory,"setup-retention-640.png"));host.Close();
        var surface=(FrameworkElement)window.FindName("PluginSurface");
        if(Grid.GetRow(notice)<=Grid.GetRow(surface)||Grid.GetRow(notice)>=Grid.GetRow((FrameworkElement)window.FindName("ShellFooter")))
            throw new Exception("清理完成提醒必须独占工作区与底栏之间的一行。");
        await model.DismissTaskNotificationCommand.ExecuteAsync(null);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if(notice.Visibility!=Visibility.Collapsed)throw new Exception("已读提醒没有收起。");
        Capture(window,Path.Combine(directory,"main-notification-read-1040.png"));
    }
    private static void CheckPlanCornerWidth(DataGrid plans)
    {
        var scroll=(ScrollViewer)plans.Template.FindName("DG_ScrollViewer",plans);
        var chrome=(Grid)VisualTreeHelper.GetChild(scroll,0);
        var corner=chrome.Children.OfType<Button>().Single(x=>x.Command==DataGrid.SelectAllCommand);
        // 用报错中的偏移值验证真实模板，无需依赖测试机器的缩放比例。
        var key=(DependencyPropertyKey)typeof(DataGrid).GetField("CellsPanelHorizontalOffsetPropertyKey",BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)!;
        var original=plans.CellsPanelHorizontalOffset;
        try
        {
            plans.SetValue(key,12d);
            if(corner.Width!=12)throw new Exception("正常的表头偏移没有传给全选按钮。");
            plans.SetValue(key,-0.12062726176097271);
            if(corner.Width!=0)throw new Exception("全选按钮宽度没有限制为非负值。");
        }
        finally{plans.SetValue(key,original);}
        scroll.ScrollToRightEnd();plans.UpdateLayout();
        if(scroll.HorizontalOffset<=0)throw new Exception("服务计划不能横向滚动。");
        scroll.ScrollToLeftEnd();plans.UpdateLayout();
    }
    private sealed class Control:IBackgroundControl
    {
        public volatile BackgroundTaskActivityRow? Running;
        public Task<BackgroundResponse> HandleAsync(BackgroundRequest request,BackgroundCaller caller,CancellationToken token)
        {
            var sample=Running;
            // 合成快照使用同一观察时间，不将 IPC 排队和渲染耗时计入模拟任务。
            var now=sample?.RunnerContactAt??CRS.Timing.BeijingClock.Now;
            return Task.FromResult(new BackgroundResponse(WorkerProtocol.Version,request.RequestId,"Ok",
                Health:new("Running",now,now,123,new(4,0,0,12,0,0),[]),History:[],Plugins:[],TaskActivity:sample is {} row ? new(now,[row],1,0,0) : new(now,[],0,0,0)));
        }
    }
    private static void Capture(Window window,string path)
    {
        Console.WriteLine($"正在验证 {Path.GetFileName(path)}");
        window.UpdateLayout();var bitmap=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(window);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var stream=File.Create(path);encoder.Save(stream);
    }
}
