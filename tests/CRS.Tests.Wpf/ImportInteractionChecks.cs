using CRS.Application;
using CRS.DesktopClient.Services;
using CRS.DesktopClient.ViewModels;

internal static class ImportInteractionChecks
{
    public static async Task RunAsync()
    {
        var cases = new FakeUseCases(); var picker = new TestPicker(); var shell = new ShellViewModel(cases, picker);
        shell.Import.Broker = "FUTU";
        picker.Files = ["wrong.pdf"]; shell.Import.PickFutuDividendCommand.Execute(null);
        picker.Files = ["trades.xlsx"]; shell.Import.PickFutuTradesCommand.Execute(null);
        await shell.State.DisplayAsync(cases.Result);
        picker.Files = ["dividends.xlsx"]; shell.Import.PickFutuDividendCommand.Execute(null);
        if (shell.State.HasResult || shell.Import.FutuTradesLabel != "trades.xlsx") throw new Exception("替换股息文件未清除结果或影响交易文件。");
        picker.Files = []; shell.Import.PickFutuTradesCommand.Execute(null);
        if (shell.Import.FutuTradesLabel != "trades.xlsx") throw new Exception("取消选择清除了现有文件。");
        await shell.Import.CalculateCommand.ExecuteAsync(null);
        if (cases.LastRequest is null || !cases.LastRequest.Files.SequenceEqual(new[] { "dividends.xlsx", "trades.xlsx" })) throw new Exception("分开的富途文件未提交正确集合。");
        shell.Import.ClearFutuDividendCommand.Execute(null);
        if (shell.State.HasResult || shell.Import.FutuTradesLabel != "trades.xlsx" || shell.Import.ClearFutuDividendCommand.CanExecute(null)) throw new Exception("清除收入文件影响了交易或导出状态。");
        shell.Import.ClearFutuTradesCommand.Execute(null);
        if (shell.Import.CalculateCommand.CanExecute(null)) throw new Exception("没有文件仍允许计算。");
        picker.Files = ["retry.pdf"]; shell.Import.PickFutuDividendCommand.Execute(null);
        shell.State.IsBusy = true;
        if (shell.Import.PickFutuDividendCommand.CanExecute(null) || shell.Import.ClearFutuDividendCommand.CanExecute(null)) throw new Exception("运行中仍允许修改富途输入。");
        shell.State.IsBusy = false; shell.Import.Broker = "IBKR"; shell.Import.Broker = "FUTU";
        if (shell.Import.CalculateCommand.CanExecute(null)) throw new Exception("切换券商保留了旧文件。");
        // 期间清单独立选择；取消保持，清除与切换券商不能沿用旧声明。
        picker.Files=["periods.json"]; shell.Import.PickAccountPeriodsCommand.Execute(null);
        picker.Files=[]; shell.Import.PickAccountPeriodsCommand.Execute(null);
        if(shell.Import.AccountPeriodsLabel!="periods.json") throw new Exception("取消选择清除了期间清单。");
        picker.Files=["income.xlsx"]; shell.Import.PickFutuDividendCommand.Execute(null);
        await shell.Import.CalculateCommand.ExecuteAsync(null);
        if(cases.LastRequest?.AccountPeriodsPath!="periods.json") throw new Exception("期间清单未传入计算请求。");
        shell.State.IsBusy=true;
        if(shell.Import.PickAccountPeriodsCommand.CanExecute(null) || shell.Import.ClearAccountPeriodsCommand.CanExecute(null))
            throw new Exception("忙碌时仍允许改变期间依据。");
        shell.State.IsBusy=false; shell.Import.ClearAccountPeriodsCommand.Execute(null);
        await shell.Import.CalculateCommand.ExecuteAsync(null);
        if(cases.LastRequest?.AccountPeriodsPath is not null) throw new Exception("清除后仍提交期间依据。");
        picker.Files=["periods.json"]; shell.Import.PickAccountPeriodsCommand.Execute(null); shell.Import.Broker="IBKR";
        if(shell.Import.AccountPeriodsLabel=="periods.json") throw new Exception("切换券商保留了期间依据。");
        Console.WriteLine("期间导入交互通过：选择／取消、请求传递、忙碌、清除及券商切换隔离。");
        Console.WriteLine("富途交互验证通过：独立替换、取消保持、提交与清除、忙碌与券商切换（4 项）。");
    }
    private sealed class TestPicker : IUserInteraction
    {
        public string[] Files { get; set; } = [];
        public string? SavePath { get; set; }
        public string? Error { get; private set; }
        public bool ThrowOnError { get; set; } = true;
        public string[] PickFiles(string filter, bool multiple) => Files;
        public string? SaveFile(string filter, string fileName) => SavePath;
        public void ShowError(string message) { Error = message; if (ThrowOnError) throw new Exception(message); }
        public void OpenFolder(string path) { }
    }

