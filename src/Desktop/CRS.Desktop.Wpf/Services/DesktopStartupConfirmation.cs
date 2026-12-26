using System.Diagnostics;
using System.IO;
using System.Text.Json;
using CRS.Installer.Core.Transactions;
using CRS.PluginHost;

namespace CRS.DesktopClient.Services;

/// <summary>安装器提交的是文件事务。此回执仅表示当前用户会话已启动指定版本并显示认证界面。</summary>
internal sealed class DesktopStartupConfirmation(string root, Func<DesktopStartupConfirmation.Attempt,Action?>? captureDefault = null)
{
    internal const string Argument = "--desktop-startup-attempt";
    internal const string RecoveryArgument = "--desktop-startup-recovery";
    internal static DesktopStartupConfirmation Current { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CRSTool", "DesktopVersions",
        "maintenance", "startup"));

    internal sealed record Attempt(Guid Id, string Previous, string Target, string Version);
    internal sealed record Receipt(Guid Id, int ProcessId, string Executable, string Version);
    internal enum Outcome { Waiting, Ready, Exited, Cancelled, TimedOut, Invalid, StartFailed, DefaultUnchanged }

    private string Folder(Guid id) => Path.Combine(root, id.ToString("N"));

    internal Attempt Prepare(string previous, string target, Version expected)
    {
        var attempt = new Attempt(Guid.NewGuid(), Path.GetFullPath(previous), Path.GetFullPath(target), expected.ToString(3));
        if (!File.Exists(attempt.Target) || !File.Exists(attempt.Previous) ||
            !string.Equals(Path.GetFileName(attempt.Target), DesktopRelease.Executable, StringComparison.OrdinalIgnoreCase) ||
            FileVersionInfo.GetVersionInfo(Path.ChangeExtension(attempt.Target, ".dll")).ProductVersion?.Split('+')[0] != attempt.Version)
            throw new InvalidDataException("桌面启动目标与已安装的版本不一致。");
        UpgradeFiles.RejectLinks(attempt.Target);
        var folder = Folder(attempt.Id);
        UpgradeFiles.RejectLinks(folder);
        Directory.CreateDirectory(folder);
        UpgradeFiles.WriteNewJson(Path.Combine(folder, "request.json"), attempt);
        return attempt;
    }

    internal static Guid? ParseAttempt(string[] arguments) =>
        arguments is [Argument, var text] && Guid.TryParseExact(text, "N", out var id) && id != Guid.Empty ? id : null;

    internal void ReportReady(Receipt receipt)
    {
        var folder = Folder(receipt.Id);
        var request = Read<Attempt>(Path.Combine(folder, "request.json"));
        if (request.Id != receipt.Id || request.Version != receipt.Version ||
            !string.Equals(request.Target, receipt.Executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("运行中的桌面程序与启动请求不匹配。");
        UpgradeFiles.WriteNewJson(Path.Combine(folder, "ready.json"), receipt);
    }

    internal string ReportPlugins(Receipt current, IEnumerable<PluginStatus>? plugins)
    {
        var folder = Folder(current.Id);
        var ready = Read<Receipt>(Path.Combine(folder, "ready.json"));
        if (ready != current || ready.ProcessId != Environment.ProcessId)
            throw new InvalidDataException("插件核验与首次渲染的桌面进程不匹配。");
        // 业务插件只能在用户正常解锁后核验，不保存用户资料或异常正文。
        var inventory = plugins?.Select(p => new { p.Id, p.Version, State = p.State.ToString() }).ToArray();
        UpgradeFiles.WriteNewJson(Path.Combine(folder, "plugins.json"), new
        {
            ready.Id, ready.ProcessId, ready.Version, HostAvailable = inventory is not null, Plugins = inventory
        });
        var summary = $"本次更新启动时，桌面版 {ready.Version} 已解锁。";
        if (inventory is null) return summary + "插件宿主启动失败，请重新启动桌面程序。";
        if (inventory.Length == 0) return summary + "未检测到桌面插件。";
        var lines = new List<string> { summary };
        foreach (var plugin in inventory)
        {
            var name = DesktopPluginChannelRegistry.All.FirstOrDefault(c => c.Id == plugin.Id)?.Name ?? "其他插件";
            var state = plugin.State switch
            {
                nameof(PluginState.Started) when !string.IsNullOrWhiteSpace(plugin.Version) => $"已启动 {plugin.Version}",
                nameof(PluginState.Disabled) => "已禁用",
                nameof(PluginState.Failed) => "启动失败，请查看插件管理",
                _ => "启动状态待核实，请查看插件管理"
            };
            lines.Add($"{name}　{state}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    internal Outcome Inspect(Attempt attempt, int pid, bool exited, TimeSpan elapsed)
    {
        var path = Path.Combine(Folder(attempt.Id), "ready.json");
        if (File.Exists(path))
        {
            try
            {
                var ready = Read<Receipt>(path);
                return ready.Id == attempt.Id && ready.ProcessId == pid && ready.Version == attempt.Version &&
                    string.Equals(ready.Executable, attempt.Target, StringComparison.OrdinalIgnoreCase)
                    ? Outcome.Ready : Outcome.Invalid;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            { return Outcome.Invalid; }
        }
        if (exited) return Outcome.Exited;
        return elapsed >= TimeSpan.FromSeconds(90) ? Outcome.TimedOut : Outcome.Waiting;
    }

    private static T Read<T>(string path)
    {
        UpgradeFiles.RejectLinks(path);
        if (new FileInfo(path).Length is <= 0 or > 16384) throw new InvalidDataException("桌面启动记录长度无效。");
        return JsonSerializer.Deserialize<T>(File.ReadAllBytes(path)) ?? throw new InvalidDataException("桌面启动记录为空。");
    }

    internal Outcome Launch(Attempt attempt)
    {
        var folder = Folder(attempt.Id);
        // 只绑定本次内存中的启动目标，绝不使用用户可编辑的回执选择回退路径或安装事务。
        Action? rollback = null;
        try { rollback = (captureDefault ?? DesktopDefaultRollback.Capture)(attempt); }
        catch (Exception error) { Trace.TraceWarning("无法绑定默认启动版本：{0}",error.GetType().Name); }
        Outcome Restore(Outcome failure)
        {
            RestorePrevious(attempt);
            if (rollback is null) return Outcome.DefaultUnchanged;
            try { rollback(); return failure; }
            catch (Exception error)
            {
                Trace.TraceWarning("旧版已重新启动，默认入口恢复未确认：{0}",error.GetType().Name);
                return Outcome.DefaultUnchanged;
            }
        }
        void Note(string file, object data)
        {
            try { UpgradeFiles.WriteNewJson(Path.Combine(folder,file),data); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            { Trace.TraceWarning("启动诊断写入失败：{0}",error.GetType().Name); }
        }
        // 同一尝试只能由一个启动者消费。已有文件表明执行可能已发生，禁止重复拉起。
        UpgradeFiles.RejectLinks(folder);
        using var marker = new FileStream(Path.Combine(folder, "launch.started"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        var start = new ProcessStartInfo(attempt.Target)
        {
            WorkingDirectory = Path.GetDirectoryName(attempt.Target)!,
            UseShellExecute = false,
            ArgumentList = { Argument, attempt.Id.ToString("N") }
        };
        Process child;
        try { child = Process.Start(start) ?? throw new InvalidOperationException("无法启动新版桌面程序。"); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            Note("result.json",new { State = nameof(Outcome.StartFailed) });
            return Restore(Outcome.StartFailed);
        }
        using var lifetime = child;
        var timer = Stopwatch.StartNew();
        Note("process.json",new { ProcessId = child.Id });
        Outcome result;
        do
        {
            var exited = child.WaitForExit(200);
            result = Inspect(attempt, child.Id, exited, timer.Elapsed);
        } while (result == Outcome.Waiting);
        if (result == Outcome.Exited && child.ExitCode == 0) result = Outcome.Cancelled;
        Note("result.json",new { ProcessId = child.Id, State = result.ToString() });
        return result == Outcome.Exited ? Restore(result) : result;
    }

    private static void RestorePrevious(Attempt attempt)
    {
        // 只使用旧进程在内存中记录的自身路径，绝不执行外部回执指定的程序。
        using var restored = Process.Start(new ProcessStartInfo(attempt.Previous)
        {
            WorkingDirectory = Path.GetDirectoryName(attempt.Previous)!,
            UseShellExecute = false,
            ArgumentList = { RecoveryArgument }
        }) ?? throw new InvalidOperationException("无法恢复先前的桌面程序。");
    }
}
