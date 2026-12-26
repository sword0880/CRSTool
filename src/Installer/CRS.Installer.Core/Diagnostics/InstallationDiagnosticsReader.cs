using System.Text.Json;
using System.Text;
using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Core.Diagnostics;

/// <summary>汇总 Desktop、Worker 与插件共用的安装事务和结构化维护日志。</summary>
public sealed class InstallationDiagnosticsReader
{
    private const int MaximumLogBytes = 1024 * 1024;
    private const int MaximumLogEvents = 30;

    public async Task<InstallationDiagnosticsReport> ReadAsync(
        string workerDataDirectory,
        string desktopInstallRoot,
        CancellationToken cancellationToken = default)
    {
        var transactions = new List<InstallationTransactionDiagnostic>();
        var errors = new List<InstallationLogDiagnostic>();
        var logWarnings = new List<string>();
        var workerData = Path.GetFullPath(workerDataDirectory);
        var desktopRoot = Path.GetFullPath(desktopInstallRoot);

        await ReadInstallationJournalAsync(
            new JsonInstallationJournal(workerData),
            "Worker/Plugin", transactions, cancellationToken);
        await ReadWorkerUpgradeJournalAsync(workerData, transactions, cancellationToken);
        await ReadInstallationJournalAsync(
            new JsonInstallationJournal(desktopRoot, "desktop-installation.json"),
            "Desktop", transactions, cancellationToken);

        await ReadErrorLogAsync(
            Path.Combine(workerData, "maintenance", "installer.jsonl"), "Worker/Plugin", errors, logWarnings, cancellationToken);
        await ReadErrorLogAsync(
            Path.Combine(desktopRoot, "maintenance", "installer.jsonl"), "Desktop", errors, logWarnings, cancellationToken);

        var summaries = new List<InstallationMaintenanceSummary>();
        if (Directory.GetParent(desktopRoot) is { } parent)
        {
            foreach (var product in new[] { "Desktop", "Background" })
                await ReadMaintenanceAsync(parent.FullName, product, summaries, logWarnings, cancellationToken);
        }

        return new InstallationDiagnosticsReport(
            DateTimeOffset.UtcNow,
            transactions.OrderByDescending(x => x.UpdatedAt).ToArray(),
            errors.OrderByDescending(x => x.TimestampUtc).Take(MaximumLogEvents).ToArray())
        { LogWarnings = logWarnings.ToArray(), Maintenance = summaries.ToArray() };
    }

