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
                if (process.ExitCode != expected || (await stderr).Length != 0 ||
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
            var recovery = Input(null, target, sha);
            await Run("recover --commit", recovery, 0, "回滚演练后提交并独立复核");
            await Run("verify", recovery, 0, "独立进程可重做复核");
            if (Query(target, "SELECT count(*) FROM crs_tasks.storage_binding") is not 0L)
                throw new InvalidOperationException("灾备工具意外启用目标");
            await Run("recover --commit", recovery, 4, "禁止覆盖已恢复数据");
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
