using CRS.DesktopClient.Services;

internal static class DesktopLifecycleChecks
{
    internal static void Run()
    {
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
        Console.WriteLine("桌面生命周期通过：启动、认证、锁定、重新认证、认证取消、退出、更新重启及重复事件。");
    }

    private static void Require(bool condition,string message)
    {
        if(!condition)throw new Exception(message);
    }
}
