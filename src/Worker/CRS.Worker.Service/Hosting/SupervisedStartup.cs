using CRS.Worker.Abstractions;
using CRS.Worker.PluginHost;

namespace CRS.Worker.Service;

// 可信包文件核验可以与数据库解锁重叠。只有仓储、通知与宿主能力全部可用后才交付会话工厂。
internal sealed class SupervisedStartup : IAsyncDisposable
{
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stopping;
    private readonly BackgroundPluginCatalog catalog;
    private readonly Lazy<Task> loading;
    private Func<TrustedPackage, IBackgroundPluginSession>? factory;
    private bool transferred;

    internal SupervisedStartup(string root, string trust, Action unresponsive,
        Action<string, string, string> diagnostic, CancellationToken token)
    {
        stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        catalog = new BackgroundPluginCatalog(onUnresponsive: unresponsive, lifecycleDiagnostic: diagnostic,
            processSessions: package => (factory ?? throw new InvalidOperationException("存储尚未就绪。"))(package));
        loading = new Lazy<Task>(() => catalog.LoadSupervisedAsync(root, trust, ready.Task, stopping.Token));
    }

    // 阶段提示只影响预检的开始时间。没有阶段提示的存储提供方在激活时正常执行核验。
    internal void BeginVerification() => _ = loading.Value;

    internal async Task<BackgroundPluginCatalog> ActivateAsync(Func<TrustedPackage, IBackgroundPluginSession> create)
    {
        if (factory != null) throw new InvalidOperationException("不可重复启动监督目录。");
        factory = create;
        ready.SetResult();
        try { await loading.Value.ConfigureAwait(false); }
        catch
        {
            transferred = true;
            if (!catalog.RequiresProcessRestart) await catalog.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        transferred = true;
        return catalog;
    }

    public async ValueTask DisposeAsync()
    {
        using (stopping)
        {
            if (transferred || !loading.IsValueCreated) return;
            await stopping.CancelAsync().ConfigureAwait(false);
            // 保留存储或启动阶段原始错误，先等所有核验退出再释放目录。
            try { await loading.Value.ConfigureAwait(false); }
            catch (Exception) when (loading.Value.IsFaulted || loading.Value.IsCanceled) { }
            if (!catalog.RequiresProcessRestart) await catalog.DisposeAsync().ConfigureAwait(false);
        }
    }
}
