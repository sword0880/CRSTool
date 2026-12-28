using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;

/// <summary>仅用合成服务检查独立数据库窗口；不打开真实数据库、不执行真实备份或恢复。</summary>
internal static class DatabaseBackupViewChecks
{
    public static void Run(string directory)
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
        Console.WriteLine("PASS 设置内数据库管理，860/1040/1240 DIP 布局、备份接线、锁定取消与凭证清理。");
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