    /// <summary>令牌下载成功才写入保险库；之后留空即可下载；失败不保存；可删除本机副本。</summary>
    internal static async Task FlexTokenAsync()
    {
        const string token = "123456789012345678901234";
        var cases = new FlexCases(); var picker = new TestPicker { SavePath = "flex.xml", ThrowOnError = false };
        var vault = new VaultInteractionChecks.FakeVault();
        var import = new ImportViewModel(new WorkspaceState(cases, picker), () => { }, vault) { QueryId = "778899", From = new(2026, 1, 1), To = new(2026, 12, 31) };
        Check(import.CanSaveToken && import.FlexStatusLabel.Contains("未保存"), "初始提示未保存");

        // 没有令牌时不请求。
        await import.DownloadCommand.ExecuteAsync(null);
        Check(cases.Tokens.Count == 0 && picker.Error?.Contains("服务令牌") == true, "无令牌不请求");

        // 下载失败不保存。
        cases.Fail = true; import.Token = token;
        await import.DownloadCommand.ExecuteAsync(null);
        Check(vault.FlexSaves == 0 && vault.IbkrFlexCredential is null && import.Token == "", "失败不保存且清空输入");

        // 下载成功后保存，界面输入清空。
        cases.Fail = false; import.Token = token; import.TokenExpiry = new(2027, 12, 31);
        await import.DownloadCommand.ExecuteAsync(null);
        Check(vault.IbkrFlexCredential is { QueryId: "778899", Token: token } && vault.IbkrFlexCredential.DeclaredExpiry == new DateOnly(2027, 12, 31) &&
              import.Token == "" && cases.Tokens.Last() == token && import.FlexStatusLabel.Contains("2027-12-31"), "成功下载后保存令牌");

        // 之后不输入令牌也能下载，且不重复写库。
        var saves = vault.FlexSaves;
        await import.DownloadCommand.ExecuteAsync(null);
        // 依次为：失败一次、成功一次、本次留空复用。
        Check(cases.Tokens.Count == 3 && cases.Tokens.Last() == token && vault.FlexSaves == saves, "留空使用已保存令牌");

        // 新窗口重新创建模型时从保险库读取查询 ID。
        var reopened = new ImportViewModel(new WorkspaceState(cases, picker), () => { }, vault);
        Check(reopened.QueryId == "778899" && reopened.TokenExpiry == new DateTime(2027, 12, 31), "重新打开读取已保存配置");

        // 删除本机副本。
        await import.ClearSavedTokenCommand.ExecuteAsync(null);
        Check(vault.IbkrFlexCredential is null && import.FlexStatusLabel.Contains("未保存") && !import.ClearSavedTokenCommand.CanExecute(null), "删除本机令牌");

        // 无保险库（旧宿主或冒烟模式）时仍按本次会话使用，不提供保存。
        var legacy = new ImportViewModel(new WorkspaceState(cases, picker), () => { });
        Check(!legacy.CanSaveToken && legacy.FlexStatusLabel.Contains("本次会话"), "无保险库时仅本次会话");
        Console.WriteLine("IBKR Flex 令牌界面通过：成功才保存、留空复用、失败不保存、删除本机副本。");
    }

    private sealed class FlexCases : FakeUseCases
    {
        public bool Fail { get; set; }
        public List<string> Tokens { get; } = [];
        public override Task DownloadAsync(string queryId, string token, DateOnly from, DateOnly to, string path, CancellationToken cancellation)
        {
            Tokens.Add(token);
            return Fail ? Task.FromException(new CRS.Domain.CrsException("IBKR 报告生成请求未被接受（错误码 1015），服务令牌已过期或无效。")) : Task.CompletedTask;
        }
    }

    private static void Check(bool ok, string name) { if (!ok) throw new Exception("导入页 Flex 断言失败：" + name); }
}
