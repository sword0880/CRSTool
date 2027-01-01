using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CRS.DesktopClient.Composition;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;
using Microsoft.Extensions.Logging;

namespace CRS.DesktopClient;

public partial class App : System.Windows.Application
{
    private readonly System.IO.FileStream? versionLease = DesktopVersionRetention.AcquireLease(AppContext.BaseDirectory);
    private IDisposable? desktopReady;
    private CRS.Application.Abstractions.IVaultService? vault;
    private CRS.Application.Abstractions.IDesktopSettingsService? vaultSettings;
    private MainWindow? workspace;
    private System.Windows.Threading.DispatcherTimer? idle;
    private readonly AutomaticLockPolicy automaticLock=new();
    private readonly DesktopLifecycle lifecycle=new();
    private SettingsWindow? restoringSettings;
    private bool exitResourcesReleased;
    private Guid? startupAttempt;
    private DesktopStartupConfirmation.Receipt? startupReceipt;
    internal string? StartupDetail { get; private set; }
    private bool authenticationRendered;
    internal bool IsStartupRecovery { get; private set; }

    public App()
    {
        // 在加载应用资源和创建首个窗口前选择软件渲染，规避本机图形加速路径的原生崩溃。
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        if (!Environment.GetCommandLineArgs().Contains("--smoke-test"))
        {
            DispatcherUnhandledException += OnDispatcherFailure;
            AppDomain.CurrentDomain.UnhandledException += OnProcessFailure;
            TaskScheduler.UnobservedTaskException += OnTaskFailure;
        }
    }

    private void OnDispatcherFailure(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs args)
    {
        string? plugin = null;
        try { plugin = workspace?.IsolatePluginFailure(args.Exception); }
        catch (Exception) { /* 隔离失败时保留原有终止语义。 */ }
        DesktopComposition.LogRuntimeFailure(plugin is null ? "Dispatcher" : "PluginIsolated", args.Exception, plugin);
        if (plugin is not null) args.Handled = true;
    }

