using CRS.Plugin.Abstractions;
using CRS.Plugin.Wpf;

namespace CRS.Plugins.EquityResearch.Wpf;

public sealed class EquityResearchPluginEntry : ICrsPluginEntry
{
    public IPluginSession CreateSession(IPluginHostContext context) => new Session();

    private sealed class Session : IPluginSession, IPluginWpfSession
    {
        private readonly CancellationTokenSource lifetime = new();

        public ValueTask StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public IReadOnlyList<PluginPageContribution> GetPages() =>
            [new("value-dividend", "价值红利选股", () => new ScreeningPage(new ScreeningClient(), lifetime.Token))];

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
