using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
using CRS.DesktopClient.Views;
using CRS.Installer.Core.Transactions;
using CRS.PluginHost;

internal static partial class DesktopPluginUpdateChecks
{
    internal static async Task ResearchSwapAsync(string storage, string bundled, string watchZip, string equityZip)
    {
        var watch = DesktopPluginChannel.Xueqiu;
        var equity = DesktopPluginChannel.From("crs.equity-research");
        var candidates = new[] { (watch, watchZip), (equity, equityZip) };
        var expected = new Dictionary<string, string>();
        PluginRuntime StartHost() => new(bundled, storage, validatePage: ValidateHostedPageAsync, hostVersion: Host,
            desktopUpdates: candidates.ToDictionary(pair => pair.Item1.Id, pair => Store(storage, pair.Item1)));
        await using var runtime = StartHost();
        await runtime.StartAsync();
        var shell = new MainWindow(new ShellViewModel(new FakeUseCases(), new SilentInteraction()), false, () => null, _ => { });
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        void Set(string field, object? value) => typeof(MainWindow).GetField(field, flags)!.SetValue(shell, value);
        var apply = typeof(MainWindow).GetMethod("TryApplyHotPluginAsync", flags)!;
        Task<PluginHotSwapResult> Apply(string id) =>
            (Task<PluginHotSwapResult>)apply.Invoke(shell, [id, CancellationToken.None])!;
        // 只挂载历史观点面板。模拟已选中选股页，不加载会查询真实 Worker 的实时工作区。
        Set("plugins", runtime);
        var overlay = new Window
        {
            Style = null, ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 1040, Height = 700,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = -12000
        };
        try
        {
            overlay.Show();
            foreach (var (channel, path) in candidates)
            {
                var active = runtime.Statuses.Single(s => s.Id == channel.Id && s.State == PluginState.Started);
                var current = Version.Parse(active.Version ?? throw new Exception("已启动插件缺少版本。"));
                var store = Store(storage, channel);
                var bytes = File.ReadAllBytes(path);
                var version = ReadArchiveVersion(bytes);
                if (version <= current) throw new Exception("需要更高版本的独立候选包。");
                using var http = new HttpClient(new FakeGitHub(version, bytes, channel)
                    { CandidateMetadata = File.ReadAllBytes(path + ".json") });
                await StageAsync(new DesktopPluginReleaseService(http, Host), current, store);
                var pending = store.PendingForHotSwap() ?? throw new Exception("未发现待切换版本。");
                if (store.VerifyPendingForHotSwap(pending).Version != version.ToString(3))
                    throw new Exception("候选版本不一致。");
                expected.Add(channel.Id, version.ToString(3));
            }

            foreach (var (channel, _) in candidates)
            {
                var routes = runtime.Pages.Where(p => p.PluginId == channel.Id).ToDictionary(p => p.Route);
                var peer = channel == watch ? equity : watch;
                var peerPages = runtime.Pages.Where(p => p.PluginId == peer.Id).ToArray();
                if (routes.Count == 0 || peerPages.Length == 0) throw new Exception("两个插件均须提供页面。");
                Set("activeHostedPluginId", equity.Id);
                await VisitSnapshotAsync(shell, overlay);
                if ((await Apply(channel.Id)).State != PluginHotSwapState.Deferred ||
                    ReadPluginJournal(storage, channel)?.Stage != InstallationStage.Staged)
                    throw new Exception("浏览期间未保留候选。");
                await ReturnAsync(overlay);
                Set("activeHostedPluginId", null);
                var result = await Apply(channel.Id);
                if (result.State != PluginHotSwapState.Activated ||
                    ReadPluginJournal(storage, channel)?.Stage != InstallationStage.Committed)
                    throw new Exception("空闲切换失败：" + result.Message, result.Failure);
                var after = runtime.Pages.Where(p => p.PluginId == channel.Id).ToArray();
                if (!routes.Keys.Order().SequenceEqual(after.Select(p => p.Route).Order()) ||
                    after.Any(p => ReferenceEquals(routes[p.Route].Contribution, p.Contribution)) ||
                    !peerPages.SequenceEqual(runtime.Pages.Where(p => p.PluginId == peer.Id)))
                    throw new Exception("热切换后路由或对侧插件发生异常。");
                Set("activeHostedPluginId", equity.Id);
                await VisitSnapshotAsync(shell, overlay);
                await ReturnAsync(overlay);
                Set("activeHostedPluginId", null);
                Console.WriteLine($"PASS {channel.Id} {expected[channel.Id]} 浏览时延后、退出后激活，切换前后观点可返回。");
            }
        }
        finally
        {
            overlay.Close();
            Set("plugins", null);
            shell.PrepareLock();
            shell.Close();
            await shell.CloseCleanup;
        }
        await runtime.DisposeAsync();
        // 新进程先读，避免同进程回退把重启证据也改掉。
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException();
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(DesktopPluginUpdateChecks).Assembly.Location);
        foreach (var arg in new[] { "--research-swap-reopen", storage, bundled, expected[watch.Id], expected[equity.Id] })
            info.ArgumentList.Add(arg);
        using var child = Process.Start(info) ?? throw new Exception("无法启动隔离重启检查。");
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } }
        if (child.ExitCode != 0) throw new Exception("新进程未能使用已提交插件。");
        Console.WriteLine("PASS 新进程启动后保留两个活动版本。");

        static int Generations() => System.Runtime.Loader.AssemblyLoadContext.All.Count(context =>
            context.Name?.StartsWith("CRS.PluginGeneration.", StringComparison.Ordinal) == true);
        var generations = Generations();
        if (generations < 2) throw new Exception("未观察到两个隔离加载代次。");
        for (var pass = 0; pass < 2; pass++)
        {
            await CheckResearchRestartAsync(storage, bundled, expected[watch.Id], expected[equity.Id]);
            if (Generations() != generations) throw new Exception("重建宿主重复分配不可回收的加载上下文。");
        }
        Console.WriteLine($"PASS 同进程两次重建插件宿主后保留两个活动版本，隔离加载代次数保持 {generations}。");

        // 仅在临时独立包中添加清单外文件，验证复用已加载代次时仍会拒绝磁盘内容变动。
        var directory = PackageVerifier.Resolve(Store(storage, watch).PackageRoot, watch.Id + "/" + expected[watch.Id]);
        using var extra = new FileStream(Path.Combine(directory, "unlisted.txt"), FileMode.CreateNew, FileAccess.Write,
            FileShare.Read, 4096, FileOptions.DeleteOnClose);
        await using var rejected = StartHost();
        await rejected.StartAsync();
        var status = rejected.Statuses.Single(s => s.Id == watch.Id);
        if (status.State != PluginState.Started || status.Version == expected[watch.Id] ||
            string.IsNullOrEmpty(status.RecoveryMessage) ||
            !rejected.Statuses.Any(s => s.Id == equity.Id && s.State == PluginState.Started && s.Version == expected[equity.Id]))
            throw new Exception("清单外文件未触发单插件回退，或影响了另一插件。");
        Console.WriteLine("PASS 清单外文件阻止复用雪球代次，选股仍使用已提交版本。");
    }

    internal static async Task CheckResearchRestartAsync(string storage, string bundled, string watchVersion, string equityVersion)
    {
        var channels = new[] { (DesktopPluginChannel.Xueqiu, watchVersion), (DesktopPluginChannel.From("crs.equity-research"), equityVersion) };
        await using var restarted = new PluginRuntime(bundled, storage, validatePage: ValidateHostedPageAsync, hostVersion: Host,
            desktopUpdates: channels.ToDictionary(pair => pair.Item1.Id, pair => Store(storage, pair.Item1)));
        await restarted.StartAsync();
        foreach (var (channel, version) in channels)
        {
            var status = restarted.Statuses.Single(s => s.Id == channel.Id);
            if (status.State != PluginState.Started || status.Version != version)
                throw new Exception($"重建宿主未保留 {channel.Id} {version}，实际 {status.Version} {status.State} {status.RecoveryMessage}", status.Failure);
        }
    }

    private static async Task VisitSnapshotAsync(MainWindow shell, Window overlay)
    {
        var snapshot = JsonSerializer.Serialize(new
        {
            Market = "HK", Code = "HK.00700", RunId = "fixture", From = "2025-01-01", AsOf = "2025-01-30", Days = 30,
            Rows = new[] { "2025-01-30T15:59:59Z", "2025-01-30T16:00:00Z" }.Select(t => new
                { Account = "123456", Author = "合成", Time = t, Kind = "提及", Text = "样本", Url = "https://xueqiu.com/123456/987654" })
        });
        var open = typeof(MainWindow).GetMethod("OpenMentionView", BindingFlags.NonPublic | BindingFlags.Instance)!;
        if (open.Invoke(shell, [snapshot]) is not DockPanel view) throw new Exception("当前宿主无法打开历史观点。");
        overlay.Content = view;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!view.IsLoaded || view.Children.OfType<ListBox>().Single().Items.Count != 1 || open.Invoke(shell, [snapshot]) != null)
            throw new Exception("历史观点日期裁剪或防重入异常。");
    }

    private static async Task ReturnAsync(Window overlay)
    {
        var previous = (FrameworkElement)overlay.Content;
        overlay.Content = null;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (previous.IsLoaded) throw new Exception("历史观点返回后未卸载。");
    }
}
