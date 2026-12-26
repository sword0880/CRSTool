using System.IO;
using System.Windows;
using System.Windows.Threading;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.Views;
using CRS.Infrastructure;

namespace CRS.DesktopClient;

public partial class App
{
    internal static App Isolated(string profile) => new()
    {
        vault = new VaultManager(),
        vaultSettings = new DesktopSettingsStore(profile)
    };
}

// 只在演练构建中替换入口，运行真实 App、认证窗口、启动监视器和恢复进程。
internal static class RecoveryFixture
{
    [STAThread]
    public static int Main(string[] args)
    {
        var sandbox = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!.Parent!.FullName;
        var profile = Path.Combine(sandbox, "TestProfile");
        if (!Directory.Exists(profile)) return 91;
        if (args is ["--monitor", var version] && version is "7.8.2" or "7.8.3")
        {
            // 只有提权边界由演练进程接管。版本与事务绑定使用正式逻辑。
            var monitor = new DesktopStartupConfirmation(Path.Combine(profile, "attempts"), request =>
                DesktopDefaultRollback.CaptureMachine(request,Path.Combine(sandbox,"Desktop"),(id,previous) =>
                    File.WriteAllLines(Path.Combine(profile,"restore-" + version),[id.ToString("N"),previous])));
            var target = Path.Combine(sandbox, "Desktop", version, "CRS.Desktop.Wpf.exe");
            var attempt = monitor.Prepare(Environment.ProcessPath!, target, Version.Parse(version));
            return monitor.Launch(attempt) == DesktopStartupConfirmation.Outcome.Exited ? 0 : 92;
        }
        var app = App.Isolated(profile);
        app.InitializeComponent();
        if (DesktopStartupConfirmation.ParseAttempt(args) is not null)
            app.Startup += (_, _) => Environment.Exit(79);
        EventManager.RegisterClassHandler(typeof(VaultWindow), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                var gate = (VaultWindow)sender;
                gate.ShowInTaskbar = false;
                gate.Left = gate.Top = -20000;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                var deadline = DateTime.UtcNow.AddSeconds(90);
                timer.Tick += (_, _) =>
                {
                    if (!File.Exists(Path.Combine(profile, $"close-{Environment.ProcessId}")) &&
                        DateTime.UtcNow < deadline) return;
                    timer.Stop();
                    gate.Close();
                };
                timer.Start();
            }));
        return app.Run();
    }
}
