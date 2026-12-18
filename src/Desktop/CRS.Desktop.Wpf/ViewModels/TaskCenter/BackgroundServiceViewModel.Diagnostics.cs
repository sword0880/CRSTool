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
    public ObservableCollection<InstallationTransactionDiagnostic> InstallationTransactions { get; } = [];
    public ObservableCollection<InstallationLogDiagnostic> InstallationErrors { get; } = [];

    [ObservableProperty] private string installationDiagnosticsStatus = "尚未读取安装事务。";
    [ObservableProperty] private bool isLoadingInstallationDiagnostics;
    [ObservableProperty] private string installationDiagnosticsSummary = "安装维护记录尚未读取。";


    [RelayCommand]
    private void OpenInstallationRecovery(InstallationTransactionDiagnostic? transaction)
    {
        if (transaction is null || lifetime.IsCancellationRequested) return;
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
                Process.Start(new ProcessStartInfo(manager) { UseShellExecute = true, Verb = "runas", ArgumentList = { "recover" } });
                InstallationDiagnosticsStatus = "已请求管理员启动 Desktop 恢复工具。请按工具输出完成核对。";
                return;
            }

            if (!transaction.Product.StartsWith("CRS.Worker", StringComparison.Ordinal))
            {
                InstallationDiagnosticsStatus = "该产品尚未注册独立恢复管理器。为避免跨产品误操作，未启动其它安装器。";
                return;
            }

            if (transaction.Source == "Worker/Plugin")
            {
                InstallationDiagnosticsStatus = "这是 Worker 首装事务，当前仅支持人工修复，不会调用升级回滚工具。";
                return;
            }

            var workerManager = Path.Combine(programFiles, "CRS", "WorkerInstaller", "CRS.Installer.Windows.exe");
            if (!File.Exists(workerManager))
            {
                InstallationDiagnosticsStatus = "未找到 Worker C# 安装管理器，请先修复 Worker 安装管理器部署。";
                return;
            }

            var actions = transaction.AvailableActions;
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
                    "Worker 升级恢复", MessageBoxButton.YesNoCancel,
                    transaction.NewFactsPossible ? MessageBoxImage.Warning : MessageBoxImage.Question);
                if (choice == MessageBoxResult.Cancel || (transaction.NewFactsPossible && choice != MessageBoxResult.Yes)) return;
                action = choice == MessageBoxResult.Yes ? "RetryCandidate" : "RestorePrevious";
            }
            else if (canRetry)
            {
                if (MessageBox.Show("确认重试 Worker 候选版本？", "Worker 升级恢复",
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
                if (MessageBox.Show("确认恢复 Worker 上一版本？", "Worker 升级恢复",
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
                action = "RestorePrevious";
            }
            else if (canResume)
            {
                if (MessageBox.Show("确认恢复已确认的 Worker 版本？", "Worker 恢复",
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
            start.ArgumentList.Add("recover");
            start.ArgumentList.Add(action);
            Process.Start(start);
            InstallationDiagnosticsStatus = action == "Status"
                ? "已打开 Worker 事务状态查询。"
                : $"已请求管理员执行 Worker 恢复动作：{action}。";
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

    private bool CanRefreshInstallationDiagnostics() =>
        !IsLoadingInstallationDiagnostics && !lifetime.IsCancellationRequested;

    [RelayCommand(CanExecute = nameof(CanRefreshInstallationDiagnostics))]
    private async Task RefreshInstallationDiagnosticsAsync()
    {
        if (!CanRefreshInstallationDiagnostics()) return;
        IsLoadingInstallationDiagnostics = true;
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
            InstallationDiagnosticsStatus = $"读取于 {report.GeneratedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}；本检查只读，不会自动执行恢复。";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or System.Security.SecurityException or System.Text.Json.JsonException)
        {
            InstallationDiagnosticsStatus = "读取安装维护记录失败：" + error.Message;
            InstallationDiagnosticsSummary = "无法确认安装维护状态，请检查管理员权限及维护目录。";
        }
        finally
        {
            IsLoadingInstallationDiagnostics = false;
        }
    }
}
