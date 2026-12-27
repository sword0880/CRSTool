# CRS.Common

CRS 主程序、后台 Worker 与各业务插件共同使用的基础实现库（纯 .NET BCL，`net10.0`）。只复用**机制**，不复用业务数据、密钥或政策。

## 引用方式

例如从 `src/Plugins/<Plugin>/` 下的插件后台项目引用公共项目：

```xml
<ProjectReference Include="../../../Shared/CRS.Common/CRS.Common.csproj" />
```

示例：每个插件或证据仓储单独创建自己的实例：

```csharp
using CRS.Common.Concurrency;
using CRS.Common.Integrity;

// Per store; do not make static or share across unrelated plugins.
var reads = new PriorityReadAdmission(capacity: 4, maximumQueryBurst: 8);
using (await reads.EnterAsync(priority: true, cancellationToken))
{
    // Stream and verify the caller's private data in the caller's own storage.
}
string identity = ContentFingerprint.Sha256(payload);
if (!ContentFingerprint.Matches(identity, payload))
    throw new InvalidDataException("Content changed.");
```

- [CRS.Concurrency](../CRS.Concurrency) 独立承载工作准入、读取优先级与作用域，旧客户端通过 [类型转发](Concurrency/TypeForwards.cs) 使用六个历史类型。
- `PriorityReadAdmission`：有界异步读取租约、查询优先与后台防饥饿、取消、纯数量指标。调用方必须 Dispose 租约；实例隔离，不使用静态单例。
- `ContentFingerprint`：标准 SHA256 内容身份生成与校验。不证明来源许可、原件可知时点或财务可靠性。
- `CRS.Common` 不允许引用 `CRS.Plugins.*`、`CRS.Worker.*`、`CRS.Infrastructure`、WPF、Sqlite 或税务业务。
- 已有宿主级来源共享预算在 `CRS.Worker.Abstractions.IBackgroundSourceContext`，通知发送在 `CRS.Notifications`；不要在这里重复造全局来源限速或通知引擎。
- `RawEvidenceStore` 的发行人白名单、8MiB/受审16MiB等单源大小规则、SQLite证据生命周期及Q15审计仍属于 `NationalTeam`；后续分离文件原子写入时只能共享原语，必须由业务插件注入其限制与授权。

## 文件存储边界

[CRS.Storage.Files](../CRS.Storage.Files) 独立承载路径校验、内容指纹、已验证文件租约、认证 JSON 文件、严格 JSON 解析、文档暂存及其消息类型。该项目只依赖 BCL。命名空间保持不变，旧客户端通过 [CLR 转发](IO/TypeForwards.cs) 解析 9 个公共类型。文件校验机制不管理数据库事务，来源许可、业务保留期和加密密钥均由调用方负责。

## 金融数据边界

- 插件仍通过 `IFinancialDataGateway`、`FinancialDataRequest`、`FinancialDataReply` 与宿主交互。这三个类型与 `FinancialDataSettings` 一起定义在 [CRS.FinancialData.Contracts](../CRS.FinancialData.Contracts)，保留原命名空间，Common 为旧客户端提供[类型转发](Net/TypeForwards.cs)。新增供应商配置和管理命令放到 [Worker IPC](../../Worker/CRS.Worker.Ipc/FinancialDataManagement.cs)，Windows 与 Linux 共享同一份定义。
- [同花顺传输](../../Worker/CRS.Worker.Service/Sources/HithinkHttpClient.cs) 由 Worker 负责，使用宿主提供的凭据和来源预算。Common 中的 `HithinkFinanceClient` 仅保留旧插件调用的两个静态时间方法，新代码使用 `BeijingClock`。直接调用旧 HTTP 构造函数、请求方法或旧管理类型的外部项目需要迁移并重新编译。
- 官方汇率读取、报价快照和历史记录已移至 [CRS.ExchangeRates](../CRS.ExchangeRates)，命名空间与 JSON 格式保持不变。直接引用旧程序集的外部程序需要改用新项目并重新编译。
- 清理任务、日志设置和原件保留标记已移至 [CRS.Maintenance.Contracts](../CRS.Maintenance.Contracts)，沿用 `CRS.Maintenance` 命名空间。Common 仅为九个历史类型保留 [CLR 转发](Maintenance/TypeForwards.cs)。新增维护契约直接定义在独立项目，不再通过 Common 导出。随宿主、Runner 与插件一起验证新程序集，不能单独替换 Common。

