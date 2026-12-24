using System.Collections.ObjectModel;
using System.IO;

namespace CRS.PluginHost;

/// <summary>
/// Single registration point for first-party desktop plugin update channels.
/// Each plugin keeps an independent package/version transaction while sharing the host pipeline.
/// </summary>
public static class DesktopPluginChannelRegistry
{
    private static readonly IReadOnlyList<DesktopPluginChannel> channels = Build();

    public static IReadOnlyList<DesktopPluginChannel> All => channels;

    public static DesktopPluginChannel GetRequired(string id) =>
        channels.SingleOrDefault(channel => string.Equals(channel.Id, id, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException("未注册桌面插件更新通道：" + id);

    private static IReadOnlyList<DesktopPluginChannel> Build()
    {
        // Order and identity come from the shared registry; reuse the singletons that other code compares by reference.
        var registered = CRS.Update.Core.PluginRegistry.DesktopPlugins.Select(plugin => plugin.Id switch
        {
            "crs.national-team" => DesktopPluginChannel.NationalTeam,
            "crs.xueqiu-watch" => DesktopPluginChannel.Xueqiu,
            _ => DesktopPluginChannel.From(plugin.Id)
        }).ToArray();

        EnsureUnique(registered.Select(x => x.Id), "插件 ID");
        EnsureUnique(registered.Select(x => x.TagPrefix), "Release Tag 前缀");
        EnsureUnique(registered.Select(x => x.AssetName), "Release Asset 名称");
        if (registered.Any(x => string.IsNullOrWhiteSpace(x.Id) ||
                                string.IsNullOrWhiteSpace(x.Name) ||
                                string.IsNullOrWhiteSpace(x.TagPrefix) ||
                                string.IsNullOrWhiteSpace(x.AssetName) ||
                                string.IsNullOrWhiteSpace(x.EntryAssembly) ||
                                x.Schema < 1))
            throw new InvalidDataException("桌面插件更新通道注册信息不完整。");

        return new ReadOnlyCollection<DesktopPluginChannel>(registered);
    }

    private static void EnsureUnique(IEnumerable<string> values, string field)
    {
        var entries = values.ToArray();
        if (entries.Any(string.IsNullOrWhiteSpace) ||
            entries.Distinct(StringComparer.Ordinal).Count() != entries.Length)
            throw new InvalidDataException("桌面插件更新通道存在重复或空白的" + field + "。");
    }
}
