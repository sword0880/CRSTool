using CRS.Worker.PluginRunner;

// Linux Runner 只接受由 Worker 建立的监督协议。受信插件仍要等启动握手后才加载。
if (!OperatingSystem.IsLinux() || args is not ["--supervised", "--plugin-root", _, "--trust-file", _, "--plugin-id", _])
{
    Console.Error.WriteLine("CRS_LINUX_RUNNER_REQUIRES_SUPERVISION");
    return 2;
}

return await SupervisedRunner.RunAsync(args);
