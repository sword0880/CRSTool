using CRS.Worker.Ipc;

namespace CRS.DesktopClient.Services;

internal static class WorkerVersionNotice
{
    internal static string? GetWarning(BackgroundResponse response)
    {
        if (response.Code == "ProtocolMismatch")
            return "前台与后台通信版本不一致。请更新为同一套版本。";
        if (response.Code != "Ok" || response.Health is not { } health) return null;
        if (string.IsNullOrWhiteSpace(health.WorkerBuild))
            return "当前 Worker 版本较旧，无法核对配套版本。请更新后台服务。";
        // Desktop and Worker ship independently. The commit suffix identifies the build, while the prefix identifies compatibility.
        if (Pairing(health.WorkerBuild) != Pairing(WorkerProtocol.BuildIdentity))
            return "桌面与后台的兼容修订不同。请检查两端的更新。";
        if (!Version.TryParse(health.WorkerVersion, out var version))
            return "后台未报告有效的发行版本，无法确认桌面配套要求。";
        if (version < WorkerProtocol.PairedWorkerVersion)
            return $"当前后台 {version} 低于桌面配套版本 {WorkerProtocol.PairedWorkerVersion}，请更新后台。";
        return null;
    }

    internal static string DescribeBuilds(BackgroundHealth health) =>
        $"后台服务 {health.WorkerVersion ?? "版本未报告"} · 构建 {Format(health.WorkerBuild)}\n" +
        $"桌面配套 {WorkerProtocol.PairedWorkerVersion} · 构建 {Format(WorkerProtocol.BuildIdentity)}";

    private static string Pairing(string identity) => identity.Split('+', 2)[0];

    private static string Format(string? identity)
    {
        if (string.IsNullOrWhiteSpace(identity)) return "未报告";
        var parts = identity.Split('+', 2);
        if (parts.Length == 1) return parts[0];
        return $"{parts[0]} ({parts[1][..Math.Min(parts[1].Length, 8)]})";
    }
}
