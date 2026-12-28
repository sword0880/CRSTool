using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

namespace CRS.Storage.Transfer;

// 调度器只通过匿名管道交付凭据。错误回执禁止携带异常文本、路径、连接串和密钥。
internal static class Program
{
    private sealed record Request(string ArchivePath, Guid SourceBinding, string Scope, byte[] BackupKey,
        string? Source = null, string? Target = null, string? Sha256 = null, DisasterSchedule? Schedule = null);

    private static async Task<int> Main(string[] args)
    {
        const int limit = 65536;
        var buffer = new byte[limit + 1];
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        var stage = "Input";
        BackupReceipt? receipt = null;
        Request? input = null;
        int Finish(int code)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { Code = code, Stage = stage, Receipt = receipt }));
            if (code != 0 && args is ["schedule" or "watch"])
                Console.Error.WriteLine($"CRS_DR_ALERT code={code} stage={stage}");
            return code;
        }
        try
        {
            if (!Console.IsInputRedirected ||
                args is not (["backup" or "drill" or "verify" or "schedule" or "watch"] or ["recover", "--commit"])) return Finish(2);
            var action = args[0];
            var scheduled = action is "schedule" or "watch";
            var create = scheduled || action is "backup" or "drill";
            var count = await Console.OpenStandardInput().ReadAtLeastAsync(buffer, limit + 1, false, stop.Token);
            if (count > limit) return Finish(2);
            input = JsonSerializer.Deserialize<Request>(buffer.AsSpan(0, count), new JsonSerializerOptions
            {
                AllowDuplicateProperties = false,
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
            });
            if (input is null || scheduled != (input.Schedule != null) || !Path.IsPathFullyQualified(input.ArchivePath) || input.BackupKey is not { Length: 32 }
                || input.SourceBinding == Guid.Empty || string.IsNullOrWhiteSpace(input.Scope)
                || (create ? !Allowed(input.Source) || input.Sha256 != null : input.Source != null ||
                    input.Sha256 is not { Length: 64 } || !input.Sha256.All(char.IsAsciiHexDigit))
                || (action == "backup" ? input.Target != null : !Allowed(input.Target)))
                return Finish(2);

            if (scheduled)
            {
                stage = "Schedule";
                CryptographicOperations.ZeroMemory(buffer);
                return await RunScheduleAsync(input, action == "watch", stop.Token);
            }

            if (create)
            {
                stage = "Backup";
                receipt = PostgreSqlBackup.Create(input.Source!, input.SourceBinding, input.Scope,
                    input.ArchivePath, input.BackupKey, stop.Token);
                if (action == "backup") return Finish(0);
            }
            else receipt = new(input.SourceBinding, input.Scope, input.Sha256!.ToUpperInvariant());

            if (action != "verify")
            {
                stage = "Drill";
                PostgreSqlBackup.Restore(input.Target!, receipt, input.ArchivePath, input.BackupKey, token: stop.Token);
                if (action == "drill") return Finish(0);
                stage = "Commit";
                PostgreSqlBackup.Restore(input.Target!, receipt, input.ArchivePath, input.BackupKey, true, stop.Token);
            }
            // 提交结果不明时只能独立复核，绝不自动重试覆盖、启用绑定或切换宿主。
            stage = "Verify";
            PostgreSqlBackup.VerifyRestored(input.Target!, receipt, input.ArchivePath, input.BackupKey, token: stop.Token);
            return Finish(0);
        }
        catch (Exception)
        {
            return Finish(stop.IsCancellationRequested ? 130 : stage switch
            {
                "Input" => 2, "Schedule" => 7, "Backup" => 3, "Drill" => 4, "Commit" => 5, _ => 6
            });
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            CryptographicOperations.ZeroMemory(buffer);
            if (input?.BackupKey != null) CryptographicOperations.ZeroMemory(input.BackupKey);
        }
    }

    private static async Task<int> RunScheduleAsync(Request input, bool watch, CancellationToken token)
    {
        using var ticks = new PeriodicTimer(TimeSpan.FromMinutes(1));
        string? last = null;
        do
        {
            var result = input.Schedule!.Tick(DateTimeOffset.UtcNow, input.ArchivePath, input.SourceBinding, input.Scope,
                path => PostgreSqlBackup.Create(input.Source!, input.SourceBinding, input.Scope, path, input.BackupKey, token),
                (path, receipt) => PostgreSqlBackup.Restore(input.Target!, receipt, path, input.BackupKey, token: token), token);
            // 只在状态变化时通知，日志采集器可按 Code 进行告警，不能把归档路径或凭据写入告警渠道。
            var json = JsonSerializer.Serialize(result);
            if (json != last)
            {
                Console.WriteLine(json);
                if (result.Code != 0) Console.Error.WriteLine($"CRS_DR_ALERT code={result.Code} stage={result.Stage}");
                last = json;
            }
            if (!watch || result.Code is 2 or 130) return result.Code;
        } while (await ticks.WaitForNextTickAsync(token));
        return 130;
    }

    private static bool Allowed(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var options = new NpgsqlConnectionStringBuilder(value);
        return !string.IsNullOrWhiteSpace(options.Database) && !string.IsNullOrWhiteSpace(options.Host)
            && !options.Host.Contains(',') && options.Timeout > 0 && options.CommandTimeout > 0
            && (options.Host is "127.0.0.1" or "::1" || options.SslMode == SslMode.VerifyFull);
    }
}
