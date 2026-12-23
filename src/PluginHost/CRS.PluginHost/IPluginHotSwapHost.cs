namespace CRS.PluginHost;

/// <summary>
/// Host-owned hot-swap contract. Business plugins use the same host coordinator;
/// they never replace assemblies, manipulate update journals, or own rollback.
/// </summary>
public interface IPluginHotSwapHost
{
    Task<PluginHotSwapResult> TryHotSwapAsync(
        string pluginId,
        Func<bool> canSwitch,
        CancellationToken cancellationToken = default);
}
