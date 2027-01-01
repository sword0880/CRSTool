using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Worker.Abstractions;
using CRS.Worker.Ipc;

namespace CRS.DesktopClient.ViewModels;

public partial class BackgroundServiceViewModel
{
    private const int PlanPageSize = 50;
    private int planOffset;
    private bool smallRequests;
    public ObservableCollection<ServicePlanItem> VisiblePlans { get; } = [];
    public bool HasPreviousPlans => planOffset > 0;
    public string PlanPageText => $"第 {planOffset / PlanPageSize + 1} 页 · {VisiblePlans.Count} 行" +
        (planOffset == 0 ? "（含 1 项维护）" : "") + (smallRequests ? " · 兼容模式，每次读取 10 项" : "");

    // 缓存已读取的计划供任务筛选和返回上一页使用。维护行只出现在首页。
    private void SyncVisiblePlans()
    {
        var count = Math.Clamp(PlanRows.Count - planOffset, 0, PlanPageSize);
        while (VisiblePlans.Count > count) VisiblePlans.RemoveAt(VisiblePlans.Count - 1);
        for (int i = 0; i < count; i++)
        {
            var row = PlanRows[planOffset+i];
            if (i == VisiblePlans.Count) VisiblePlans.Add(row);
            else if (VisiblePlans[i] != row) VisiblePlans[i] = row;
        }
        OnPropertyChanged(nameof(HasPreviousPlans));
        OnPropertyChanged(nameof(HasMoreJobs));
        OnPropertyChanged(nameof(PlanPageText));
    }

    private void ShowPlansAt(int offset)
    {
        planOffset = offset;
        SyncVisiblePlans();
        SelectedPlan = VisiblePlans.FirstOrDefault(x => !x.IsMaintenance) ?? VisiblePlans.FirstOrDefault();
    }

    [RelayCommand]
    private void PreviousPlans()
    {
        if (!Busy && HasPreviousPlans) ShowPlansAt(planOffset - PlanPageSize);
    }

    // 旧版服务拒绝 50 条请求，或长名称导致超帧时，只缩小只读请求，不改变其他命令限额。
    private async Task<BackgroundResponse> ReadPlansAsync(string? cursor)
    {
        if (cursor == null) smallRequests = false;
        var jobs = new List<TaskDefinition>();
        var seen = new HashSet<string?>(StringComparer.Ordinal) { cursor };
        while (true)
        {
            int size = smallRequests ? 10 : PlanPageSize;
            var reply = await client.SendAsync(new(WorkerProtocol.Version, Guid.NewGuid(),
                "GetJobs", Cursor: cursor, PageSize: size), lifetime);
            lifetime.ThrowIfCancellationRequested();
            if (!smallRequests && reply.Code is "InvalidRequest" or "PayloadTooLarge")
            {
                smallRequests = true;
                continue;
            }
            if (reply.Code != "Ok") return reply;
            var rows = reply.Jobs ?? [];
            if (rows.Count > size || reply.NextCursor != null && (rows.Count == 0 || !seen.Add(reply.NextCursor)))
                throw new InvalidOperationException("计划分页返回无效。");
            jobs.AddRange(rows);
            if (!smallRequests || reply.NextCursor == null || jobs.Count >= PlanPageSize || rows.Count < size)
                return reply with { Jobs = jobs.ToArray() };
            cursor = reply.NextCursor;
        }
    }
}
