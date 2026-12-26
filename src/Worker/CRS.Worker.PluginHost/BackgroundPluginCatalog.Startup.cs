namespace CRS.Worker.PluginHost;

public sealed partial class BackgroundPluginCatalog
{
    /// <summary>仅供进程监督宿主首次加载。工厂和诊断回调必须支持并发，不改变进程内插件的串行语义。</summary>
    public async Task LoadSupervisedAsync(string root, string trustFile, CancellationToken token)
    {
        EnsureResponsive();
        if (processSessions is null || sessions.Count != 0 || statuses.Count != 0)
            throw new InvalidOperationException("并行启动需要空的进程监督目录。");
        var packages = await ReadPackagesAsync(trustFile, token);
        // 每个包独享加载状态，完整核验后才创建进程。同时最多两个，避免冷启动瞬间耗尽磁盘和内存。
        var slots = packages.Select(_ => new BackgroundPluginCatalog(lifecycleTimeout, onUnresponsive,
            hostContext, lifecycleDiagnostic, processSessions)).ToArray();
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, packages.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token },
                async (index, cancellation) =>
                    await slots[index].LoadPackagesAsync(root, [packages[index]], cancellation));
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
