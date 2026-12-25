namespace CRS.Plugins.XueqiuWatch.Jobs;

/// <summary>组合 Phase 1 只读诊断入口。不会写入业务库或执行任何交易操作。</summary>
internal sealed class PortfolioProbe(XueqiuPortfolioApi api)
{
    internal Task<PortfolioProbeResult> RunAsync(string symbol, CancellationToken token) =>
        api.ProbeAsync(symbol, token);
}
