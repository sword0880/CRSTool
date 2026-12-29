using CRS.Plugin.Abstractions;
using CRS.Plugin.Wpf;

namespace CRS.Plugins.XueqiuWatch.Wpf;

public sealed class XueqiuPluginEntry : ICrsPluginEntry
{
    public IPluginSession CreateSession(IPluginHostContext context) => new Session(new PageTrace(context));

    private sealed class Session(PageTrace trace) : IPluginSession, IPluginWpfSession
    {
        private readonly CancellationTokenSource lifetime = new();

        public ValueTask StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public IReadOnlyList<PluginPageContribution> GetPages() =>
            [new("opinions", "观点追踪", () => new WatchPage(new WorkerWatchClient { Trace = trace }, lifetime.Token))];

        public ValueTask StopAsync(CancellationToken cancellationToken)
        {
            lifetime.Cancel();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lifetime.Cancel();
            lifetime.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
