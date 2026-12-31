using Microsoft.Win32;

namespace CRS.Update;

// 系统按路径执行延迟操作，原地换版不会撤销旧版的删除请求。这里只读，不改写系统队列。
internal static class RunnerRestartGuard
{
    internal const string Executable = "CRS.Worker.PluginRunner.exe";
    internal const string Pending = "RunnerPendingRestartOperation";

    internal static void RequireClear(string program)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager")
            ?? throw new IOException("无法检查重启时的文件操作，暂停 Worker 安装。");
        foreach (var name in new[] { "PendingFileRenameOperations", "PendingFileRenameOperations2" })
        {
            var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is null) continue;
            if (value is not string[] paths) throw new InvalidDataException("重启文件操作列表格式异常，暂停 Worker 安装。");
            Check(program, paths);
        }
    }

    internal static void Check(string program, IEnumerable<string> paths)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(program));
        var runner = Path.Combine(root, "Runner");
        var exe = Path.Combine(runner, Executable);
        // REG_MULTI_SZ 的空目标可能被读取器省略。逐项检查源和目标，不依赖偶数下标。
        foreach (var entry in paths)
        {
            var path = entry.TrimStart('!').Replace('/', '\\');
            if (path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
                path = path[4..];
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (string.Equals(path, exe, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, runner, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Pending + "：Windows 已安排在重启时更改 Worker 插件运行程序或其目录。请先核查安全软件处置记录，重启后复核安装完整性，再决定是否修复或升级。");
        }
    }
}
