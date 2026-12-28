using System;
using System.Windows;
using System.Windows.Controls;
using CRS.DesktopClient.ViewModels;

namespace CRS.DesktopClient.Views.Settings;

/// <summary>Storage 设置子视图。字段和密码框始终保留在一个窗口实例中，锁定时由主窗口主动清理。</summary>
public partial class StorageSettingsView : UserControl
{
    public StorageSettingsView() => InitializeComponent();
    public void ClearPassword() => ConnectionPassword.Clear();
    private void OnPassword(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel model) model.DatabasePassword = ConnectionPassword.Password;
    }
    private DatabaseBackupViewModel? backup;
    private Services.DatabaseSandbox? session;
    private bool closed, switching;
    internal event Action? ModeChanged;
    internal bool BackupBusy=>backup?.IsBusy==true;
    internal bool NormalMode=>session==null && !switching && !BackupBusy && backup?.RestoreStarted!=true;

    internal void AttachBackup(DatabaseBackupViewModel model)
    {
        backup=model;
        CurrentPanel.DataContext=BackupPanel.DataContext=model;
        model.SensitiveCleared+=ClearRestore;
        model.PropertyChanged+=OnBackupChanged;
        model.RestoreStarting+=RefreshMode;
        RefreshMode();
    }
    private void OnBackupChanged(object? sender,System.ComponentModel.PropertyChangedEventArgs args)
    {
        if(args.PropertyName==nameof(DatabaseBackupViewModel.IsBusy))RefreshMode();
        if(args.PropertyName==nameof(DatabaseBackupViewModel.Status) && BackupPanel.IsVisible)
            Dispatcher.InvokeAsync(()=>{if(!closed)BackupStatus.BringIntoView();},System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private void RefreshMode()
    {
        if(closed)return;
        var isolated=session!=null || switching;
        var restoring=backup?.RestoreStarted==true;
        SandboxEntry.Visibility=NormalPanel.Visibility=isolated||restoring?Visibility.Collapsed:Visibility.Visible;
        CurrentPanel.Visibility=backup==null?Visibility.Collapsed:Visibility.Visible;
        CreatePanel.Visibility=restoring?Visibility.Collapsed:Visibility.Visible;
        NormalPanel.IsEnabled=SandboxEntry.IsEnabled=!BackupBusy;
        BackupPanel.Visibility=isolated||backup==null?Visibility.Collapsed:Visibility.Visible;
        SandboxPanel.Visibility=isolated?Visibility.Visible:Visibility.Collapsed;
        ModeChanged?.Invoke();
    }
    private void Progress(bool busy,string message)
    {
        SandboxProgress.Visibility=busy?Visibility.Visible:Visibility.Collapsed;
        Cases.IsEnabled=TestAll.IsEnabled=!busy && session!=null;
        SandboxStatus.Text=message;
    }
    private async void OnEnter(object sender,RoutedEventArgs e)
    {
        if(!NormalMode||closed)return;
        switching=true;
        backup?.ClearSensitive();
        RefreshMode();
        ledgerResult.Text=watchResult.Text=nationalResult.Text="待测试";
        Progress(true,"正在创建本机 PostgreSQL 临时实例和三个独立仓储，可能需要几分钟…");
        try
        {
            var next=session=new Services.DatabaseSandbox();
            if(await next.ReceiveAsync()!="ready")throw new InvalidOperationException();
            if(session==next && !closed) Progress(false,"测试库已就绪。可以单独测试，也可以运行全部三项。");
        }
        catch(Exception error)
        {
            if(!closed && switching)
                await Leave(error is System.IO.FileNotFoundException ? "未安装 PostgreSQL 隔离测试组件。" : "无法启动临时实例，请检查测试组件和临时目录权限。");
        }
    }
    private async void OnRun(object sender,RoutedEventArgs e)
    {
        if(session is not {} active || !TestAll.IsEnabled || sender is not FrameworkElement {Tag:string test})return;
        var failed=false;
        try
        {
            foreach(var (key,label,output) in new[]{("ledger","税务交易",ledgerResult),("watch","雪球",watchResult),("national","国家队",nationalResult)})
            {
                if(test!="all" && test!=key)continue;
                Progress(true,"正在测试"+label+"…");
                output.Text="正在写入并回读…";
                var result=await active.ReceiveAsync(key);
                if(session!=active||closed)return;
                var ok=result.StartsWith("ok ",StringComparison.Ordinal);
                failed|=!ok;
                output.Text=ok?"通过 · "+result[3..]:"测试失败，请退出后重新进入。";
            }
            Progress(false,failed?"有测试未通过，请查看各项结果。":"本次测试通过，样本仅保留在当前临时实例。");
        }
        catch(Exception){if(!closed && session==active)await Leave("临时实例连接中断，已退出测试。");}
    }
    private async void OnExit(object sender,RoutedEventArgs e)=>await Leave("");
    private async Task Leave(string message)
    {
        var active=session;
        session=null;
        switching=false;
        ExitSandbox.IsEnabled=false;
        Progress(true,"正在停止临时实例并清理样本…");
        if(active!=null && !await active.CloseAsync())message+=" 未确认临时实例清理完成。";
        if(closed)return;
        ExitSandbox.IsEnabled=true;
        RefreshMode();
        SandboxNotice.Visibility=Visibility.Visible;
        SandboxNotice.Text=message.Length==0?"已退出测试，临时样本已清除。":message;
    }
    internal void Shutdown()
    {
        closed=true;
        if(session is {} active){session=null;_=active.CloseAsync();}
        if(backup!=null)
        {
            backup.PropertyChanged-=OnBackupChanged;
            backup.RestoreStarting-=RefreshMode;
            backup.CancelPending();
            backup.SensitiveCleared-=ClearRestore;
        }
        ClearRestore();
    }
    private void ClearRestore(){RestoreSecretInput.Clear();RestorePasswordInput.Clear();}
    private void OnSecret(object sender,RoutedEventArgs e){if(backup!=null)backup.RestoreSecret=RestoreSecretInput.Password;}
    private void OnPasswordRestore(object sender,RoutedEventArgs e){if(backup!=null)backup.NewPassword=RestorePasswordInput.Password;}
    private void OnSelectBackup(object sender,RoutedEventArgs e)
    {
        var dialog=new Microsoft.Win32.SaveFileDialog{Filter="加密备份|*.crsbak",FileName="CRS_Backup.crsbak"};
        if(backup!=null && dialog.ShowDialog(Window.GetWindow(this))==true)backup.BackupDestination=dialog.FileName;
    }
    private void OnSelectRestore(object sender,RoutedEventArgs e)
    {
        var dialog=new Microsoft.Win32.OpenFileDialog{Filter="加密备份|*.crsbak"};
        if(backup!=null && dialog.ShowDialog(Window.GetWindow(this))==true)backup.RestoreSource=dialog.FileName;
    }
    private void OnSelectTarget(object sender,RoutedEventArgs e)
    {
        var dialog=new Microsoft.Win32.OpenFolderDialog{Title="选择新的空目录用于恢复备份"};
        if(backup!=null && dialog.ShowDialog(Window.GetWindow(this))==true)backup.RestoreTarget=dialog.FolderName;
    }
}
