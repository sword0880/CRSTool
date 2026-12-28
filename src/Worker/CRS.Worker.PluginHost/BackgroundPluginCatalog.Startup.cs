namespace CRS.Worker.PluginHost;

public sealed partial class BackgroundPluginCatalog
{
    /// <summary>仅供进程监督宿主首次加载。工厂和诊断回调必须支持并发，不改变进程内插件的串行语义。</summary>
    public Task LoadSupervisedAsync(string root, string trustFile, CancellationToken token) =>
        LoadSupervisedAsync(root, trustFile, Task.CompletedTask, token);

    // 仅在完成只读核验后等待宿主就绪。等待不占用插件启动的生命周期预算。
    public async Task LoadSupervisedAsync(string root, string trustFile, Task storageReady, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(storageReady);
        EnsureResponsive();
        if (processSessions is null || sessions.Count != 0 || statuses.Count != 0)
            throw new InvalidOperationException("并行启动需要空的进程监督目录。");
        var packages = await ReadPackagesAsync(trustFile, token);
        // 每个包独享加载状态，完整核验后才创建进程。同时最多两个，避免冷启动瞬间耗尽磁盘和内存。
        var slots = packages.Select(_ => new BackgroundPluginCatalog(lifecycleTimeout, onUnresponsive,
            hostContext, lifecycleDiagnostic, processSessions)).ToArray();
        try
        {
            // 清单条目多的包通常需要核验更多依赖。先给它们分配现有的两个槽位，同权保持原顺序。
            // 仅使用已经读入的清单，不因调度额外访问未经验证的文件。
            var order = Enumerable.Range(0, packages.Length).OrderByDescending(i => packages[i].Files?.Count ?? 0);
            await Parallel.ForEachAsync(order,
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token },
                async (index, cancellation) =>
                    await slots[index].LoadPackagesAsync(root, [packages[index]], cancellation, storageReady));
        }
        finally
        {
            // 所有工作退出后按信任清单顺序移交所有权。取消时已创建的会话也由宿主逆序释放。
            // 不合作的插件沿用终止保护，绝不在仍在执行的会话上调用 Stop。
            foreach (var slot in slots)
            {
                terminalFault ??= slot.terminalFault;
                sessions.AddRange(slot.sessions);
                expectedPlugins.AddRange(slot.expectedPlugins);
                jobs.AddRange(slot.jobs);
                statuses.AddRange(slot.statuses);
                foreach (var item in slot.querySessions) querySessions.Add(item.Key, item.Value);
                foreach (var item in slot.privateSessions) privateSessions.Add(item.Key, item.Value);
                foreach (var item in slot.queryRouting) queryRouting.Add(item.Key, item.Value);
            }
        }
        EnsureResponsive();
    }
}