    private static void OnProcessFailure(object sender, UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception error) DesktopComposition.LogRuntimeFailure("Process", error);
    }

    private static void OnTaskFailure(object? sender, UnobservedTaskExceptionEventArgs args) =>
        DesktopComposition.LogRuntimeFailure("Task", args.Exception.GetBaseException());

    /// <summary>组合根连接后台和前台，界面不直接构造解析器或数据库。</summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        try {TrustedDocumentAssembly.Load();}
        catch(Exception)
        {
            MessageBox.Show("文档组件缺失、被替换或未经验证。为保护报税资料，程序已停止启动，请重新安装完整程序包。",ProductIdentity.Name);
            RequestExit(1);return;
        }
        StartVerified(e);
    }
    // 与校验入口隔离 JIT，组件通过验证前不进入业务组合和文档调用。
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void StartVerified(StartupEventArgs e)
    {
        base.OnStartup(e);
        startupAttempt = DesktopStartupConfirmation.ParseAttempt(e.Args);
        IsStartupRecovery = e.Args is [DesktopStartupConfirmation.RecoveryArgument];
        // WPF-UI 的默认强调色跟随共享工作区操作色，避免普通操作呈现危险色。
        if (Resources["BrandWorkspaceActionBrush"] is System.Windows.Media.SolidColorBrush brandAccent)
            Wpf.Ui.Appearance.ApplicationAccentColorManager.Apply(brandAccent.Color, Wpf.Ui.Appearance.ApplicationTheme.Light);
        // 启动向导和锁定切换不应被最后一个旧窗口关闭触发自动退出。
        ShutdownMode=ShutdownMode.OnExplicitShutdown;
        Microsoft.Win32.SystemEvents.SessionSwitch+=SessionChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged+=PowerChanged;
        if (e.Args.Contains("--smoke-test"))
        {
            DispatcherUnhandledException += (_, failure) =>
            {
                // 即使是窗口验收诊断也不落盘完整异常，避免原件路径和业务内容泄露。
                System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CRS-UI-smoke-error.txt"), CRS.Application.SensitiveDiagnostics.FormatError(failure.Exception));
                failure.Handled = true; RequestExit(1);
            };
        }
        try
        {
            var smoke = e.Args.Contains("--smoke-test");
            if (smoke) Console.Error.WriteLine("smoke: isolated store");
            if(!smoke)
            {
                vaultSettings ??= DesktopComposition.CreateSettings();
                DesktopComposition.ConfigureLogging(vaultSettings);
                DesktopDiagnostics.Lifecycle("启动");
                vault ??= DesktopComposition.CreateVault();
                OpenWorkspace(firstLaunch: startupAttempt is null); return;
            }
            var runtime = DesktopComposition.Create(true);
            vault=runtime.Vault;
            var viewModel = new ShellViewModel(runtime.UseCases, smoke ? new SmokeInteraction() : new UserInteraction(), runtime.Settings,runtime.Vault,runtime.Performance,cleanup:smoke?null:new WorkerDataCleanupGateway(),aiModels:runtime.AiModels,aiHistory:runtime.AiHistory,pluginPreferences:runtime.PluginPreferences);
            if (smoke) Console.Error.WriteLine("smoke: create navigation shell");
            var window = new MainWindow(viewModel); MainWindow = window;
            if (smoke)
            {
                window.Loaded += async (_, _) =>
                {
                    try { await SmokeCheck.RunAsync(window, viewModel, runtime.Operations, runtime.Performance, e.Args,runtime.Vault,runtime.Settings); RequestExit(0); }
                    catch (Exception error) { System.IO.File.WriteAllText(System.IO.Path.Combine(runtime.DirectoryPath, "smoke-error.txt"), CRS.Application.SensitiveDiagnostics.FormatError(error)); RequestExit(1); }
                };
            }
            window.Show();
            if (smoke) Console.Error.WriteLine("smoke: window shown");
            if (!smoke) _ = viewModel.History.RefreshCommand.ExecuteAsync(null);
        }
        catch (Exception error)
        {
            if (e.Args.Contains("--smoke-test")) System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CRS-UI-smoke-error.txt"), CRS.Application.SensitiveDiagnostics.FormatError(error));
            DesktopComposition.LogFailure("启动", error);
            if (!e.Args.Contains("--smoke-test")) MessageBox.Show("程序无法启动，请检查本地数据目录及配置文件。", ProductIdentity.Name);
            RequestExit(1);
        }
    }
    /// <summary>每次解锁都建立全新的工作区和仓储会话，旧后台任务无法借新会话继续提交。</summary>
    private void OpenWorkspace(bool firstLaunch=false)
    {
        if(!lifecycle.TryBeginAuthentication())
            throw new InvalidOperationException("当前桌面生命周期不允许开始身份验证。");
        var security=new VaultViewModel(vault!,vaultSettings!,new UserInteraction());
        var gate=new VaultWindow(security); MainWindow=gate;
        nint loginMonitor=0;
        if(firstLaunch) gate.Closing+=(_,_)=>loginMonitor=StartupWindowSizing.MonitorOf(gate);
        gate.ContentRendered += (_, _) =>
        {
            if (authenticationRendered) return;
            authenticationRendered = true;
            if (versionLease is not null)
            {
                // 仅真实认证窗口能发布信号。旧版安装器或管道不可用时，仍允许用户正常登录。
                try { desktopReady = CRS.Installer.Core.Transactions.DesktopReadySignal.Publish(); }
                catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException
                    or System.ComponentModel.Win32Exception or System.Security.SecurityException)
                { DesktopComposition.LogFailure("发布启动信号", error); }
            }
            try
            {
                if (startupAttempt is { } id)
                {
                    var receipt = new DesktopStartupConfirmation.Receipt(id, Environment.ProcessId,
                        Environment.ProcessPath!, DesktopUpdateService.CurrentVersion.ToString(3));
                    DesktopStartupConfirmation.Current.ReportReady(receipt);
                    startupReceipt = receipt;
                    StartupDetail = $"本次更新已启动桌面版 {receipt.Version}，正在核对插件。";
                }
                // 保留工作由机器级安装器在安装锁内统一执行。
            }
            catch (Exception error)
            {
                if (startupAttempt is not null) StartupDetail = "本次更新的启动回执写入失败，无法确认启动结果。";
                DesktopComposition.LogFailure("写入启动回执", error);
            }
        };
        DesktopDiagnostics.Lifecycle("等待解锁");
        var accepted=gate.ShowDialog();
        if(accepted!=true || !vault!.IsUnlocked)
        {
            lifecycle.CompleteAuthentication(false);
            DesktopDiagnostics.Lifecycle("取消解锁");
            vault!.Lock();
            RequestExit();
            return;
        }
        if(!lifecycle.CompleteAuthentication(true))
            throw new InvalidOperationException("桌面身份验证生命周期状态不一致。");
        DesktopDiagnostics.Lifecycle("解锁完成");
        OpenAuthenticatedWorkspace(loginMonitor);
    }
    /// <summary>完整身份验证后建立工作区，备份与恢复绑定到当前会话。</summary>
    private void OpenAuthenticatedWorkspace(nint loginMonitor)
    {
        var opening = System.Diagnostics.Stopwatch.StartNew();
        var runtime=DesktopComposition.Create(false,vault,vaultSettings);
        // 解锁后重新装配桌面会话，恢复该 Windows 用户已保存的模型选择。
        var shell=new ShellViewModel(runtime.UseCases,new UserInteraction(),runtime.Settings,runtime.Vault,runtime.Performance,cleanup:new WorkerDataCleanupGateway(),aiModels:runtime.AiModels,aiHistory:runtime.AiHistory,pluginPreferences:runtime.PluginPreferences);
        workspace=new MainWindow(shell); MainWindow=workspace;
        if(loginMonitor!=0) StartupWindowSizing.CenterOnLoginMonitor(workspace,loginMonitor);
        workspace.ShowSettings=dialog=>ShowSettings(dialog,runtime.DirectoryPath);
        workspace.LockRequested+=LockWorkspace;
        workspace.Closed+=OnAuthenticatedWorkspaceClosed;
        System.Windows.Input.InputManager.Current.PreProcessInput+=InputActivity;
        automaticLock.RecordActivity(); workspace.Show(); _=shell.History.RefreshCommand.ExecuteAsync(null);
        DesktopComposition.Log.LogInformation("工作区已打开 耗时毫秒={ElapsedMs} 进程={Pid}", opening.ElapsedMilliseconds, Environment.ProcessId);
        _ = workspace.CheckDesktopUpdateOnStartupAsync();
        _ = workspace.CheckWorkerUpdateOnStartupAsync();
        idle=new(TimeSpan.FromSeconds(1),System.Windows.Threading.DispatcherPriority.Input,(_,_)=> {if(automaticLock.IsExpired) LockWorkspace();},Dispatcher);
    }
    private async void OnAuthenticatedWorkspaceClosed(object? sender, EventArgs e)
    {
        if(sender is not MainWindow closed) return;
        if(!ReferenceEquals(workspace,closed) || lifecycle.State is not (DesktopLifecycleState.Active or DesktopLifecycleState.Updating))
        {
            // Locking destroys only the old workspace; observe cleanup without terminating the app.
            try { await closed.CloseCleanup; }
            catch(Exception error) { DesktopComposition.LogFailure("清理旧工作区", error); }
            return;
        }
        await lifecycle.CompleteWorkspaceCloseAsync(closed.CloseCleanup, () => Shutdown(),
            error => DesktopComposition.LogFailure("关闭工作区", error));
    }

    private void ShowSettings(SettingsWindow dialog,string currentDirectory)
    {
        if(workspace is null||vault is not{IsUnlocked:true}||vaultSettings is null)return;
        var currentWorkspace=workspace;
        var model=new DatabaseBackupViewModel(vault,vaultSettings,currentDirectory);
        dialog.AttachBackup(model);
        var restoreTransitionStarted=false;
        model.RestoreStarting+=()=>
        {
            // 一旦恢复流程开始，旧工作区即被销毁；无论恢复成功、失败还是取消，都必须重新认证。
            if(!lifecycle.TryBeginLock()) return;
            restoreTransitionStarted=true;
            restoringSettings=dialog;
            idle?.Stop();System.Windows.Input.InputManager.Current.PreProcessInput-=InputActivity;
            currentWorkspace.PrepareLock(dialog);vault.Lock();
        };
        try{dialog.ShowDialog();}finally{restoringSettings=null;}
        if(restoreTransitionStarted&&ReferenceEquals(workspace,currentWorkspace))
        {
            try { currentWorkspace.Close(); }
            catch(Exception error) { DesktopComposition.LogFailure("恢复后关闭工作区", error); }
            finally
            {
                workspace=null;
                if(!lifecycle.CompleteLock())
                    DesktopComposition.LogFailure("恢复后锁定", new InvalidOperationException("数据库恢复后的锁定状态转换失败。"));
            }
            if(lifecycle.State==DesktopLifecycleState.Locked) OpenWorkspace();
        }
    }
    private void InputActivity(object sender,System.Windows.Input.PreProcessInputEventArgs e)
    {
        // 排除布局触发的 QueryCursor 和焦点事件；使用单调时钟，不让系统校时延长解锁时间。
        var input=e.StagingItem.Input;
        if(input is System.Windows.Input.KeyEventArgs or System.Windows.Input.MouseButtonEventArgs or System.Windows.Input.MouseWheelEventArgs or System.Windows.Input.TouchEventArgs
            || input.RoutedEvent==System.Windows.Input.Mouse.MouseMoveEvent) automaticLock.RecordActivity();
    }
    private void SessionChanged(object sender,Microsoft.Win32.SessionSwitchEventArgs e)
    {if(AutomaticLockPolicy.RequiresLock(e.Reason)) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send,LockWorkspace);}
    private void PowerChanged(object sender,Microsoft.Win32.PowerModeChangedEventArgs e)
    {if(AutomaticLockPolicy.RequiresLock(e.Mode)) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send,LockWorkspace);}
    /// <summary>立即隐藏敏感窗口，取消后台请求并销毁会话；不复用已锁定的模型或密钥。</summary>
    private void LockWorkspace()
    {
        // 系统锁屏、休眠恢复和 RDP 状态变化可能连续到达。没有已认证工作区、
        // 正在清理旧工作区或已经等待身份验证时，重复事件必须是无操作。
        // 尤其不能 AbortForLock() 身份验证窗口：ShowDialog() 返回 false 会被误判为用户取消并 Shutdown。
        if(lifecycle.State==DesktopLifecycleState.Locking)
        {
            // 数据库恢复可能正占用模态窗口；系统锁屏/RDP断开时关闭该窗口，
            // 由其调用方完成唯一一次工作区销毁和重新认证。
            var pendingDialog=restoringSettings;
            restoringSettings=null;
            pendingDialog?.AbortForLock();
            return;
        }
        if(workspace is null || !lifecycle.TryBeginLock()) return;
        DesktopDiagnostics.Lifecycle("锁定工作区");

        var previousWorkspace=workspace!;
        idle?.Stop();
        try
        {
            System.Windows.Input.InputManager.Current.PreProcessInput-=InputActivity;
            previousWorkspace.Hide();
            try { previousWorkspace.PrepareLock(); }
            catch(Exception error) { DesktopComposition.LogFailure("准备锁定", error); }
        }
        finally
        {
            // 即使页面清理失败，也必须先锁保险库并销毁旧工作区；绝不能因此退出进程。
            try { vault?.Lock(); }
            catch(Exception error) { DesktopComposition.LogFailure("锁定保险库", error); }
            try { previousWorkspace.Close(); }
            catch(Exception error) { DesktopComposition.LogFailure("锁定时关闭工作区", error); }
            workspace=null;
            if(!lifecycle.CompleteLock())
                DesktopComposition.LogFailure("完成锁定", new InvalidOperationException("桌面锁定状态转换失败。"));
        }

        // 锁定只结束工作区会话；进程继续存活并进入独立身份验证阶段。
        try { OpenWorkspace(); }
        catch(Exception error)
        {
            DesktopComposition.LogFailure("重新打开工作区", error);
            RequestExit(1);
        }
    }
    /// <summary>退出时清空日志资源，令牌随窗口会话释放。</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        if(lifecycle.State!=DesktopLifecycleState.Updating) lifecycle.TryBeginExit();
        if(!exitResourcesReleased)
        {
            exitResourcesReleased=true;
            idle?.Stop();
            try { workspace?.PrepareLock(); }
            catch { /* 退出时继续释放保险库；附件正文不会写入持久存储。 */ }
            Microsoft.Win32.SystemEvents.SessionSwitch-=SessionChanged;
            Microsoft.Win32.SystemEvents.PowerModeChanged-=PowerChanged;
            System.Windows.Input.InputManager.Current.PreProcessInput-=InputActivity;
            try { vault?.Lock(); } catch { /* 退出时仍继续释放其他进程资源。 */ }
            try { vault?.Dispose(); } catch { /* 保险库释放失败不能阻止组合根清理。 */ }
            DesktopComposition.Log.LogInformation("桌面退出 退出码={ExitCode} 更新重启={Updating} 进程={Pid}",
                e.ApplicationExitCode, lifecycle.State == DesktopLifecycleState.Updating, Environment.ProcessId);
            try { DesktopComposition.Shutdown(); } catch { /* 进程退出不能因某个清理器异常而中断。 */ }
        }
        DispatcherUnhandledException -= OnDispatcherFailure;
        AppDomain.CurrentDomain.UnhandledException -= OnProcessFailure;
        TaskScheduler.UnobservedTaskException -= OnTaskFailure;
        base.OnExit(e);
        desktopReady?.Dispose();
        versionLease?.Dispose();
        LaunchUpdatedDesktop();
    }

    private void RequestExit(int exitCode=0)
    {
        lifecycle.TryBeginExit();
        Shutdown(exitCode);
    }

    private string? updatedDesktopExecutable;
    private DesktopStartupConfirmation.Attempt? pendingLaunch;

    internal void ReportStartupPlugins(IEnumerable<CRS.PluginHost.PluginStatus>? statuses)
    {
        if (startupReceipt is not { } receipt) return;
        startupReceipt = null;
        try { StartupDetail = DesktopStartupConfirmation.Current.ReportPlugins(receipt, statuses); }
        catch (Exception error)
        {
            StartupDetail = "本次更新已启动，无法确认插件核验记录。请查看插件管理。";
            DesktopComposition.LogFailure("写入插件核验回执", error);
        }
    }
    private IReadOnlyDictionary<string, CRS.PluginHost.DesktopPluginUpdateStore>? desktopPluginUpdates;

    internal IReadOnlyDictionary<string, CRS.PluginHost.DesktopPluginUpdateStore> GetDesktopPluginUpdates(string storage) =>
        desktopPluginUpdates ??= CRS.PluginHost.DesktopPluginChannelRegistry.All
            .ToDictionary(channel => channel.Id, channel => new CRS.PluginHost.DesktopPluginUpdateStore(storage,
                DesktopUpdateService.CurrentVersion, typeof(App).Module.ModuleVersionId, CRS.Worker.Ipc.WorkerProtocol.Version, channel));

    internal void RestartWithDesktopUpdate(string executable, Version? expectedVersion = null)
    {
        if(!System.IO.Path.IsPathFullyQualified(executable) || !System.IO.File.Exists(executable))
            throw new InvalidOperationException("未找到已安装的新版本，请从开始菜单打开小财牛。");
        // 同一宿主仅重启插件时没有桌面版本切换。
        var attempt = expectedVersion is null ? null : DesktopStartupConfirmation.Current.Prepare(
            Environment.ProcessPath ?? throw new InvalidOperationException("无法确认当前桌面程序路径。"), executable, expectedVersion);
        if(!lifecycle.TryBeginUpdate())
            throw new InvalidOperationException("当前桌面生命周期不允许切换到更新重启。");
        pendingLaunch = attempt;
        updatedDesktopExecutable=executable;
    }

    private void LaunchUpdatedDesktop()
    {
        if (lifecycle.State!=DesktopLifecycleState.Updating ||
            System.Threading.Interlocked.Exchange(ref updatedDesktopExecutable, null) is not { } executable) return;
        try
        {
            if (pendingLaunch is { } attempt)
            {
                // 业务资源已释放，独立前台线程只等待启动回执，不占用 WPF 调度器。
                new Thread(() =>
                {
                    try
                    {
                        var outcome = DesktopStartupConfirmation.Current.Launch(attempt);
                        if (outcome == DesktopStartupConfirmation.Outcome.DefaultUnchanged)
                            MessageBox.Show($"已尝试重新打开旧版，未能确认开始菜单已恢复。必要时请从以下位置启动旧版：\n{attempt.Previous}", "桌面更新");
                        else if (outcome is DesktopStartupConfirmation.Outcome.TimedOut or DesktopStartupConfirmation.Outcome.Invalid)
                            MessageBox.Show("新版启动状态尚未确认，请检查登录窗口。已保留原版本和启动记录。", "桌面更新");
                    }
                    catch (Exception error)
                    {
                        System.Diagnostics.Trace.TraceError("桌面启动确认失败：{0}", error.GetType().Name);
                        MessageBox.Show($"新版启动未确认。请先检查新版是否已打开，原程序仍保留在 {attempt.Previous}。", "桌面更新");
                    }
                }) { Name = "DesktopStartupConfirmation" }.Start();
                return;
            }
            using var launched = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable)
            {
                WorkingDirectory = System.IO.Path.GetDirectoryName(executable)!,
                UseShellExecute = false
            }) ?? throw new InvalidOperationException("未能启动新版桌面进程。");
        }
        catch (Exception error)
        {
            DesktopComposition.LogFailure("重启桌面", error);
            System.Windows.MessageBox.Show("请从开始菜单打开「小财牛 (CRSTool)」。", "新版本未能启动");
        }
    }
}
