using CRS.Worker.Ipc;

/// <summary>命令登记表是管道权限的唯一来源，这里固定普通用户通道可用的命令，权限变化必须同时修改本检查。</summary>
internal static class WorkerCommandTableChecks
{
    // 不需要管理员控制通道的命令。新增或改变权限时须有意更新此清单。
    private static readonly string[] UserChannel =
    [
        "GetHealth", "GetJobs", "GetDiagnosticJobs", "GetHistoryJobs", "GetHistory", "GetFilteredHistory", "GetHistoryByDate",
        "GetTaskActivity", "GetExecution", "GetCommand", WorkerProtocol.GetPluginPlanOptions, "QueryPlugin",
        "GetPluginDocument", "ListPluginDocuments", "GetEmailSettings", "GetWebhookSettings",
        "BeginDataCleanupPreview", "GetDataCleanupStatus", "GetDataCleanupTasks", CRS.Maintenance.DataCleanupTask.HistoryCommand,
        WorkerProtocol.GetValuationExchangeRate, WorkerProtocol.GetAnnualExchangeRates, WorkerProtocol.RefreshAnnualExchangeRates, WorkerProtocol.GetLegacyAnnualExchangeRates,
        WorkerProtocol.GetLegacyAnnualExchangeRateSnapshot, WorkerProtocol.ImportAnnualExchangeRateSnapshot,
        WorkerProtocol.GetWorkerLogSettings, WorkerProtocol.GetVpnSettings, WorkerProtocol.RefreshVpnNodes, WorkerProtocol.OpenVpnRoute,
        "GetFutuSettings", "GetFinancialDataSettings", "FetchFinancialData"
    ];

    public static void Run()
    {
        var passed = 0;
        void Check(bool ok, string text) { if (!ok) throw new Exception("命令登记表：" + text); passed++; Console.WriteLine("PASS 命令登记表：" + text); }

        var all = WorkerCommands.All;
        Check(all.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() == all.Count, "命令名不重复");
        // 管道服务拒绝超过 40 字符的命令名，登记了也无法调用。
        Check(all.All(x => x.Name.Length is > 0 and <= 40), "命令名长度在管道上限内");
        Check(all.All(x => x.PayloadLimit is > 0 and < 131072 && x.MaxPageSize >= 1), "载荷与分页上限低于 128KiB 帧上限");
        // 客户端总期限由服务端三段期限相加得出；任何命令的处理期限都不能超过其中的处理段。
        Check(all.All(x => x.Timeout is null || x.Timeout <= BackgroundPipeServer.MaximumProcessingTimeout), "处理期限不超过客户端剩余等待时间");
        Check(BackgroundPipeServer.ClientDeadline == TimeSpan.FromSeconds(32), "客户端期限仍为 32 秒，与已安装 Worker 一致");
        var expected = UserChannel.ToHashSet(StringComparer.Ordinal);
        Check(UserChannel.All(x => WorkerCommands.Find(x) is not null), "固定的普通用户命令均已登记");
        Check(all.Where(x => !x.Management).Select(x => x.Name).ToHashSet(StringComparer.Ordinal).SetEquals(expected),
            "普通用户通道可用的命令与固定清单一致");
        Check(all.All(x => BackgroundPipeServer.IsMutation(x.Name) == x.Management), "客户端选择控制通道的依据与登记一致");
        Check(WorkerCommands.Find("AuditDenied") is null && WorkerCommands.Find(null) is null && WorkerCommands.Find("unknown") is null &&
              !WorkerCommands.IsQuery("AuditDenied"), "内部转写命令和未知命令不在登记表中，仍写审计");
        Check(WorkerCommands.Find("GetJobs")?.MaxPageSize == 50 &&
              WorkerCommands.Find("GetDiagnosticJobs")?.MaxPageSize == 10 &&
              WorkerCommands.Find("GetHistory")?.MaxPageSize == 10, "服务计划独立支持每页 50 条");
        Check(WorkerCommands.Find("GetHistoryByDate")?.MaxPageSize == 50 &&
              WorkerCommands.Find(WorkerProtocol.RefreshAnnualExchangeRates)?.Timeout == TimeSpan.FromSeconds(24) &&
              WorkerCommands.Find(WorkerProtocol.ImportAnnualExchangeRateSnapshot)?.PayloadLimit == 80000 &&
              WorkerCommands.Find("PutPluginDocument")?.PayloadLimit == 32768 &&
              WorkerCommands.Find("SaveEmailSettings")?.PayloadLimit == 8192, "原有分页、期限和载荷特例保持不变");
        Check(all.Where(x => x.ConnectedQuery).Select(x => x.Name).ToHashSet(StringComparer.Ordinal).SetEquals(
            ["QueryPlugin", "FetchFinancialData", "TestFinancialDataSettings", "TestFutuSettings", "FetchFutuSnapshot", "ProbeFutuTrading", "ReadFutuAccount", "ProbeFinancialDataset"]),
            "断开即取消的命令与原清单一致");
        Console.WriteLine($"PASS 命令登记表 {passed} 项，共 {all.Count} 条命令。");
    }
}
