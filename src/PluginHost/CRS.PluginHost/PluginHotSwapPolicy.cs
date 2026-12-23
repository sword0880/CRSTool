namespace CRS.PluginHost;

public sealed record PluginHotSwapEligibility(bool IsEligible, string? Reason)
{
    public static PluginHotSwapEligibility Allow() => new(true, null);
    public static PluginHotSwapEligibility Deny(string reason) => new(false, reason);
}

/// <summary>
/// One qualification policy shared by every desktop business plugin.
/// A plugin cannot opt itself into unsafe in-process replacement.
/// </summary>
public static class PluginHotSwapPolicy
{
    public static PluginHotSwapEligibility Evaluate(
        PluginManifest current,
        PluginManifest candidate,
        bool pendingSupportsHotSwap,
        bool hasPageValidator,
        bool hasStorageTransaction,
        bool nativeDependenciesStable,
        int attempts,
        int maxAttempts)
    {
        if (!pendingSupportsHotSwap || candidate.HotSwapMode != "side-by-side-v1")
            return PluginHotSwapEligibility.Deny("候选版本未声明受支持的 side-by-side 热切换模式。");
        if (!hasPageValidator)
            return PluginHotSwapEligibility.Deny("宿主未配置页面验证器。");
        if (hasStorageTransaction)
            return PluginHotSwapEligibility.Deny("存在存储版本事务，需要重启后受控应用。");
        if (!nativeDependenciesStable)
            return PluginHotSwapEligibility.Deny("候选版本包含变化或新增的原生依赖。");
        if (current.RequestedCapabilities is not ["navigation"] ||
            candidate.RequestedCapabilities is not ["navigation"])
            return PluginHotSwapEligibility.Deny("只有纯导航 UI 插件允许热切换。");
        if (current.SchemaVersion != candidate.SchemaVersion)
            return PluginHotSwapEligibility.Deny("插件存储 Schema 已变化。");
        if (!Version.TryParse(current.Version, out var currentVersion) ||
            !Version.TryParse(candidate.Version, out var candidateVersion) ||
            candidateVersion <= currentVersion)
            return PluginHotSwapEligibility.Deny("候选插件版本必须高于当前版本。");
        if (maxAttempts < 1 || attempts >= maxAttempts)
            return PluginHotSwapEligibility.Deny("当前进程的热切换次数已达上限，请重启 WPF 释放旧程序集。");
        return PluginHotSwapEligibility.Allow();
    }
}
