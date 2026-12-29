using System.IO;
using CRS.DesktopClient.Composition;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;
using CRS.PluginHost;
using CRS.Worker.Ipc;

internal static class DesktopLogChecks
{
    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("CRS.DesktopLogs-");
        const string secret = "private-marker";
        try
        {
            var store = DesktopComposition.CreateSettings(root.FullName);
            var config = store.Load() with { LoggingEnabled = true, LogLevel = "Info" };
            await store.SaveAsync(config);
            DesktopDiagnostics.Lifecycle("启动");
            DesktopDiagnostics.Page("DebugOnly");
            DesktopComposition.LogFailure("关闭工作区", new IOException(secret));
            var tracker = new WorkerConnectionLog();
            var now = DateTimeOffset.UtcNow;
            var normal = new BackgroundResponse(WorkerProtocol.Version, Guid.NewGuid(), "Ok",
                new("Running", now, now, 321, Sources: [])
                { WorkerBuild = WorkerProtocol.BuildIdentity, WorkerVersion = WorkerProtocol.PairedWorkerVersion.ToString() },
                Plugins: [], Payload: secret);
            tracker.Health(normal);
            for (var i = 0; i < 30; i++)
                tracker.Health(normal with { RequestId = Guid.NewGuid(), Health = normal.Health! with { ObservedUtc = now.AddSeconds(i) } });
            tracker.Disconnected(new TimeoutException(secret));
            tracker.Disconnected(new TimeoutException(secret));
            tracker.Health(normal);
            tracker.Activity(false, new InvalidDataException(secret));
            tracker.Activity(false, new InvalidDataException(secret));
            tracker.Activity(true);
            tracker.Health(normal with { Code = "ProtocolMismatch" });
            tracker.Health(normal with { Health = normal.Health! with { State = secret, WorkerVersion = secret } });

            await store.SaveAsync(config with { LogLevel = "Debug" });
            var workspace = new WorkspaceState(new FakeUseCases(), new LogInteraction());
            await workspace.RunAsync(() => Task.CompletedTask, "CalculateAsync");
            await workspace.RunAsync(() => throw new OperationCanceledException(secret), secret);
            await workspace.RunAsync(() => throw new IOException(secret), "ExportAsync");
            DesktopDiagnostics.Page("DashboardPage");
            const string watch = "crs.xueqiu-watch";
            DesktopDiagnostics.LoadPhase(watch, "加载程序集", 1074, null);
            DesktopDiagnostics.LoadPhase(watch, "验证页面", 89, new InvalidDataException(secret));
            DesktopDiagnostics.PageSample(watch, false, ("导航", "组合追踪", "Ok", 0, null, 0, default));
            DesktopDiagnostics.PageSample(watch, false, ("接口", "portfolio-list", "Ok", 140, 13, 2, Guid.NewGuid()));
            DesktopDiagnostics.PageSample(watch, true, ("接口", "overview", "PluginBusy", 2900, null, 3, Guid.NewGuid()));
            DesktopDiagnostics.PageSample(watch, false, ("加载", "加载组合", "Ok", 340, 0, 0, default));
            DesktopDiagnostics.PageSample(secret, false, ("接口", secret, secret, 0, null, 0, default));
            DesktopDiagnostics.PageSample(watch, true, (secret, "overview", "Ok", 0, null, 0, default));
            tracker.Disconnected(new BackgroundServiceException("ResponseTimedOut", Guid.NewGuid(), false, secret));
            tracker.Disconnected(new BackgroundServiceException("ResponseTimedOut", Guid.NewGuid(), false, secret));
            DesktopDiagnostics.Plugins([
                new("crs.xueqiu-watch", secret) { State = PluginState.Started, Version = "1.2.3" },
                new(secret, secret) { State = PluginState.Failed, Error = "FileLoadException", Version = secret }
            ], 15);
            tracker.Health(normal);
            await store.SaveAsync(config);
            tracker.Health(normal);
            await store.SaveAsync(config with { LoggingEnabled = false });
            DesktopComposition.LogFailure("禁用后", new IOException(secret));
            tracker.Disconnected(new TimeoutException(secret));
            var lines = File.ReadAllLines(Path.Combine(config.LogDirectory, "crs.log"));
            void Expect(string part, int count = 1)
            {
                if (lines.Count(line => line.Contains(part)) != count)
                    throw new InvalidOperationException($"日志检查失败，{part} 应出现 {count} 行。");
            }
            Expect("|Info|桌面 阶段=启动 版本=");
            Expect("|Error|桌面操作失败 阶段=关闭工作区 类别=IOException");
            Expect("|Info|Worker 健康 状态=Running", 4);
            Expect("|Warn|Worker 健康 状态=TimeoutException");
            Expect("状态=Running 上次=TimeoutException");
            Expect("|Warn|Worker 任务快照 状态=InvalidDataException");
            Expect("|Info|Worker 任务快照 状态=正常");
            Expect("|Warn|Worker 健康 状态=ProtocolMismatch");
            Expect("|Debug|打开页面 页面=DashboardPage");
            Expect("|Info|插件加载 插件=crs.xueqiu-watch 阶段=加载程序集 耗时毫秒=1074 结果=Ok");
            Expect("|Warn|插件加载 插件=crs.xueqiu-watch 阶段=验证页面 耗时毫秒=89 结果=InvalidDataException");
            Expect("场景=运行 操作=组合追踪 结果=Ok");
            Expect("操作=portfolio-list 结果=Ok 耗时毫秒=140 条数=13 重试=2");
            Expect("|Warn|插件接口 插件=crs.xueqiu-watch 场景=预检 操作=overview 结果=PluginBusy");
            Expect("操作=加载组合 结果=Ok 耗时毫秒=340 条数=0");
            Expect("|Warn|Worker 健康 状态=ResponseTimedOut");
            Expect("|Debug|操作完成 操作=导入核算 耗时毫秒=");
            Expect("|Debug|操作取消 操作=工作区操作 耗时毫秒=");
            Expect("|Warn|操作失败 操作=导出表格 类别=IOException 耗时毫秒=");
            Expect("|Debug|桌面插件 插件=crs.xueqiu-watch");
            Expect("|Error|桌面插件 插件=未识别");
            Expect("类别=FileLoadException");
            Expect("插件加载完成 启动=1 禁用=0 失败=1");
            Expect("耗时毫秒=15");
            Expect("DebugOnly", 0);
            Expect("禁用后", 0);
            Expect(secret, 0);
            Console.WriteLine("PASS 桌面日志分级、阶段、插件、Worker 断线去重与恢复、脱敏和即时关闭");
        }
        finally
        {
            DesktopComposition.Shutdown();
            root.Delete(true);
        }
    }

    private sealed class LogInteraction : IUserInteraction
    {
        public string[] PickFiles(string filter, bool multiple) => [];
        public string? SaveFile(string filter, string fileName) => null;
        public void ShowError(string message) { }
        public void OpenFolder(string path) => throw new NotSupportedException();
    }
}