保留静态方法只解决调用接口兼容。Runner 加载共享库时仍按字节校验指纹。独立插件必须使用 [New-WorkerPluginRelease.ps1](../../../tools/background/New-WorkerPluginRelease.ps1) 针对目标 Worker 的可信基线构建，禁止直接从另一整包移植插件。可用 `CRS.Tests.Background --plugin-package-compatibility <宿主包目录> <合并后包目录>` 在隔离数据目录验证插件启动和国家队概览查询。

## 时间处理已经归并

`BeijingClock`、`BeijingDateTimeOffsetConverter` 和 `BeijingTime` 的实现位于 [CRS.Timing](../CRS.Timing)，统一使用 `CRS.Timing` 命名空间。其他 CRS 项目可以通过 `CRS.Common` 项目引用直接使用：

```csharp
using CRS.Timing;

var now = BeijingClock.Read(TimeProvider.System);  // 同一UTC时间点，以 +08:00 显示
var reportDay = BeijingClock.Normalize(now).Date;
```

`BeijingClock`在创建及读入边界归一化时间点；`BeijingTime`只直接格式化已带正确偏移的值，缺少时区的来源原样保留。WPF的`BeijingTimestampConverter`仍在`CRS.Plugin.Wpf`，只适配绑定，不让`Common`依赖桌面框架。

旧`CRS.Time`工程与兼容转发层已退役，所有客户端和插件由当前源码重编译，包中只带实际实现的`CRS.Common.dll`。Worker Runner与插件可信包需要重新建立SHA256索引，不能混用不同提交的DLL。

### 合成验证

```powershell
dotnet run --project tests/Plugin/CRS.Tests.NationalTeamWatch -c Release -- --shared-read-admission
dotnet run --project tests/Plugin/CRS.Tests.NationalTeamWatch -c Release -- --common-time
```

生产环境打包依旧由 `tests/Publish-NationalTeamPackage.ps1` 的 dotnet publish 收集依赖，发行索引必须对新增DLL逐字节哈希。不能将 `CRS.Common.dll` 手工放进未核验的全局插件目录或通过默认上下文覆盖已加载的不同版本。此仓库更新不代表安装的Worker已升级。

## HTTP 读取

[CRS.Net.Http](../CRS.Net.Http) 负责有限长度的响应正文读取和 Retry-After 解析，只依赖 BCL。保留原命名空间及两个类型转发。来源配额、超时和策略由调用方管理。历史日期兼容入口仍留在 Common。

[CRS.Text](../CRS.Text) 承载 HtmlText 的纯 BCL 实现，保留 CRS.Common.Text 命名空间。历史二进制引用经 Common 转发。宿主、Runner 和独立插件共享同一实现。

[CRS.Timing](../CRS.Timing) 持有 BeijingClock、BeijingTime 和北京时间 JSON 转换器。[CRS.Serialization](../CRS.Serialization) 持有 JSON 文档分块与重组。二者只依赖 BCL，原命名空间不变，Common 保留 5 个类型的 CLR 转发。文件存储内部的 StrictJson 仍由 CRS.Storage.Files 管理。

兼容层限于 7 个类型转发文件和旧同花顺日期入口。新代码直接调用 BeijingClock。架构检查限制兼容层回流，发行二进制检查覆盖北京时间午夜前后及旧版毫秒转换。