    // 维护摘要仅供展示。即使某个产品的摘要损坏，也应能核对其它产品及恢复事务。
    private static async Task ReadMaintenanceAsync(string root, string product,
        List<InstallationMaintenanceSummary> output, List<string> warnings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.Combine(root, "Maintenance", product + "-maintenance.json");
        try
        {
            UpgradeFiles.RejectLinks(path);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
            var length = stream.Length;
            if (length is <= 0 or >= MaximumLogBytes) throw new InvalidDataException();
            var bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, token);
            var result = JsonSerializer.Deserialize<MaintenanceResult>(bytes);
            if (result?.Items is null || result.At == default ||
                result.Items.Any(i => i is null || i.Bytes < 0 || i.State is null || i.Reason is null))
                throw new InvalidDataException();
            var holds = result.Items.Where(i => i.State is "Blocked" or "Review").ToArray();
            output.Add(new(product, result.At, result.IsolatedBytes, result.RemovedBytes,
                holds.Length, holds.FirstOrDefault()?.Reason));
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Security.SecurityException or JsonException or OverflowException)
        {
            warnings.Add($"{product} 维护摘要不可用。");
        }
    }

    private static async Task ReadInstallationJournalAsync(
        JsonInstallationJournal journal,
        string source,
        List<InstallationTransactionDiagnostic> output,
        CancellationToken token)
    {
        // Use exactly the same schema and digest validation as the actual recovery coordinator.
        var record = await journal.ReadAsync(token);
        if (record is null) return;
        if ((source == "Desktop") != (record.Product == "CRS.Desktop.Wpf"))
            throw new InvalidDataException($"安装事务产品与日志来源不一致：{source}。");
        output.Add(new InstallationTransactionDiagnostic(
            source, record.Product, record.TransactionId.ToString("N"), record.PreviousVersion,
            record.CandidateVersion, record.Stage.ToString(), record.NewFactsPossible,
            record.FailureCode, record.UpdatedAt, GetRecoveryActions(record)));
    }

    private static async Task ReadWorkerUpgradeJournalAsync(
        string workerDataDirectory,
        List<InstallationTransactionDiagnostic> output,
        CancellationToken token)
    {
        var record = await new WorkerUpgradeJournalStore(workerDataDirectory).ReadAsync(token);
        if (record is null) return;
        var recovery = UpgradeRecoveryPolicy.PotentialActions(record);
        var scope = PluginRecoveryScope.Read(workerDataDirectory, record);
        if (scope is not null)
        {
            output.Add(new InstallationTransactionDiagnostic("Worker plugin", "CRS.Worker.Plugin." + scope.PluginId,
                record.Id, scope.PreviousPluginVersion, scope.CandidatePluginVersion, record.Stage,
                record.NewFactsPossible, null, record.UpdatedUtc, recovery));
            return;
        }
        if (record.PreviousVersion == record.CandidateVersion && record.Stage is not ("Committed" or "RolledBack"))
            recovery = ["Status"];
        output.Add(new InstallationTransactionDiagnostic(
            "Worker", "CRS.Worker.Service", record.Id, record.PreviousVersion,
            record.CandidateVersion, record.Stage, record.NewFactsPossible, null,
            record.UpdatedUtc, recovery));
    }

    private static string[] GetRecoveryActions(InstallationJournalEntry record)
    {
        if (record.Stage is InstallationStage.Committed or InstallationStage.RolledBack)
            return ["Status"];
        if (record.Product == "CRS.Worker.Service")
            return FirstInstallCoordinator.CanRecover(record)
                ? ["FirstInstallResume", "RerunOriginalSetup"] : ["Status", "FirstInstallManualRepair"];
        if (record.Product == "CRS.Desktop.Wpf")
            return ["DesktopRecover"];
        // 其它产品仍由各自的安装器处理；不能把 Worker 回滚动作套用到插件。
        return ["Status", "RerunInstaller"];
    }

    private static async Task ReadErrorLogAsync(
        string path,
        string source,
        List<InstallationLogDiagnostic> output,
        List<string> warnings,
        CancellationToken token)
    {
        try
        {
            UpgradeFiles.RejectLinks(path);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            var length = stream.Length;
            if (length == 0) return;
            var start = Math.Max(0, length - MaximumLogBytes);
            stream.Position = start;
            var bytes = new byte[(int)(length - start)];
            await stream.ReadExactlyAsync(bytes, token);
            // Skip a possibly split UTF-8/JSON record at the front of the bounded tail.
            var offset = start == 0 ? 0 : Array.IndexOf(bytes, (byte)'\n') + 1;
            if (start > 0)
            {
                warnings.Add($"{source} 安装日志较大，仅读取末尾 {MaximumLogBytes / 1024} KB。");
                if (offset == 0) return;
            }
            var lines = Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset).TrimStart('\uFEFF').Split('\n');
            var malformed = false;
            foreach (var line in lines.TakeLast(MaximumLogEvents * 4))
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) { malformed = true; continue; }
                    var level = ReadString(root, "Level");
                    if (level is not ("Error" or "Critical" or "Fatal")) continue;
                    var timestamp = root.TryGetProperty("TimestampUtc", out var time) &&
                        time.ValueKind == JsonValueKind.String && time.TryGetDateTimeOffset(out var parsed) ? parsed : DateTimeOffset.MinValue;
                    var eventName = ReadString(root, "Event") ?? "Unknown";
                    var transaction = root.TryGetProperty("TransactionId", out var id) && id.ValueKind == JsonValueKind.String
                        ? id.GetString() : null;
                    output.Add(new InstallationLogDiagnostic(source, timestamp, level, eventName, transaction));
                }
                catch (JsonException) { malformed = true; }
            }
            if (malformed) warnings.Add($"{source} 安装日志存在不完整或无法解析的行；事务状态仍由持久日志独立核验。");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.SecurityException)
        {
            // A diagnostic side log is not evidence of transaction state and must not disable recovery.
            warnings.Add($"{source} 安装错误日志暂不可读（{error.GetType().Name}）。");
        }
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}

public sealed record InstallationDiagnosticsReport(
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<InstallationTransactionDiagnostic> Transactions,
    IReadOnlyList<InstallationLogDiagnostic> Errors)
{
    public IReadOnlyList<string> LogWarnings { get; init; } = [];
    public IReadOnlyList<InstallationMaintenanceSummary> Maintenance { get; init; } = [];

    public bool HasUnresolvedTransactions => Transactions.Any(x =>
        x.Stage is not ("Committed" or "RolledBack"));
}

public sealed record InstallationMaintenanceSummary(string Product, DateTimeOffset At, long IsolatedBytes,
    long RemovedBytes, int ReviewCount, string? FirstReason);

public sealed record InstallationTransactionDiagnostic(
    string Source,
    string Product,
    string TransactionId,
    string PreviousVersion,
    string CandidateVersion,
    string Stage,
    bool NewFactsPossible,
    string? FailureCode,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<string> AvailableActions)
{
    public string AvailableActionsText => string.Join("、", AvailableActions);
}

public sealed record InstallationLogDiagnostic(
    string Source,
    DateTimeOffset TimestampUtc,
    string Level,
    string Event,
    string? TransactionId);
