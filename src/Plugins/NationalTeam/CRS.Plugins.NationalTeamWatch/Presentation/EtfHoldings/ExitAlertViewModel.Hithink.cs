using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CRS.Plugins.NationalTeamWatch.Domain;

namespace CRS.Plugins.NationalTeamWatch.Presentation;

public partial class ExitAlertViewModel
{
    public ObservableCollection<HithinkHolderRow> HithinkHolders { get; } = [];
    [ObservableProperty] private string hithinkStatus = "可读取上次同花顺采集结果或手动更新。";

    [RelayCommand] private Task ReadHithinkHolders() => LoadHithinkCheckAsync(false);
    [RelayCommand] private Task RefreshHithinkHolders() => LoadHithinkCheckAsync(true);

    private Task LoadHithinkCheckAsync(bool refresh) => Run(async () =>
    {
        if (ProofFund is not {} fund) return;
        var version = proofVersion;
        var key = new EtfKey(fund.Market, fund.Ticker);
        HithinkStatus = refresh ? "正在通过 Worker 更新同花顺前十大持有人…" : "正在读取上次采集结果…";
        try
        {
            if (refresh) await etfEvidence.RefreshHithinkHolderCheckAsync(key, lifetime);
            var check = await etfEvidence.ReadHithinkHolderCheckAsync(key, lifetime);
            if (version != proofVersion || lifetime.IsCancellationRequested) return;
            HithinkHolders.Clear();
            foreach (var row in check.Rows) HithinkHolders.Add(row);
            HithinkStatus = check.CapturedAt is null ? "尚无同花顺采集结果。请在 Worker 配置 HITHINK_FINANCE_API_KEY 后手动更新。" :
                $"最近成功采集 {check.CapturedAt:yyyy-MM-dd HH:mm:ss zzz}，{check.Rows.Count} 条。请求标识 {check.RequestId}。" +
                (check.MissingReviewedAccounts.Count == 0 ? "" : " 同报告期已核验账户未列入前十（不能认定为零持仓）：" + string.Join("、", check.MissingReviewedAccounts));
        }
        catch (OperationCanceledException) { if (version == proofVersion) HithinkStatus = "已停止等待。"; }
        catch (Exception error)
        {
            if (version == proofVersion) HithinkStatus = "同花顺核对未完成，请检查 Worker 任务记录、API Key 和版本。" + (error is System.IO.InvalidDataException ? error.Message : "");
        }
    });
}
