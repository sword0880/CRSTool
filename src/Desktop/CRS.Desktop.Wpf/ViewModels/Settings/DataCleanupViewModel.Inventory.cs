using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.DesktopClient.Services;

namespace CRS.DesktopClient.ViewModels;

public sealed partial class DataCleanupViewModel
{
    // 本机盘点不占用 Worker 手动预览租约，也不调用清理或暂停接口。
    internal Func<CancellationToken,Task<StorageInventory>> ReadInventory {get;init;}=StorageInventoryReader.ReadAsync;
    [ObservableProperty] private string inventorySummary="尚未盘点。仅统计当前用户和本机 CRS 目录，按文件逻辑长度汇总。";
    [ObservableProperty] private string maintenanceSummary="";
    public bool HasStorageRows => inventory?.Rows.Count>0;
    public System.Collections.IEnumerable StorageRows => inventory?.Rows ?? [];
    private StorageInventory? inventory;
    public string PlanDue => TaskStatusKnown && AutomaticCleanupPlan?.NextDueAt is {} due
        ? $"下次计划（北京） {due.ToOffset(TimeSpan.FromHours(8)):yyyy-MM-dd HH:mm:ss}" : "下次计划待确认";
    [RelayCommand(IncludeCancelCommand=true)]
    private async Task InspectStorageAsync(CancellationToken token)
    {
        inventory=null;
        OnPropertyChanged(nameof(StorageRows));
        OnPropertyChanged(nameof(HasStorageRows));
        MaintenanceSummary="";
        InventorySummary="正在只读盘点，跳过链接和无法访问的目录…";
        try
        {
            var result=await Task.Run(()=>ReadInventory(token),token);
            token.ThrowIfCancellationRequested();
            inventory=result;
            OnPropertyChanged(nameof(StorageRows));
            OnPropertyChanged(nameof(HasStorageRows));
            InventorySummary=result.Summary;
            MaintenanceSummary=result.Maintenance;
        }
        catch(OperationCanceledException) when(token.IsCancellationRequested)
        {
            InventorySummary="已停止盘点。未提交任何清理操作。";
        }
        catch(Exception error) when(error is System.IO.IOException or UnauthorizedAccessException
            or System.IO.InvalidDataException or System.Security.SecurityException or ArgumentException or OverflowException)
        {
            InventorySummary="无法完成盘点，请检查目录访问权限。所有资料保留。";
        }
    }
}
