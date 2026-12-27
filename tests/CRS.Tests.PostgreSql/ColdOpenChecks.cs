using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using CRS.Worker.Service;
using Microsoft.Data.Sqlite;

// 每个样本都是新进程，文件缓存未清空。密钥只经匿名管道传递，不写入命令行和报告。
internal static class ColdOpenChecks
{
    internal static async Task RunAsync()
    {
        var dir = Directory.CreateTempSubdirectory("crs-open-");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var storage = new SqlCipherWorkerStorage("scheduler-config.db", _ => { });
            using (storage.OpenTasks(dir.FullName, key)) { }
            Console.WriteLine("mode,prepare_ms,construct_ms,open_ms,cipher_ms,schema_ms,total_ms");
            for (var i = 0; i < 12; i++)
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    WorkingDirectory = dir.FullName, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true
                };
                if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(ColdOpenChecks).Assembly.Location);
                start.ArgumentList.Add("cold-child");
                start.ArgumentList.Add(i % 4 is 1 or 2 ? "warm" : "base");
                using var child = Process.Start(start)!;
                await child.StandardInput.BaseStream.WriteAsync(key);
                child.StandardInput.Close();
                var row = await child.StandardOutput.ReadToEndAsync();
                await child.WaitForExitAsync();
                if (child.ExitCode != 0) throw new InvalidOperationException("冷启动子进程失败。");
                Console.Write(row);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            dir.Delete(true);
        }
    }

    internal static async Task SampleAsync(string mode)
    {
        byte[] key = new byte[32];
        try
        {
            Console.OpenStandardInput().ReadExactly(key);
            var storage = new SqlCipherWorkerStorage("scheduler-config.db", _ => { });
            var time = Stopwatch.StartNew();
            if (mode == "warm") await storage.PrepareDriverAsync(default);
            else SQLitePCL.Batteries_V2.Init();
            var prepared = time.Elapsed.TotalMilliseconds;
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.GetFullPath("scheduler-config.db"), Mode = SqliteOpenMode.ReadOnly,
                Password = Convert.ToHexString(key), Pooling = false
            }.ToString());
            var created = time.Elapsed.TotalMilliseconds;
            db.Open();
            var opened = time.Elapsed.TotalMilliseconds;
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA cipher_version";
            if (cmd.ExecuteScalar() is not string { Length: > 0 }) throw new InvalidDataException();
            var cipher = time.Elapsed.TotalMilliseconds;
            cmd.CommandText = "SELECT count(*) FROM sqlite_master";
            if (cmd.ExecuteScalar() is not long count || count < 1) throw new InvalidDataException();
            var read = time.Elapsed.TotalMilliseconds;
            var values = new[] { prepared, created - prepared, opened - created, cipher - opened, read - cipher, read };
            Console.WriteLine(mode + "," + string.Join(",", values.Select(n => n.ToString("F3", CultureInfo.InvariantCulture))));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
