using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CRS.Storage.Transfer;
using Npgsql;

internal static class DisasterCommandChecks
{
    internal static async Task RunAsync(string source, string target, string directory)
    {
        object? Query(string connection, string sql)
        {
            using var db = new NpgsqlConnection(connection);
            db.Open();
            using var command = new NpgsqlCommand(sql, db);
            return command.ExecuteScalar();
        }

        foreach (var file in new[] { "tasks-v1.sql", "budget-v1.sql" })
            Query(target, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, file)));
        var binding = (Guid)Query(source, "SELECT binding FROM crs_tasks.storage_binding")!;
        var key = RandomNumberGenerator.GetBytes(32);
        var path = Path.Combine(directory, "演练.db");
        const string scope = "隔离'-$1";
        string Input(string? from, string? to, string? digest = null) =>
            JsonSerializer.Serialize(new { ArchivePath = path, SourceBinding = binding, Scope = scope,
                BackupKey = key, Source = from, Target = to, Sha256 = digest });

        // 用真实子进程验证部署产物的参数、退出码和回执。子进程不继承测试专用密码。
        async Task<string?> Run(string command, string json, int expected, string label)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false)
            };
            start.Environment.Remove("CRS_TEST_PG_PASSWORD");
            start.ArgumentList.Add(typeof(PostgreSqlBackup).Assembly.Location);
            foreach (var arg in command.Split(' ')) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
                await process.StandardInput.WriteAsync(json.AsMemory(), timeout.Token);
                process.StandardInput.Close();
                await process.WaitForExitAsync(timeout.Token);
                var output = await stdout;
                var errors = await stderr;
                var alert = command == "schedule" && expected != 0;
                if (process.ExitCode != expected || (alert
                    ? !System.Text.RegularExpressions.Regex.IsMatch(errors, $"^CRS_DR_ALERT code={expected} stage=[A-Za-z]+\\s*$")
                    : errors.Length != 0) ||
                    output.Contains(Convert.ToBase64String(key)) ||
                    output.Contains(new NpgsqlConnectionStringBuilder(source).Password!))
                    throw new InvalidOperationException(label + " 退出码或输出异常 " + process.ExitCode);
                using var result = JsonDocument.Parse(output);
                if (result.RootElement.GetProperty("Code").GetInt32() != expected) throw new InvalidDataException(label);
                var receipt = result.RootElement.GetProperty("Receipt").Deserialize<BackupReceipt>();
                if (receipt != null && (receipt.SourceBinding != binding || receipt.Scope != scope))
                    throw new InvalidDataException(label);
                Console.WriteLine("PASS 灾备命令 " + label);
                return receipt?.Sha256;
            }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        }

        try
        {
            await Run("recover", "{}", 2, "必须显式授权提交");
            var request = Input(source, target);
            await Run("drill", "{\"Scope\":\"x\"," + request[1..], 2, "拒绝重复字段");
            await Run("drill", Input(source, target.Replace("127.0.0.1", "example.invalid")), 2, "远程目标要求完整证书验证");
            var sha = await Run("drill", request, 0, "备份并演练") ?? throw new InvalidDataException();
            if (Query(target, "SELECT count(*) FROM crs_tasks.task") is not 0L ||
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) != sha) throw new InvalidDataException();
            await Run("backup", Input(source, null), 3, "禁止覆盖归档");
            await Run("recover --commit", Input(null, target, new string('0', 64)), 4, "拒绝未通过摘要核验的归档");
            // 先在独立的回滚目标上验证每日任务。最终恢复测试仍要求同一个目标为空。
            var archives = Directory.CreateDirectory(Path.Combine(directory, "archives")).FullName;
            var state = Directory.CreateDirectory(Path.Combine(directory, "state")).FullName;
            string Scheduled(string start = "00:00", int minutes = 1440) => JsonSerializer.Serialize(new
            {
                ArchivePath = archives, SourceBinding = binding, Scope = scope, BackupKey = key, Source = source, Target = target,
                Schedule = new { StateDirectory = state, StartUtc = start, WindowMinutes = minutes }
            });
            await Run("schedule", Scheduled("25:00"), 2, "拒绝非法时间并发出脱敏告警");
            using (File.Open(Path.Combine(state, "schedule.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                await Run("schedule", Scheduled(), 7, "并发调度受独占锁保护");
            var daily = await Run("schedule", Scheduled(), 0, "每日归档与演练自动完成");
            if (daily == null || Directory.GetFiles(state, "*.ok.json").Length != 1 ||
                Directory.GetFiles(state, "*.backup.json").Length != 1 ||
                Query(target, "SELECT count(*) FROM crs_tasks.task") is not 0L) throw new InvalidDataException();
            if (await Run("schedule", Scheduled(), 0, "相同窗口幂等返回已核验回执") != daily ||
                Directory.GetFiles(archives).Length != 1) throw new InvalidDataException();
            state = Directory.CreateDirectory(Path.Combine(directory, "interrupted")).FullName;
            File.WriteAllText(Path.Combine(state, DateTime.UtcNow.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".started.json"), "{}");
            await Run("schedule", Scheduled(), 7, "调度崩溃后禁止重放");
            if (!File.ReadAllText(Directory.GetFiles(state, "*.alert.json").Single()).Contains("Interrupted"))
                throw new InvalidDataException();
            var recovery = Input(null, target, sha);
            await Run("recover --commit", recovery, 0, "回滚演练后提交并独立复核");
            await Run("verify", recovery, 0, "独立进程可重做复核");
            if (Query(target, "SELECT count(*) FROM crs_tasks.storage_binding") is not 0L)
                throw new InvalidOperationException("灾备工具意外启用目标");
            await Run("recover --commit", recovery, 4, "禁止覆盖已恢复数据");
            state = Directory.CreateDirectory(Path.Combine(directory, "failed")).FullName;
            archives = Directory.CreateDirectory(Path.Combine(directory, "failed-archives")).FullName;
            var failed = await Run("schedule", Scheduled(), 4, "演练目标非空时保留备份并告警");
            var warning = File.ReadAllText(Directory.GetFiles(state, "*.alert.json").Single());
            if (failed == null || !warning.Contains(failed) || warning.Contains(Convert.ToBase64String(key)) ||
                warning.Contains("Password") || Directory.GetFiles(state, "*.ok.json").Length > 0)
                throw new InvalidDataException();
            await Run("schedule", Scheduled(), 7, "同日失败不可自动重试");
            Query(target, "UPDATE crs_tasks.task SET name='changed'");
            await Run("verify", recovery, 6, "提交后漂移返回独立错误码");
            path = Path.Combine(directory, "第二次.db");
            if (await Run("drill", Input(source, target), 4, "演练失败保留可验证的新备份回执") !=
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))) throw new InvalidDataException();
            path = Path.Combine(directory, "仅备份.db");
            if (await Run("backup", Input(source, null), 0, "单独备份") == null) throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
