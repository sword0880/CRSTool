using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;

/// <summary>用合成服务渲染设置，隔离测试选项显式启动专用 PostgreSQL 实例。</summary>
internal static class DatabaseBackupViewChecks
{
    public static void Run(string directory,bool sandbox=false)
    {
        Exception? failure=null;
        var thread=new Thread(()=>
        {
            var app=new System.Windows.Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary{Theme=Wpf.Ui.Appearance.ApplicationTheme.Light});
            app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
            app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/CRS.Desktop.Wpf;component/Styles/BrandPalette.xaml")});
            app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/CRS.Desktop.Wpf;component/Styles/SharedStyles.xaml")});
            var vault=new VaultInteractionChecks.FakeVault{BackupCapacity=new(128*1024*1024,2L*1024*1024*1024)};
            vault.CompleteEnrollmentAsync(true).GetAwaiter().GetResult();
            var model=new DatabaseBackupViewModel(vault,new DatabaseBackupChecks.Settings(),"D:/Synthetic/CurrentDatabase")
            {BackupDestination="D:/Synthetic/Backups/current.crsbak",RestoreSource="D:/Synthetic/Backups/previous.crsbak",RestoreTarget="D:/Synthetic/RestoredDatabase"};
            var settings=SettingsViewChecks.ForBackup(vault,new DatabaseBackupChecks.Settings());
            settings.SelectedSection=settings.Sections.Single(x=>x.Key=="storage");
            var window=new SettingsWindow(settings){ShowInTaskbar=false,ShowActivated=false};
            window.AttachBackup(model);
            var storage=(CRS.DesktopClient.Views.Settings.StorageSettingsView)window.FindName("StorageSection");
            window.Loaded+=async(_,_)=>
            {
                try
                {
                    Directory.CreateDirectory(directory);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    if(window.Title!="设置"||storage.FindName("BackupPanel") is not StackPanel{IsVisible:true} ||
                        storage.FindName("DatabaseManagementButton")!=null || storage.FindName("EnterSandbox") is not Button{IsVisible:true})
                        throw new InvalidOperationException("设置中未集成备份与隔离测试。");
                    var close=(Button)window.FindName("SaveSettingsButton");
                    if(sandbox)
                    {
                        void Click(string name)
                        {
                            var button=(Button)storage.FindName(name);
                            if(!button.IsEnabled||!button.IsVisible)throw new InvalidOperationException(name);
                            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,button));
                        }
                        async Task Wait(Func<bool> condition)
                        {
                            using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(5));
                            while(!condition())await Task.Delay(150,deadline.Token);
                            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                        }
                        var panel=(FrameworkElement)storage.FindName("SandboxPanel");
                        var backup=(FrameworkElement)storage.FindName("BackupPanel");
                        var run=(Button)storage.FindName("TestAll");
                        var draft=settings.DatabaseDirectory;
                        Click("EnterSandbox");
                        await Wait(()=>run.IsEnabled||!panel.IsVisible);
                        if(!panel.IsVisible)throw new Exception(((TextBlock)storage.FindName("SandboxNotice")).Text);
                        if(backup.IsVisible||close.IsEnabled)throw new Exception("隔离期间仍可操作正式设置。");
                        Click("TestAll");
                        await Wait(()=>run.IsEnabled||!panel.IsVisible);
                        Capture(window,Path.Combine(directory,"sandbox.png"));
                        foreach(var name in new[]{"ledgerResult","watchResult","nationalResult"})
                        {
                            var result=((TextBlock)storage.FindName(name)).Text;
                            if(!result.StartsWith("通过"))throw new Exception(name+" 测试失败。");
                            Console.WriteLine(result);
                        }
                        Click("ExitSandbox");
                        await Wait(()=>!panel.IsVisible);
                        if(!backup.IsVisible||!close.IsEnabled||settings.DatabaseDirectory!=draft||
                            !((TextBlock)storage.FindName("SandboxNotice")).Text.Contains("已清除"))throw new Exception("未返回原设置。");
                        Console.WriteLine("PASS 实例启动、三项读写、关闭清理及设置恢复。");
                        return;
                    }
                    foreach(var size in new[]{(Width:860d,Height:640d),(Width:1040d,Height:780d),(Width:1240d,Height:900d)})
                    {
                        window.Width=size.Width;window.Height=size.Height;window.UpdateLayout();
                        if(close.TranslatePoint(new Point(0,close.ActualHeight),window).Y>window.ActualHeight)
                            throw new InvalidOperationException("关闭按钮被滚动内容挤出窗口。");
                        Capture(window,Path.Combine(directory,$"database-backup-{size.Width:0}.png"));
                    }
                    window.Width=940;((ScrollViewer)window.FindName("SectionContentScroll")).ScrollToEnd();window.UpdateLayout();
                    Capture(window,Path.Combine(directory,"database-restore-940.png"));
                    var secret=(PasswordBox)storage.FindName("RestoreSecretInput");var password=(PasswordBox)storage.FindName("RestorePasswordInput");
                    secret.Password="synthetic-secret";password.Password="synthetic-new-password";
                    await model.BackupCommand.ExecuteAsync(null);
                    if(vault.BackupRequests.Count!=1||secret.Password.Length!=0||password.Password.Length!=0)
                        throw new InvalidOperationException("备份命令未接通或操作后恢复凭证未清理。");
                    vault.BeforeBackup=token=>Task.Delay(Timeout.Infinite,token);
                    secret.Password="synthetic-secret";password.Password="synthetic-new-password";
                    var pending=model.BackupCommand.ExecuteAsync(null);window.AbortForLock();await pending;
                    if(model.IsBusy||model.RestoreSecret.Length!=0||model.NewPassword.Length!=0||secret.Password.Length!=0||password.Password.Length!=0)
                        throw new InvalidOperationException("锁定未取消数据库操作或清空凭证。");
                }
                catch(Exception error){failure=error;}
                finally{window.Close();app.Shutdown();}
            };
            app.Run(window);
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();thread.Join();
        if(failure is not null)throw new InvalidOperationException("设置内数据库管理验收失败。",failure);
        if(!sandbox)Console.WriteLine("PASS 设置内数据库管理，860/1040/1240 DIP 布局、备份接线、锁定取消与凭证清理。");
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
        {var child=VisualTreeHelper.GetChild(root,i);yield return child;foreach(var nested in Descendants(child))yield return nested;}
    }
    private static void Capture(Window window,string path)
    {
        window.UpdateLayout();var bitmap=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(window);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));using var output=File.Create(path);encoder.Save(output);
    }
}
