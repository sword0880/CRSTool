using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using CRS.Worker.Service;
using Microsoft.Data.Sqlite;

// 在新进程中打开同一规模的固定夹具，分别报告首次补索引、常规启动和恢复阶段。
internal static class LargeOpenChecks
{
    internal static void Run()
    {
        var root = Directory.CreateTempSubdirectory("crs-large-open-");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var provider = new SqlCipherWorkerStorage("scheduler-config.db", _ => { });
            using (provider.OpenTasks(root.FullName, key)) { }
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(root.FullName, "scheduler-config.db"),
                Password = Convert.ToHexString(key), Pooling = false
            }.ToString()))
            {
                db.Open();
                using var seed = db.CreateCommand();
                seed.CommandText = """
                    DROP INDEX IF EXISTS pending_command_time;
                    DROP INDEX IF EXISTS pending_progress_time;
                    DROP INDEX IF EXISTS running_manual_recovery;
                    WITH RECURSIVE seq(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM seq WHERE i<90000)
                    INSERT INTO command_request SELECT printf('%032x',i),'owner','RunNow','{}','test','job','Completed','Ok',NULL,
                        '2026-01-02T00:00:00.0000000+08:00' FROM seq;
                    WITH RECURSIVE seq(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM seq WHERE i<300)
                    INSERT INTO execution SELECT printf('%d',i),'test','job','2026-01-01T00:00:00+08:00',
                        '2026-01-01T00:00:00+08:00',NULL,'Succeeded',NULL,1 FROM seq;
                    WITH RECURSIVE seq(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM seq WHERE i<500)
                    INSERT INTO execution_progress SELECT e.id,i,'2026-01-01T00:00:00+08:00','{}' FROM execution e CROSS JOIN seq;
                    """;
                seed.ExecuteNonQuery();
            }
            Console.WriteLine("round,connected_ms,normalization_ms,recovery_ms,total_ms");
            for (var i = 0; i <= 6; ++i)
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    WorkingDirectory = root.FullName, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true
                };
                if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(LargeOpenChecks).Assembly.Location);
                start.ArgumentList.Add("large-child");
                using var child = Process.Start(start)!;
                child.StandardInput.BaseStream.Write(key);
                child.StandardInput.Close();
                var row = child.StandardOutput.ReadToEnd();
                child.WaitForExit();
                if (child.ExitCode != 0) throw new InvalidOperationException("冷启动验证子进程失败。");
                Console.Write($"{i},{row}");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            root.Delete(true);
        }
    }

    internal static void Sample()
    {
        var key = new byte[32];
        try
        {
            Console.OpenStandardInput().ReadExactly(key);
            var provider = new SqlCipherWorkerStorage("scheduler-config.db", _ => { });
            var marks = new Dictionary<string, double>();
            var time = Stopwatch.StartNew();
            using var db = provider.OpenTasks(Environment.CurrentDirectory, key, phase => marks[phase] = time.Elapsed.TotalMilliseconds);
            var elapsed = time.Elapsed.TotalMilliseconds;
            if (db.HistoryPage(null, 1).Rows.Count != 1) throw new InvalidDataException();
            double[] values = [marks["SchedulerConnected"], marks["TimesChecked"] - marks["SchemaReady"],
                elapsed - marks["LatestChecked"], elapsed];
            Console.WriteLine(string.Join(",", values.Select(n => n.ToString("F2", CultureInfo.InvariantCulture))));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
