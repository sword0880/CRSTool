namespace CRS.Worker.Ipc;

/// <summary>运行时把命令交给哪一组处理方法。</summary>
internal enum WorkerCommandRoute { Core, Notifications, Cleanup, Documents, PluginQuery, FinancialData, AnnualRates, LogSettings, Vpn }

/// <summary>
/// 一条 Worker 管道命令的登记项。
/// Management 表示必须由管理员经控制通道调用，超时或失败时按“结果未知”回复，拒绝时写审计。
/// </summary>
internal sealed record WorkerCommand(string Name, bool Management, WorkerCommandRoute Route)
{
    public const int DefaultPayloadLimit = 4096;
    public const int DefaultMaxPageSize = 10;

    /// <summary>处理期间监视连接，客户端断开即取消。</summary>
    public bool ConnectedQuery { get; init; }
    public int PayloadLimit { get; init; } = DefaultPayloadLimit;
    public int MaxPageSize { get; init; } = DefaultMaxPageSize;
    /// <summary>为空时使用管道服务的默认处理期限。</summary>
    public TimeSpan? Timeout { get; init; }
    /// <summary>Linux 本机管理端也开放此命令。字段校验仍由 LinuxWorkerControlPolicy 逐条负责。</summary>
    public bool Linux { get; init; }
}

/// <summary>
/// Worker 管道命令的唯一登记表。新增命令时在这里登记权限、路由、限额和 Linux 开放范围，
/// Windows 管道服务、运行时分派和 Linux 管理端都从这里读取，不再各自维护命令名清单。
/// </summary>
internal static class WorkerCommands
{
    /// <summary>
    /// 单条命令可登记的最长处理期限。Windows 管道客户端的总期限按"读请求 + 本值 + 回写"推算，
    /// 定义在这里而不是管道服务里，是因为 Linux 管理端也链接本文件，而它不编译 Windows 管道服务。
    /// </summary>
    internal static readonly TimeSpan MaximumProcessingTimeout = TimeSpan.FromSeconds(24);

    private static WorkerCommand Query(string name, WorkerCommandRoute route) => new(name, false, route);
    private static WorkerCommand Manage(string name, WorkerCommandRoute route) => new(name, true, route);

