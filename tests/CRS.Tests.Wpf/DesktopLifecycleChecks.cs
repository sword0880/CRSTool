using CRS.DesktopClient.Services;

internal static class DesktopLifecycleChecks
{
    internal static void Run()
    {
        Require(StartupWindowSizing.Fit(-1920,40,0,1080,1.5,1280,880)==(-1896,64,1872,992),
            "左侧副屏与顶部任务栏缩放定位错误");
        Require(StartupWindowSizing.Fit(0,0,1920,1040,1,1280,880)==(320,80,1280,880),
            "常规屏幕应按最终大小居中");
        var lifecycle=new DesktopLifecycle();
        Require(lifecycle.State==DesktopLifecycleState.Starting,"初始状态错误。");
        Require(lifecycle.TryBeginAuthentication(),"启动时不能进入认证。");
        Require(lifecycle.State==DesktopLifecycleState.Authenticating,"认证状态未建立。");
        Require(!lifecycle.TryBeginLock(),"认证期间不应锁定。");
        Require(lifecycle.CompleteAuthentication(true),"认证成功转换失败。");
        Require(lifecycle.State==DesktopLifecycleState.Active,"认证成功后未进入工作区。");

        Require(lifecycle.TryBeginLock(),"活动会话不能进入锁定。");
        Require(lifecycle.State==DesktopLifecycleState.Locking,"锁定状态未建立。");
        Require(!lifecycle.TryBeginLock(),"重复锁定事件必须幂等。");
        Require(!lifecycle.TryBeginAuthentication(),"锁定清理期间不能认证。");
        var shutdownDuringLock=new DesktopLifecycle();
        Require(shutdownDuringLock.TryBeginAuthentication()&&shutdownDuringLock.CompleteAuthentication(true),
            "建立退出优先级测试工作区失败。");
        Require(shutdownDuringLock.TryBeginLock(),"退出测试无法进入锁定。");
        Require(shutdownDuringLock.TryBeginExit()&&shutdownDuringLock.State==DesktopLifecycleState.Exiting,
            "操作系统退出必须能够中断锁定流程。");
        // 新实例覆盖正常的锁定完成与重新认证。
        var session=new DesktopLifecycle();
        Require(session.TryBeginAuthentication()&&session.CompleteAuthentication(true),"建立测试工作区失败。");
        Require(session.TryBeginLock()&&session.CompleteLock(),"锁定完成转换失败。");
        Require(session.State==DesktopLifecycleState.Locked,"锁定后状态不是 Locked。");
        Require(!session.CompleteLock(),"重复完成锁定不应成功。");
        Require(session.TryBeginAuthentication(),"锁定后不能重新认证。");
        Require(session.CompleteAuthentication(false),"取消认证状态转换失败。");
        Require(session.State==DesktopLifecycleState.Locked,"取消认证不能伪装成进程退出。");
        Require(session.TryBeginAuthentication()&&session.CompleteAuthentication(true),"再次认证失败。");
        Require(session.TryBeginExit(),"活动工作区不能退出。");
        Require(session.State==DesktopLifecycleState.Exiting,"退出状态未建立。");
        Require(!session.TryBeginLock()&&!session.TryBeginAuthentication(),"退出过程中仍接受会话转换。");
        Require(!session.TryBeginExit(),"重复退出必须幂等。");

        var concurrent=new DesktopLifecycle();
        Require(concurrent.TryBeginAuthentication()&&concurrent.CompleteAuthentication(true),"并发测试认证失败。");
        var winners=0;
        System.Threading.Tasks.Parallel.For(0,64,_=>
        {
            if(concurrent.TryBeginLock())System.Threading.Interlocked.Increment(ref winners);
        });
        Require(winners==1&&concurrent.State==DesktopLifecycleState.Locking,
            "并发 Windows 会话事件必须只允许一个锁定转换。");

        var updating=new DesktopLifecycle();
        Require(updating.TryBeginAuthentication()&&updating.CompleteAuthentication(true),"更新测试认证失败。");
        Require(updating.TryBeginUpdate(),"活动会话不能进入更新重启。");
        Require(updating.State==DesktopLifecycleState.Updating,"更新状态未建立。");
        Require(!updating.TryBeginLock()&&!updating.TryBeginExit(),"更新期间生命周期被其他转换覆盖。");
        VerifyWorkspaceShutdownAsync().GetAwaiter().GetResult();
        VerifyExplicitWpfUpdateShutdown();
        Console.WriteLine("桌面生命周期通过：启动、认证、锁定、重新认证、认证取消、退出、更新重启及重复事件。");
    }

