using System.Globalization;
using System.Text.Json;

namespace CRS.Storage.Transfer;

// 每个计划独占受保护的状态目录。调度器只允许演练，绝无提交、改绑或清理分支。
internal sealed record DisasterSchedule(string StateDirectory, string StartUtc, int WindowMinutes)
{
    internal sealed record Result(int Code, string Stage, string? Archive = null, BackupReceipt? Receipt = null);
    private sealed record Entry(DateTimeOffset TimeUtc, Guid SourceBinding, string Scope, Result Result);

    internal Result Tick(DateTimeOffset now, string directory, Guid binding, string scope,
        Func<string, BackupReceipt> backup, Action<string, BackupReceipt> drill, CancellationToken token)
    {
        if (!TimeOnly.TryParseExact(StartUtc, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            || WindowMinutes is < 1 or > 1440 || !Path.IsPathFullyQualified(StateDirectory)
            || !Directory.Exists(StateDirectory) || !Directory.Exists(directory)
            || Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(StateDirectory)), StringComparison.OrdinalIgnoreCase))
            return new(2, "Input");

        var start = new DateTimeOffset(now.UtcDateTime.Date.Add(time.ToTimeSpan()), TimeSpan.Zero);
        if (now < start)
        {
            start = start.AddDays(-1);
            if (now >= start.AddMinutes(WindowMinutes)) return new(0, "Waiting");
        }
        var slot = start.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var prefix = Path.Combine(StateDirectory, slot);
        var archive = $"crs-{binding:N}-{slot}.db";
        var path = Path.Combine(directory, archive);
        using var lease = File.Open(Path.Combine(StateDirectory, "schedule.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        Result Save(string suffix, Result result)
        {
            var file = prefix + suffix;
            var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new Entry(DateTimeOffset.UtcNow, binding, scope, result));
                stream.Flush(true);
            }
            File.Move(temp, file, overwrite: false);
            return result;
        }

        // 重复触发时保留原始失败。新进程拿到锁而没有最终回执，说明上次退出时结果不明。
        if (File.Exists(prefix + ".alert.json")) return new(7, "Attention");
        if (File.Exists(prefix + ".ok.json"))
        {
            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(prefix + ".ok.json"));
            if (entry is { Result: { Code: 0, Stage: "Drill", Receipt: { } receipt } }
                && entry.SourceBinding == binding && entry.Scope == scope && receipt.SourceBinding == binding
                && receipt.Scope == scope && entry.Result.Archive == archive && File.Exists(path))
                return new(0, "AlreadyVerified", archive, receipt);
            return Save(".alert.json", new(7, "StateMismatch", archive));
        }
        if (File.Exists(prefix + ".started.json"))
            return Save(".alert.json", new(7, "Interrupted", archive));
        if (now >= start.AddMinutes(WindowMinutes))
            return Save(".alert.json", new(7, "MissedWindow"));

        token.ThrowIfCancellationRequested();
        Save(".started.json", new(0, "Started", archive));
        BackupReceipt? saved = null;
        try
        {
            saved = backup(path);
            // 先落盘可信摘要，再进入演练。中断后可单独复核归档。
            Save(".backup.json", new(0, "Backup", archive, saved));
            token.ThrowIfCancellationRequested();
            drill(path, saved);
            token.ThrowIfCancellationRequested();
        }
        catch (Exception)
        {
            var code = token.IsCancellationRequested ? 130 : saved == null ? 3 : 4;
            return Save(".alert.json", new(code, saved == null ? "Backup" : "Drill", archive, saved));
        }
        return Save(".ok.json", new(0, "Drill", archive, saved));
    }
}
