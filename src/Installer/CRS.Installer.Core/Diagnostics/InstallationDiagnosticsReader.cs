using System.Text.Json;
using System.Text.Json.Serialization;
using CRS.Installer.Core.Transactions;

namespace CRS.Installer.Core.Diagnostics;

/// <summary>汇总 Desktop、Worker 与插件共用的安装事务和结构化维护日志。</summary>
public sealed class InstallationDiagnosticsReader
{
    private const int MaximumJournalBytes = 32 * 1024;
    private const int MaximumLogBytes = 1024 * 1024;
    private const int MaximumLogEvents = 30;
    private static readonly JsonSerializerOptions JournalOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<InstallationDiagnosticsReport> ReadAsync(
        string workerDataDirectory,
        string desktopInstallRoot,
        CancellationToken cancellationToken = default)
    {
        var transactions = new List<InstallationTransactionDiagnostic>();
        var errors = new List<InstallationLogDiagnostic>();
        var workerData = Path.GetFullPath(workerDataDirectory);
        var desktopRoot = Path.GetFullPath(desktopInstallRoot);

        await ReadInstallationJournalAsync(
            Path.Combine(workerData, "maintenance", "installation.json"),
            "Worker/Plugin", transactions, cancellationToken);
        await ReadWorkerUpgradeJournalAsync(workerData, transactions, cancellationToken);
        await ReadInstallationJournalAsync(
            Path.Combine(desktopRoot, "maintenance", "desktop-installation.json"),
            "Desktop", transactions, cancellationToken);

        await ReadErrorLogAsync(
            Path.Combine(workerData, "maintenance", "installer.jsonl"), "Worker/Plugin", errors, cancellationToken);
        await ReadErrorLogAsync(
            Path.Combine(desktopRoot, "maintenance", "installer.jsonl"), "Desktop", errors, cancellationToken);

        return new InstallationDiagnosticsReport(
            DateTimeOffset.UtcNow,
            transactions.OrderByDescending(x => x.UpdatedAt).ToArray(),
            errors.OrderByDescending(x => x.TimestampUtc).Take(MaximumLogEvents).ToArray());
    }

    private static async Task ReadInstallationJournalAsync(
        string path,
        string source,
        List<InstallationTransactionDiagnostic> output,
        CancellationToken token)
    {
        UpgradeFiles.RejectLinks(path);
        if (!File.Exists(path)) return;
        var info = new FileInfo(path);
        if (info.Length is <= 0 or > MaximumJournalBytes)
            throw new InvalidDataException($"安装事务日志大小异常：{source}。");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var record = await JsonSerializer.DeserializeAsync<InstallationJournalEntry>(stream, JournalOptions,
            cancellationToken: token) ?? throw new InvalidDataException($"安装事务日志无法解析：{source}。");
        if (record.SchemaVersion != 1 || record.TransactionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(record.Product) || !Enum.IsDefined(record.Stage) ||
            !Version.TryParse(record.CandidateVersion, out _))
            throw new InvalidDataException($"安装事务日志结构无效：{source}。");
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
        var recovery = record.Stage switch
        {
            "Committed" or "RolledBack" => new[] { "Status", "ResumeConfirmed" },
            "NeedsManualRepair" => new[] { "Status" },
            _ when !record.NewFactsPossible => new[] { "Status", "RetryCandidate", "RestorePrevious" },
            _ => new[] { "Status", "RetryCandidate" }
        };
        var scope = PluginRecoveryScope.Read(workerDataDirectory, record);
        if (scope is not null)
        {
            var pluginActions = new List<string> { "Status" };
            if (record.Stage is "Committed" or "RolledBack") pluginActions.Add("ResumeConfirmed");
            else
            {
                if (record.BackupManifestHash is not null && record.Stage != "RollingBack") pluginActions.Add("RetryCandidate");
                if (!record.NewFactsPossible) pluginActions.Add("RestorePrevious");
            }
            output.Add(new InstallationTransactionDiagnostic("Worker plugin", "CRS.Worker.Plugin." + scope.PluginId,
                record.Id, scope.PreviousPluginVersion, scope.CandidatePluginVersion, record.Stage,
                record.NewFactsPossible, null, record.UpdatedUtc, pluginActions));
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
        CancellationToken token)
    {
        UpgradeFiles.RejectLinks(path);
        if (!File.Exists(path)) return;
        var info = new FileInfo(path);
        if (info.Length <= 0) return;
        if (info.Length > MaximumLogBytes)
            throw new InvalidDataException($"安装日志超过诊断读取上限：{source}。");
        var lines = await File.ReadAllLinesAsync(path, token);
        foreach (var line in lines.TakeLast(MaximumLogEvents * 4))
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var level = ReadString(root, "Level");
            if (level is not ("Error" or "Critical" or "Fatal")) continue;
            var timestamp = root.TryGetProperty("TimestampUtc", out var time) &&
                time.TryGetDateTimeOffset(out var parsed) ? parsed : DateTimeOffset.MinValue;
            var eventName = ReadString(root, "Event") ?? "Unknown";
            var transaction = root.TryGetProperty("TransactionId", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString() : null;
            output.Add(new InstallationLogDiagnostic(source, timestamp, level, eventName, transaction));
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
    public bool HasUnresolvedTransactions => Transactions.Any(x =>
        x.Stage is not ("Committed" or "RolledBack"));
}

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