    private static async Task VerifyWorkspaceShutdownAsync()
    {
        var updating=ActiveSession();
        Require(updating.TryBeginUpdate(),"更新状态未建立。");
        var cleanup=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shutdowns=0;
        var failures=0;
        var closing=updating.CompleteWorkspaceCloseAsync(cleanup.Task,()=>shutdowns++, _=>failures++);
        Require(!closing.IsCompleted && shutdowns==0,"旧插件尚未清理，不能启动新版。");
        await updating.CompleteWorkspaceCloseAsync(Task.CompletedTask,()=>shutdowns++, _=>failures++);
        Require(shutdowns==0,"重复关闭不能提前重启。");
        cleanup.SetResult();
        await closing;
        Require(shutdowns==1 && failures==0 && updating.State==DesktopLifecycleState.Updating,
            "升级关闭必须显式退出一次并保留 Updating 供 OnExit 启动新版。");

        var locking=ActiveSession();
        Require(locking.TryBeginLock(),"锁定状态未建立。");
        await locking.CompleteWorkspaceCloseAsync(Task.CompletedTask,()=>throw new Exception("锁定错误退出"), _=>failures++);
        Require(locking.State==DesktopLifecycleState.Locking,"锁定关闭不能触发重启。");

        var normal=ActiveSession();
        await normal.CompleteWorkspaceCloseAsync(Task.CompletedTask,()=>shutdowns++, _=>failures++);
        Require(shutdowns==2 && normal.State==DesktopLifecycleState.Exiting,"普通关闭应退出而非重启。");

        var fault=ActiveSession();
        Require(fault.TryBeginUpdate(),"故障测试更新状态未建立。");
        await fault.CompleteWorkspaceCloseAsync(Task.FromException(new InvalidOperationException("synthetic cleanup failure")),
            ()=>shutdowns++, _=>failures++);
        Require(shutdowns==3 && failures==1 && fault.State==DesktopLifecycleState.Updating,
            "清理异常不能让已完成更新的旧进程永久存活。");

        var timeout=ActiveSession();
        Require(timeout.TryBeginUpdate(),"超时测试更新状态未建立。");
        await timeout.CompleteWorkspaceCloseAsync(new TaskCompletionSource().Task,()=>shutdowns++, _=>failures++,
            TimeSpan.FromMilliseconds(50));
        Require(shutdowns==4 && failures==2 && timeout.State==DesktopLifecycleState.Updating,
            "清理超时必须有界，不能永久阻止新版启动。");
    }

    private static void VerifyExplicitWpfUpdateShutdown()
    {
        Exception? failure=null;
        var exited=false;
        var cleanupFinished=false;
        var thread=new Thread(() =>
        {
            try
            {
                var app=new System.Windows.Application { ShutdownMode=System.Windows.ShutdownMode.OnExplicitShutdown };
                nint lastMonitor=0;
                for(var i=0;i<2;i++)
                {
                    var probe=new System.Windows.Window { Width=1280, Height=880, ShowActivated=false,
                        ShowInTaskbar=false, Opacity=0, WindowStartupLocation=System.Windows.WindowStartupLocation.Manual };
                    StartupWindowSizing.Attach(probe);
                    var monitor=i==0 ? (nint)(-1) : lastMonitor;
                    StartupWindowSizing.CenterOnLoginMonitor(probe, monitor);
                    probe.Show();
                    lastMonitor=StartupWindowSizing.MonitorOf(probe);
                    var work=System.Windows.SystemParameters.WorkArea;
                    Require(Math.Abs(probe.Left*2+probe.ActualWidth-work.Left-work.Right)<=3 &&
                        Math.Abs(probe.Top*2+probe.ActualHeight-work.Top-work.Bottom)<=3,
                        $"登录屏失效时应在当前工作区居中 {probe.Left},{probe.Top} {probe.ActualWidth}x{probe.ActualHeight} {work}");
                    probe.Close();
                }
                var session=ActiveSession();
                Require(session.TryBeginUpdate(),"真实 WPF 更新状态未建立。");
                var window=new System.Windows.Window { Width=320, Height=200, ShowActivated=false, ShowInTaskbar=false,
                    WindowStartupLocation=System.Windows.WindowStartupLocation.Manual, Left=-12000, Top=-12000 };
                var watchdog=new System.Windows.Threading.DispatcherTimer { Interval=TimeSpan.FromSeconds(10) };
                watchdog.Tick += (_,_) => { watchdog.Stop(); failure=new TimeoutException("更新窗口关闭后 WPF 仍未退出。"); app.Shutdown(1); };
                app.Exit+=(_,_) => exited=cleanupFinished && session.State==DesktopLifecycleState.Updating;
                window.Closed+=async (_,_) =>
                {
                    var cleanup=ReleaseWorkspaceAsync();
                    await session.CompleteWorkspaceCloseAsync(cleanup,()=>app.Shutdown(), error=>failure=error);
                };
                window.Loaded+=(_,_) => window.Dispatcher.BeginInvoke(new Action(window.Close));
                watchdog.Start();
                var exitCode=app.Run(window);
                watchdog.Stop();
                Require(exitCode==0 && exited,"显式退出模式下关闭更新窗口没有触发 OnExit。");

                async Task ReleaseWorkspaceAsync()
                {
                    await Task.Delay(80);
                    cleanupFinished=true;
                }
            }
            catch(Exception error){failure=error;}
        });
        thread.IsBackground=true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if(!thread.Join(TimeSpan.FromSeconds(20))) throw new TimeoutException("WPF 自动重启验收超时。");
        if(failure is not null) throw new InvalidOperationException("WPF 更新退出验收失败。",failure);
        Console.WriteLine("PASS update workspace close triggers actual WPF Exit after cleanup; restart state preserved.");
    }

    private static DesktopLifecycle ActiveSession()
    {
        var session=new DesktopLifecycle();
        Require(session.TryBeginAuthentication()&&session.CompleteAuthentication(true),"建立测试工作区失败。");
        return session;
    }

    private static void Require(bool condition,string message)
    {
        if(!condition)throw new Exception(message);
    }
}
