using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using CRS.Worker.PluginHost;

namespace CRS.Worker.Service.Linux;

/// <summary>每个受信 Runner 由委派的 cgroup v2 限制，内核负责回收包括已失去父进程的后代。</summary>
[SupportedOSPlatform("linux")]
internal sealed class LinuxRunnerCgroup
{
    private const string Mount = "/sys/fs/cgroup";
    private const string HostGroup = "worker-host";
    private readonly string root;
    private readonly Action? onUnconfirmedExit;

    private LinuxRunnerCgroup(string root, Action? onUnconfirmedExit)
    {
        this.root = root;
        this.onUnconfirmedExit = onUnconfirmedExit;
    }

    internal static LinuxRunnerCgroup OpenDelegation(Action? onUnconfirmedExit = null)
    {
        var membership = File.ReadAllLines("/proc/self/cgroup").SingleOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("需要可访问的 cgroup v2 成员关系。");
        var host = CRS.IO.PhysicalPathGuard.RejectLinks(Path.Combine(Mount, membership[4..]));
        if (!host.StartsWith(Mount + "/", StringComparison.Ordinal) || Path.GetFileName(host) != HostGroup)
            throw new InvalidOperationException("Worker 必须从自己委派单元的 worker-host 子组启动。");
        var parent = Path.GetDirectoryName(host)!;
        if (parent == Mount || !File.ReadAllText(Path.Combine(parent, "cgroup.procs")).All(char.IsWhiteSpace))
            throw new InvalidOperationException("Worker 委派父组必须是没有进程的专用组。");
        foreach (var directory in Directory.EnumerateDirectories(parent, "runner-*"))
            if (Scope.Populated(directory)) throw new IOException("已存在尚未回收的 Runner 进程，拒绝启用新会话。");
        Write(parent, "cgroup.subtree_control", "+cpu +memory +pids");
        return new LinuxRunnerCgroup(parent, onUnconfirmedExit);
    }

    internal RunnerProcessLaunch Prepare(string dotnet, string runner, bool browserProcessTree)
    {
        var directory = Path.Combine(root, "runner-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = Path.GetDirectoryName(runner)! };
        start.ArgumentList.Add("-c");
        // shell 将自己的 PID 加入组后 exec。宿主从不将可能已经复用的外部 PID 写到 cgroup.procs。
        start.ArgumentList.Add("printf '%s' \"$$\" > \"$1/cgroup.procs\" || exit 125; shift; exec \"$@\"");
        start.ArgumentList.Add("crs-worker-runner");
        start.ArgumentList.Add(directory);
        start.ArgumentList.Add(dotnet);
        start.ArgumentList.Add(runner);
        start.Environment.Remove("CREDENTIALS_DIRECTORY");
        start.Environment.Remove("STATE_DIRECTORY");
        start.Environment.Remove("RUNTIME_DIRECTORY");

        Directory.CreateDirectory(directory);
        try
        {
            Write(directory, "cpu.max", "100000 100000");
            Write(directory, "memory.max", browserProcessTree ? "2147483648" : "1073741824");
            Write(directory, "memory.oom.group", "1");
            // pids 控制器按线程计数，因此为 .NET 保留线程余量。
            Write(directory, "pids.max", browserProcessTree ? "256" : "64");
            using (File.Open(Path.Combine(directory, "cgroup.kill"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { }
            return new RunnerProcessLaunch(start, new Scope(directory, onUnconfirmedExit));
        }
        catch
        {
            Directory.Delete(directory);
            throw;
        }
    }

    private static void Write(string directory, string file, string value)
    {
        using var stream = File.Open(Path.Combine(directory, file), FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(Encoding.ASCII.GetBytes(value));
    }

    private sealed class Scope(string directory, Action? onUnconfirmedExit) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (true)
                {
                    Write(directory, "cgroup.kill", "1");
                    while (Populated(directory)) await Task.Delay(25, deadline.Token);
                    try { Directory.Delete(directory); return; }
                    // 启动撤销时 shell 可能恰好在前一次 kill 之后将自己移入组。
                    catch (IOException) { await Task.Delay(25, deadline.Token); }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                onUnconfirmedExit?.Invoke();
                throw new IOException("旧 Runner 的 cgroup 退出尚未确认。", error);
            }
        }

        internal static bool Populated(string directory) => File.ReadLines(Path.Combine(directory, "cgroup.events"))
            .Single(line => line.StartsWith("populated ", StringComparison.Ordinal)) != "populated 0";
    }
}
