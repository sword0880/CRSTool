using System.Runtime.CompilerServices;
using CRS.Maintenance;

// 旧版客户端通过 CRS.Common 解析这些类型，转发后与新代码共享同一 CLR 类型。
[assembly: TypeForwardedTo(typeof(DataCleanupOptions))]
[assembly: TypeForwardedTo(typeof(DataCleanupEntry))]
[assembly: TypeForwardedTo(typeof(DataCleanupProgress))]
[assembly: TypeForwardedTo(typeof(DataCleanupStatus))]
[assembly: TypeForwardedTo(typeof(DataCleanupTask))]
[assembly: TypeForwardedTo(typeof(DataCleanupAutomaticPlan))]
[assembly: TypeForwardedTo(typeof(DataCleanupTaskOverview))]
[assembly: TypeForwardedTo(typeof(WorkerLogSettings))]
[assembly: TypeForwardedTo(typeof(NationalTeamRawRetention))]
