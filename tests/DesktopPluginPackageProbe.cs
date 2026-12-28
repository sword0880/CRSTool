using CRS.Worker.Ipc;

// 使用与日常 WPF 测试相同的子进程隔离、超时和两次启动检查。
if (args is ["--desktop-plugin-package-checks", var plugins, var archive, var version])
{
    Console.WriteLine($"Desktop {typeof(CRS.DesktopClient.App).Assembly.GetName().Version}, IPC {typeof(WorkerProtocol).Assembly.GetName().Version}");
    await DesktopPluginUpdateChecks.RunInChildAsync("--desktop-plugin-package-probe", plugins, archive, version);
}
else if (args is ["--desktop-plugin-package-probe", var storage, var root, var zip, var candidate])
{
    await DesktopPluginUpdateChecks.VerifyPublishedPackageAsync(storage, root, zip, Version.Parse(candidate));
}
else throw new ArgumentException("独立插件验收参数无效。");
