using System.Collections.ObjectModel;
using System.IO;
using System.Diagnostics;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Installer.Core.Diagnostics;

namespace CRS.DesktopClient.ViewModels;

public partial class BackgroundServiceViewModel
{
    private readonly InstallationDiagnosticsReader installationDiagnostics = new();
    private bool lastInstallationDiagnosticsSucceeded;
    public ObservableCollection<InstallationTransactionDiagnostic> InstallationTransactions { get; } = [];
    public ObservableCollection<InstallationLogDiagnostic> InstallationErrors { get; } = [];

    [ObservableProperty] private string installationDiagnosticsStatus = "尚未读取安装事务。";
    [ObservableProperty] private bool isLoadingInstallationDiagnostics;
    [ObservableProperty] private string installationDiagnosticsSummary = "安装维护记录尚未读取。";


    [RelayCommand]
    private async Task OpenInstallationRecoveryAsync(InstallationTransactionDiagnostic? transaction)
    {
        if (transaction is null || lifetime.IsCancellationRequested || !lastInstallationDiagnosticsSucceeded ||
            IsLoadingInstallationDiagnostics || !InstallationTransactions.Contains(transaction)) return;
        try
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (transaction.Product == "CRS.Desktop.Wpf")
            {
                if (!transaction.AvailableActions.Contains("DesktopRecover"))
                {
                    InstallationDiagnosticsStatus = "该 Desktop 事务没有可执行的恢复入口。";
                    return;
                }
                var manager = Path.Combine(programFiles, "CRS", "Desktop", "maintenance", "CRS.Desktop.Installer.exe");
                if (!File.Exists(manager))
                {
                    InstallationDiagnosticsStatus = "未找到已注册的 Desktop C# 安装管理器。请先运行对应版本的 CRS-Desktop-Setup-x64.exe；当前不会尝试用 Worker 安装器替代。";
                    return;
                }
                if (MessageBox.Show("确认恢复选中的 Desktop 安装事务？", "Desktop 恢复",
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
                var desktopStart = new ProcessStartInfo(manager) { UseShellExecute = true, Verb = "runas", ArgumentList = { "recover" } };
                await RunRecoveryAsync(desktopStart, transaction);
                return;
            }

            if (!transaction.Product.StartsWith("CRS.Worker", StringComparison.Ordinal))
            {
                InstallationDiagnosticsStatus = "该产品尚未注册独立恢复管理器。为避免跨产品误操作，未启动其它安装器。";
                return;
            }

            var workerManager = Path.Combine(programFiles, "CRS", "WorkerInstaller", "CRS.Installer.Windows.exe");
            if (!File.Exists(workerManager))
            {
                InstallationDiagnosticsStatus = "未找到 Worker C# 安装管理器，请先修复 Worker 安装管理器部署。";
                return;
            }

            var actions = transaction.AvailableActions;
            if (transaction.Source == "Worker/Plugin")
            {
                if (!actions.Contains("FirstInstallResume"))
                {
                    InstallationDiagnosticsStatus = "此首装事务没有可执行的恢复动作，请核对安装日志。";
                    return;
                }
                if (MessageBox.Show("确认续作 Worker 首次安装？仅会恢复原发行，不会回滚或覆盖数据库。若安装文件不完整，请重新运行原版本安装包。",
                    "Worker 首装恢复", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
                var firstStart = new ProcessStartInfo(workerManager) { UseShellExecute = true, Verb = "runas" };
                firstStart.ArgumentList.Add("recover-first-install");
                await RunRecoveryAsync(firstStart, transaction);
                return;
            }
            var isPlugin = transaction.Source == "Worker plugin" && transaction.Product.StartsWith("CRS.Worker.Plugin.", StringComparison.Ordinal);
            var recoveryTitle = isPlugin ? "后台插件恢复" : "Worker 升级恢复";
            var recoveryTarget = isPlugin ? transaction.Product["CRS.Worker.Plugin.".Length..] : "Worker";
            var canRetry = actions.Contains("RetryCandidate");
            var canRestore = actions.Contains("RestorePrevious");
            var canResume = actions.Contains("ResumeConfirmed");
            var statusOnly = actions.Contains("Status") || actions.Contains("WorkerRecoverStatus");
            string action;
            if (canRetry && canRestore)
            {
                var choice = MessageBox.Show(
                    transaction.NewFactsPossible
                        ? "该事务可能已经产生新数据，系统禁止回滚。是否重试候选版本？\n选择“是”重试；选择“否”或取消均不执行。"
                        : "请选择恢复方式：\n“是”重试候选版本；“否”恢复上一版本。\n恢复前请确认后台业务已停止。",
                    recoveryTitle, MessageBoxButton.YesNoCancel,
                    transaction.NewFactsPossible ? MessageBoxImage.Warning : MessageBoxImage.Question);
                if (choice == MessageBoxResult.Cancel || (transaction.NewFactsPossible && choice != MessageBoxResult.Yes)) return;
                action = choice == MessageBoxResult.Yes ? "RetryCandidate" : "RestorePrevious";
            }
            else if (canRetry)
            {
                if (MessageBox.Show($"确认重试 {recoveryTarget} 候选版本？", recoveryTitle,
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
                action = "RetryCandidate";
            }
            else if (canRestore)
            {
                if (transaction.NewFactsPossible)
                {
                    InstallationDiagnosticsStatus = "事务可能已产生新数据，拒绝启动回滚。";
                    return;
                }
                if (MessageBox.Show($"确认恢复 {recoveryTarget} 上一版本？", recoveryTitle,
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
                action = "RestorePrevious";
            }
            else if (canResume)
            {
                if (MessageBox.Show($"确认恢复已确认的 {recoveryTarget} 版本？", recoveryTitle,
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
                action = "ResumeConfirmed";
            }
            else if (statusOnly) action = "Status";
            else
            {
                InstallationDiagnosticsStatus = "当前事务没有受支持的恢复动作。";
                return;
            }

            var start = new ProcessStartInfo(workerManager) { UseShellExecute = true };
            if (action != "Status") start.Verb = "runas";
            start.ArgumentList.Add(isPlugin ? "recover-plugin" : "recover");
            start.ArgumentList.Add(action);
            if (isPlugin) { start.ArgumentList.Add("--plugin"); start.ArgumentList.Add(recoveryTarget); }
            await RunRecoveryAsync(start, transaction);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            InstallationDiagnosticsStatus = error.NativeErrorCode == 1223
                ? "已取消管理员授权，未执行恢复。"
                : "无法启动对应安装管理器：" + error.Message;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            InstallationDiagnosticsStatus = "启动恢复工具失败：" + error.Message;
        }
    }

    private async Task RunRecoveryAsync(ProcessStartInfo start, InstallationTransactionDiagnostic transaction)
    {
        start.ArgumentList.Add("--transaction-id");
        start.ArgumentList.Add(transaction.TransactionId);
        start.ArgumentList.Add("--expected-stage");
        start.ArgumentList.Add(transaction.Stage);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动恢复管理器。");
        InstallationDiagnosticsStatus = "恢复管理器正在执行，请等待完成。";
        // Do not cancel or terminate an elevated installation transaction if the WPF session closes.
        await process.WaitForExitAsync();
        if (lifetime.IsCancellationRequested) return;
        var exitCode = process.ExitCode;
        if (transaction.Product.StartsWith("CRS.Worker.", StringComparison.Ordinal))
            await ReadServiceHealthAsync();
        await RefreshInstallationDiagnosticsAsync();
        var resultMessage = exitCode == 0
            ? "恢复工具已结束，请核对刷新后的事务阶段和服务状态。"
            : $"恢复工具未成功（退出码 {exitCode}）。请核对事务是否变化、管理器版本和安装维护日志。";
        InstallationDiagnosticsStatus = resultMessage + Environment.NewLine + InstallationDiagnosticsStatus;
    }

    private bool CanRefreshInstallationDiagnostics() =>
        !IsLoadingInstallationDiagnostics && !lifetime.IsCancellationRequested;

    [RelayCommand(CanExecute = nameof(CanRefreshInstallationDiagnostics))]
    private async Task RefreshInstallationDiagnosticsAsync()
    {
        if (!CanRefreshInstallationDiagnostics()) return;
        IsLoadingInstallationDiagnostics = true;
        lastInstallationDiagnosticsSucceeded = false;
        InstallationDiagnosticsStatus = "正在读取 Desktop、Worker 和插件安装记录……";
        try
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var commonData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            var workerData = Path.Combine(commonData, "CRS", "Background");
            var desktopRoot = Path.Combine(programFiles, "CRS", "Desktop");
            var report = await installationDiagnostics.ReadAsync(workerData, desktopRoot, lifetime);

            InstallationTransactions.Clear();
            foreach (var item in report.Transactions) InstallationTransactions.Add(item);
            InstallationErrors.Clear();
            foreach (var item in report.Errors) InstallationErrors.Add(item);

            var unresolved = report.Transactions.Count(x => x.Stage is not ("Committed" or "RolledBack"));
            InstallationDiagnosticsSummary = unresolved == 0
                ? $"已检查 {report.Transactions.Count} 条安装事务，未发现未完成事务；最近错误 {report.Errors.Count} 条。"
                : $"发现 {unresolved} 条尚未完成的安装事务，请先核对恢复状态。";
            if (report.LogWarnings.Count > 0)
                InstallationDiagnosticsSummary += Environment.NewLine + string.Join(Environment.NewLine, report.LogWarnings);
            foreach (var product in new[] { "Desktop", "Background" })
            {
                var file = Path.Combine(programFiles,"CRS","Maintenance",product+"-maintenance.json");
                try
                {
                    if (new FileInfo(file) is not { Exists:true, Length: >0 and < 1048576 }) continue;
                    var result = System.Text.Json.JsonSerializer.Deserialize<CRS.Installer.Core.Transactions.MaintenanceResult>(
                        await File.ReadAllBytesAsync(file,lifetime));
                    if (result?.Items is null) continue;
                    var holds = result.Items.Where(i=>i.State is "Blocked" or "Review").ToArray();
                    InstallationDiagnosticsSummary += Environment.NewLine +
                        $"{product} 维护 {result.At.ToLocalTime():MM-dd HH:mm} · 隔离 {result.IsolatedBytes/1048576d:F1} MiB · 回收 {result.RemovedBytes/1048576d:F1} MiB · 待核查 {holds.Length}" +
                        (holds.Length==0 ? "" : "（"+holds[0].Reason+"）");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                { InstallationDiagnosticsSummary += Environment.NewLine + product + " 维护摘要不可用。"; }
            }
            lastInstallationDiagnosticsSucceeded = true;
            InstallationDiagnosticsStatus = $"读取于 {report.GeneratedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}；本检查只读，不会自动执行恢复。";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Security.SecurityException or System.Text.Json.JsonException)
        {
            // Do not leave executable buttons backed by stale diagnostic rows.
            InstallationTransactions.Clear();
            InstallationErrors.Clear();
            InstallationDiagnosticsStatus = "读取安装维护记录失败：" + error.Message;
            InstallationDiagnosticsSummary = "无法确认安装维护状态，请检查管理员权限及维护目录。";
        }
        finally
        {
            IsLoadingInstallationDiagnostics = false;
        }
    }
}
