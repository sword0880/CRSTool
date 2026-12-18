using System.Collections.ObjectModel;
using System.IO;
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