    public static IReadOnlyList<WorkerCommand> All { get; } =
    [
        // 调度、历史和健康状态。
        Query("GetHealth", WorkerCommandRoute.Core),
        Query("GetJobs", WorkerCommandRoute.Core) with { MaxPageSize = 50, Linux = true },
        Query("GetDiagnosticJobs", WorkerCommandRoute.Core) with { Linux = true },
        Query("GetHistoryJobs", WorkerCommandRoute.Core) with { Linux = true },
        Query("GetHistory", WorkerCommandRoute.Core) with { Linux = true },
        Query("GetFilteredHistory", WorkerCommandRoute.Core) with { Linux = true },
        Query("GetHistoryByDate", WorkerCommandRoute.Core) with { MaxPageSize = 50, Linux = true },
        Query("GetTaskActivity", WorkerCommandRoute.Core) with { Linux = true },
        Query("GetExecution", WorkerCommandRoute.Core) with { Linux = true },
        Query("GetCommand", WorkerCommandRoute.Core) with { Linux = true },
        Query(WorkerProtocol.GetPluginPlanOptions, WorkerCommandRoute.Core) with { Linux = true },
        Manage("RunNow", WorkerCommandRoute.Core) with { Linux = true },
        Manage("Pause", WorkerCommandRoute.Core) with { Linux = true },
        Manage("Resume", WorkerCommandRoute.Core) with { Linux = true },
        Manage("ChangeSchedule", WorkerCommandRoute.Core) with { Linux = true },
        Manage("CancelRun", WorkerCommandRoute.Core) with { Linux = true },
        Manage(WorkerProtocol.AddPluginPlan, WorkerCommandRoute.Core) with { Linux = true },

        // 插件查询与私有资料。
        Query("QueryPlugin", WorkerCommandRoute.PluginQuery) with { ConnectedQuery = true },
        Manage(WorkerProtocol.PrivatePluginData, WorkerCommandRoute.PluginQuery),

        // 插件文档暂存。
        Manage("PutPluginDocument", WorkerCommandRoute.Documents) with { PayloadLimit = 32768 },
        Query("GetPluginDocument", WorkerCommandRoute.Documents),
        Query("ListPluginDocuments", WorkerCommandRoute.Documents),

        // 邮件与 Webhook 通知。
        Query("GetEmailSettings", WorkerCommandRoute.Notifications) with { Linux = true },
        Manage("SaveEmailSettings", WorkerCommandRoute.Notifications) with { PayloadLimit = 8192 },
        Manage("TestEmailSettings", WorkerCommandRoute.Notifications) with { Linux = true },
        Query("GetWebhookSettings", WorkerCommandRoute.Notifications) with { Linux = true },
        Manage("SaveWebhookSettings", WorkerCommandRoute.Notifications),
        Manage("TestWebhookSettings", WorkerCommandRoute.Notifications) with { Linux = true },

        // 数据清理。
        Query("BeginDataCleanupPreview", WorkerCommandRoute.Cleanup),
        Query("GetDataCleanupStatus", WorkerCommandRoute.Cleanup),
        Query("GetDataCleanupTasks", WorkerCommandRoute.Cleanup),
        Query(CRS.Maintenance.DataCleanupTask.HistoryCommand, WorkerCommandRoute.Cleanup),
        Manage("ExecuteDataCleanup", WorkerCommandRoute.Cleanup),
        Manage("PauseAutoCleanup", WorkerCommandRoute.Cleanup),
        Manage("SubmitDataCleanupTask", WorkerCommandRoute.Cleanup),
        Manage("AcknowledgeDataCleanupTask", WorkerCommandRoute.Cleanup),

        // 年度汇率。刷新会等待官方来源，期限略长于默认值。
        // 导入桌面快照会写入数据，但按调用者 SID 授权，普通用户通道可用。
        Query(WorkerProtocol.GetValuationExchangeRate, WorkerCommandRoute.AnnualRates) with { Timeout = MaximumProcessingTimeout },
        Query(WorkerProtocol.GetAnnualExchangeRates, WorkerCommandRoute.AnnualRates),
        Query(WorkerProtocol.RefreshAnnualExchangeRates, WorkerCommandRoute.AnnualRates) with { Timeout = MaximumProcessingTimeout },
        Query(WorkerProtocol.GetLegacyAnnualExchangeRates, WorkerCommandRoute.AnnualRates),
        Query(WorkerProtocol.GetLegacyAnnualExchangeRateSnapshot, WorkerCommandRoute.AnnualRates),
        Query(WorkerProtocol.ImportAnnualExchangeRateSnapshot, WorkerCommandRoute.AnnualRates) with { PayloadLimit = 80000 },

        // Worker 日志设置。
        Query(WorkerProtocol.GetWorkerLogSettings, WorkerCommandRoute.LogSettings),
        Manage(WorkerProtocol.SaveWorkerLogSettings, WorkerCommandRoute.LogSettings),

        // VPN。刷新节点和打开线路由处理方法按 caller.CanManage 自行授权，普通用户通道可用。
        Query(WorkerProtocol.GetVpnSettings, WorkerCommandRoute.Vpn),
        Manage(WorkerProtocol.SaveVpnSettings, WorkerCommandRoute.Vpn),
        Query(WorkerProtocol.RefreshVpnNodes, WorkerCommandRoute.Vpn),
        Query(WorkerProtocol.OpenVpnRoute, WorkerCommandRoute.Vpn),

        // 富途与金融数据源。访问外部来源的命令随连接断开取消。
        Query("GetFutuSettings", WorkerCommandRoute.FinancialData) with { Linux = true },
        Manage("SaveFutuSettings", WorkerCommandRoute.FinancialData) with { Linux = true },
        Manage("TestFutuSettings", WorkerCommandRoute.FinancialData) with { ConnectedQuery = true, Linux = true },
        Manage("FetchFutuSnapshot", WorkerCommandRoute.FinancialData) with { ConnectedQuery = true, Linux = true },
        Manage("ProbeFutuTrading", WorkerCommandRoute.FinancialData) with { ConnectedQuery = true },
        Manage("GetPersonalFutu", WorkerCommandRoute.FinancialData),
        Manage("SavePersonalFutu", WorkerCommandRoute.FinancialData),
        Manage("GetFutuConnection", WorkerCommandRoute.FinancialData),
        Manage("SaveFutuConnection", WorkerCommandRoute.FinancialData),
        Manage("ReadFutuAccount", WorkerCommandRoute.FinancialData) with { ConnectedQuery = true },
        // 研究数据集 P0 探测，只回传字段结构。同花顺 20 秒超时加来源排队，期限取上限。
        Manage("ProbeFinancialDataset", WorkerCommandRoute.FinancialData) with { ConnectedQuery = true, Timeout = MaximumProcessingTimeout },
        Query("GetFinancialDataSettings", WorkerCommandRoute.FinancialData) with { Linux = true },
        Manage("SaveFinancialDataSettings", WorkerCommandRoute.FinancialData) with { Linux = true },
        Manage("TestFinancialDataSettings", WorkerCommandRoute.FinancialData) with { ConnectedQuery = true, Linux = true },
        Query("FetchFinancialData", WorkerCommandRoute.FinancialData) with { ConnectedQuery = true, Linux = true },
    ];

    private static readonly Dictionary<string, WorkerCommand> ByName = All.ToDictionary(x => x.Name, StringComparer.Ordinal);

    /// <summary>未登记或为空时返回 null。畸形请求的命令可能为 null，调用方不必预先判空。</summary>
    public static WorkerCommand? Find(string? command) =>
        command is not null && ByName.TryGetValue(command, out var entry) ? entry : null;

    public static bool IsManagement(string? command) => Find(command)?.Management == true;

    /// <summary>已登记且不需要管理权限。未登记命令不算查询。</summary>
    public static bool IsQuery(string? command) => Find(command) is { Management: false };
}
