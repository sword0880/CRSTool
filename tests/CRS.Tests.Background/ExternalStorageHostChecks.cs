using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CRS.Worker.Ipc;
using CRS.Worker.Service;

internal static class ExternalStorageHostChecks
{
    // 只允许本机测试实例和由联合契约生成的数据库。子进程看不到正式插件、密钥或管道。
    public static async Task RunAsync(string executable, Guid database, Guid binding, params string[] fallbackHosts)
    {
        var dir = Directory.CreateTempSubdirectory("CRS.ExternalHost-");
        try
        {
            var root = dir.FullName;
            StorageSecurity.Prepare(root, true);
            var key = ServiceKey.Open(root);
            try
            {
                var local = new SqlCipherWorkerStorage("scheduler-config.db", StorageSecurity.RejectLinks);
                using var empty = local.OpenRepository(root, key);
                if (empty.History().Count != 0) throw new Exception("预期空白本地任务库。");
            }
            finally { CryptographicOperations.ZeroMemory(key); }
            var plugins = dir.CreateSubdirectory("Plugins").FullName;
            var trust = Path.Combine(root, "trusted.json");
            File.WriteAllText(trust, "[]");
            File.WriteAllText(Path.Combine(root, "storage-provider.json"), JsonSerializer.Serialize(new
            {
                Host = "127.0.0.1", Port = 56339, Database = (fallbackHosts.Length == 0 ? "crs_move_" : "crs_restore_") + database.ToString("N"),
                Username = "crstest", Scope = "隔离'-$1", Binding = binding
            }));
            var pipe = "CRS.Storage.Test." + Guid.NewGuid().ToString("N");
            var info = new ProcessStartInfo(Path.GetFullPath(executable))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root
            };
            info.Environment["PGPASSWORD"] = Environment.GetEnvironmentVariable("CRS_TEST_PG_PASSWORD")
                ?? throw new InvalidOperationException("缺少本机数据库测试配置。");
            info.Environment.Remove("CRS_TEST_PG_PASSWORD");
            foreach (var arg in new[] { "--console", "--data", root, "--plugins", plugins, "--trust", trust, "--pipe", pipe })
                info.ArgumentList.Add(arg);
            using var child = Process.Start(info)!;
            try
            {
                var client = new BackgroundPipeClient(pipe);
                var health = await WorkerProcessReadiness.WaitAsync(client, child);
                var history = await client.QueryAsync("GetHistory");
                if (health.Health?.ProcessId != child.Id || history.Code != "Ok" ||
                    history.History?.Any(h => h.Checkpoint == "已迁移") != true ||
                    File.Exists(Path.Combine(root, "source-budgets.db")) ||
                    !File.Exists(Path.Combine(root, "storage-provider.active")))
                    throw new Exception("未验证外部仓储或误用了本地预算。");
                Console.WriteLine("PASS 独立 Windows Worker 通过真实管道读回迁移历史，未创建本地预算");
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync();
            }

            // 两份开关同时缺失，直接用前一代和当前本地版尝试接管同一目录。
            File.Delete(Path.Combine(root, "storage-provider.json"));
            File.Delete(Path.Combine(root, "storage-provider.active"));
            info.Environment.Remove("PGPASSWORD");
            foreach (var host in fallbackHosts)
            {
                info.FileName = Path.GetFullPath(host);
                info.RedirectStandardOutput = info.RedirectStandardError = true;
                using var fallback = Process.Start(info)!;
                var output = fallback.StandardOutput.ReadToEndAsync();
                var errors = fallback.StandardError.ReadToEndAsync();
                try { await fallback.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45)); }
                finally
                {
                    if (!fallback.HasExited) fallback.Kill();
                    await fallback.WaitForExitAsync();
                }
                if (fallback.ExitCode != 1 || !(await output + await errors).Contains("InvalidDataException") ||
                    File.Exists(Path.Combine(root, "source-budgets.db")))
                    throw new Exception("回退保护未在数据库身份核验阶段拒绝旧计划。");
                Console.WriteLine("PASS 删除双配置后本地宿主拒绝旧调度库 " +
                    FileVersionInfo.GetVersionInfo(info.FileName).ProductVersion);
            }
        }
        finally { dir.Delete(true); }
    }
}
