# 架构复核：过度设计与结构异常（2026-12-29）

基于 `main` 工作区 `2fd958af`，只读审查源码、项目文件、测试入口和文档，没有构建、运行服务或修改代码。行号以该基线为准。前端（WPF 界面）的审查与整改见文末[前端复核](#前端复核)，基于 `b8aee685` 和本机桌面日志。

## 总体判断

进程划分合理：桌面、Worker 服务、安装器和 AI 网关的生命周期确实不同，SQLCipher 加密和管道 ACL 也与个人税务数据相称。问题集中在三处：为尚未确定的平台和存储维护并行实现，单用户场景用不上的桌面热切换，以及 IPC 命令表在多处手工同步。

规模参考：`src` 约 86.7k 行 C#，`tests` 约 50k 行，[CRS.sln](../../CRS.sln) 含 100 个项目，平均每个项目不到 900 行。

## 问题清单

| 编号 | 级别 | 类别 | 问题 |
| --- | --- | --- | --- |
| A1 | 高 | 结构异常 | 管道命令名在多处手写，新增命令需同步 3 个以上文件 |
| A2 | 高 | 过度设计 | Linux Worker 与 PostgreSQL 两条并行栈持续占用维护和 CI |
| A3 | 中 | 结构异常 | 结构化指标经 1024 字符的 Checkpoint 传递，超长时成功被改判失败 |
| A4 | 中 | 结构异常 | 多层超时独立定义，依赖数值暗合 |
| A5 | 中 | 结构异常 | Linux 项目用 Compile 通配链接 Windows 源码 |
| A6 | 中 | 过度设计 | 桌面插件热切换约 1.1k 行，单用户收益很小 |
| A7 | 中 | 结构异常 | partial 类膨胀和超长单行代码 |
| A8 | 中 | 工程成本 | 测试为手写控制台分派，没有测试框架 |
| A9 | 中 | 工程成本 | 评审与整改文档分散、互不引用 |
| A10 | 低 | 结构异常 | 第一方代码背负二进制兼容重载 |
| A11 | 低 | 过度设计 | 单用户管道按 SID 限流 |

## A1 管道命令名多处手写（高）

- [Protocol.cs](../../src/Worker/CRS.Worker.Ipc/Protocol.cs) 第 92-105 行的 `WorkerProtocol` 只定义了 14 个命令常量。
- [BackgroundPipeServer.cs](../../src/Worker/CRS.Worker.Ipc/BackgroundPipeServer.cs) 第 21-22 行的 Reads/Writes 共 54 项，其中 40 项是裸字符串。同一文件还在第 106 行（连接期查询 6 项）、第 159 行（文档命令）、第 161 行（载荷上限）各自列出命令名。
- [BackgroundRuntime.cs](../../src/Worker/CRS.Worker.Service/Runtime/BackgroundRuntime.cs) 第 165-191 行按命令名分派，第 191 行的免审计清单 12 项必须与 Reads 保持一致。
- [LinuxWorkerControlPolicy.cs](../../src/Worker/CRS.Worker.Ipc.Linux/LinuxWorkerControlPolicy.cs) 第 13、30-47 行又维护一份变更和校验清单。
- 抽样 9 个命令，共有 68 处字面量，分布在 31 个文件里，包括 WPF、两个插件和 `CRS.AI.Query`。
- 权限语义不清：`ImportAnnualExchangeRateSnapshot`、`RefreshVpnNodes`、`OpenVpnRoute` 会改变状态，却放在 Reads 里，普通用户通道就能调用。可能是有意设计，需要确认并写明。

影响：漏改任一处会导致 `UnknownCommand`、审计缺失或 Linux 端拒绝请求，而且编译期发现不了。

建议：建一张命令描述表，每条记录包含名称、读写权限、是否连接期查询、是否审计、载荷上限和超时。服务端、运行时、Linux 策略和客户端都从表里读取，再加一项测试，断言运行时分派的命令都在表里。

**整改状态（2026-12-29，已实施，未部署）：**

- 新增 [WorkerCommands.cs](../../src/Worker/CRS.Worker.Ipc/WorkerCommands.cs)，登记 59 条命令的管理权限、路由、载荷与分页上限、处理期限、断开取消和 Linux 开放范围。Linux 管理端通过源码链接共用这张表。
- [BackgroundPipeServer.cs](../../src/Worker/CRS.Worker.Ipc/BackgroundPipeServer.cs) 删除 Reads/Writes 集合、连接期查询清单、文档命令特例、载荷上限和汇率超时特例，改为查表。
- [BackgroundRuntime.cs](../../src/Worker/CRS.Worker.Service/Runtime/BackgroundRuntime.cs) 的分派改为按路由 `switch`，免审计清单改为"已登记且不需要管理权限"，年度汇率的 5 个分支合并为 `HandleAnnualRatesAsync`。
- [LinuxWorkerControlPolicy.cs](../../src/Worker/CRS.Worker.Ipc.Linux/LinuxWorkerControlPolicy.cs) 的写入判断和开放范围改为查表，字段级校验保持不变。
- 普通用户通道权限保持原样。`ImportAnnualExchangeRateSnapshot` 按调用者 SID 授权，`RefreshVpnNodes`、`OpenVpnRoute` 由 VPN 处理方法按 `caller.CanManage` 授权，表中已写明原因。
- 新增 `CRS.Tests.Background --command-table`（默认回归也会运行），固定普通用户命令清单、断开取消清单和原有限额特例。Linux 策略检查新增开放清单和写入语义清单。
- 剩余：WPF、插件和 AI 客户端中的命令名字面量未改。它们只发送请求，拼错会在服务端返回 `UnknownCommand`，不影响权限判断，可以在后续按模块替换为常量。

## A2 Linux Worker 与 PostgreSQL 并行栈（高）

Linux：

- 源码 1,974 行（`src/Worker/*Linux*`），测试 1,774 行（[CRS.Tests.WorkerLinux](../../tests/CRS.Tests.WorkerLinux)），脚本 923 行（`tools/background/linux`）。
- 有 3 个专用 workflow，另外 [worker-release.yml](../../.github/workflows/worker-release.yml) 中有 34 处 Linux 相关内容。
- [Linux 迁移计划](DEBIAN_MIGRATION_PLAN.md)写明"生产发行版待定"。2026-12-10 以来全仓共 856 个提交，其中只有 12 个涉及 Linux 目录。

PostgreSQL：

- Worker 提供方 611 行，默认发行不装配，见 [CRS.Worker.Service.csproj](../../src/Worker/CRS.Worker.Service/CRS.Worker.Service.csproj) 第 10、16 行的 `EnablePostgreSql` 条件。
- 另有 `CRS.Storage.Native` 354 行、[CRS.Storage.Transfer](../../tools/background/CRS.Storage.Transfer) 759 行、Infrastructure 中约 708 行，以及 [CRS.Tests.PostgreSql](../../tests/CRS.Tests.PostgreSql)。
- [CRS.Infrastructure.csproj](../../src/Core/CRS.Infrastructure/CRS.Infrastructure.csproj) 第 20 行无条件引用 Npgsql，桌面正式包也因此带着这个依赖。

影响：每次改 Worker 运行时、IPC 或存储接口，都要同时照顾两个平台和两个提供方，A1 和 A5 中的漏改风险也主要来自这里。

建议：两者都冻结为可选构建，不进入默认 CI 和发行门槛，Npgsql 改为条件引用。若近期没有 Linux 部署计划，可移到独立分支维护。

**整改状态（2026-12-29，按方案 1 部分实施）：**

- 已完成：[linux-portable-checks.yml](../../.github/workflows/linux-portable-checks.yml) 和 [worker-linux-checks.yml](../../.github/workflows/worker-linux-checks.yml) 删除 `pull_request` 触发，只保留手动触发和被调用入口。`worker-release.yml` 勾选 `include_signed_linux` 时仍会调用 Linux 检查，签名候选工作流不受影响。仓库没有启用分支保护，删除 PR 触发不会阻塞合并。
- 未实施：Npgsql 条件引用。复核发现桌面已有用户可见的 PostgreSQL 功能，"设置 → 数据管理 → 数据库与备份"中可以选择本机 PostgreSQL 工作区，并能写入加密快照，见[设置与恢复](../guides/SETTINGS.md)。代码入口为 `WorkspaceConnections.cs` 和 `SettingsViewModel.Storage.cs`。把 Npgsql 改成条件引用会让正式桌面包失去这项功能，需要先决定是否下线，再改构建。

## A3 Checkpoint 承载结构化指标（中）

- [BackgroundRuntime.cs](../../src/Worker/CRS.Worker.Service/Runtime/BackgroundRuntime.cs) 第 445 行规定：`Checkpoint` 超过 1024 字符时，整轮结果改判为 `Failed`。也就是说，成功的采集会因为摘要太长被记成失败。
- 雪球插件 [CollectionMetrics.cs](../../src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/Feeds/CollectionMetrics.cs) 第 51-52 行把十余项耗时和计数拼成中文文本，再截断摘要来适配这个上限。如果指标串本身达到 1024 字符，`available - 1` 会变成负数，切片抛出异常。目前的指标长度远低于这个值，属于低概率边界问题。

影响：指标只能靠解析中文文本读取，UI 和诊断都无法可靠统计；上限规则还反过来约束了插件的输出格式。

建议：在 `BackgroundJobResult` 上增加结构化指标字段（键值或 JSON，单独设上限）。Worker 遇到超长 Checkpoint 时截断并标记，而不是改判失败。

**整改状态（2026-12-29，修复缺陷部分已实施，未部署）：**

- [Contracts.cs](../../src/Worker/CRS.Worker.Abstractions/Contracts.cs) 的 `BackgroundJobResult` 新增 `MaximumCheckpointLength`（1024）和 `TruncateCheckpoint`：保留开头，以"…（摘要已截断）"结尾，截断点落在代理对中间时退一位。[BackgroundRuntime.cs](../../src/Worker/CRS.Worker.Service/Runtime/BackgroundRuntime.cs) 遇到超长摘要改为截断，结果状态不变；未知状态仍改判为 `Failed`。
- [CollectionMetrics.cs](../../src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Jobs/Feeds/CollectionMetrics.cs) 在指标串达到上限时只截取指标，不再因切片长度为负抛异常。插件仍自行控制长度，因为已安装的旧版 Worker 依然会改判。
- 新增夹具 `LongCheckpointEntry` 返回 2,000 字符的成功摘要，`WorkerSchedulingChecks.LongCheckpoint` 通过真实 Quartz 运行时验证结果仍为 `Succeeded`、摘要被截断且带标记，并覆盖代理对和上限内原样保留。`XueqiuTimelineChecks` 增加摘要预算临界值用例。
- 未实施：结构化指标字段。它要改插件契约和桌面诊断展示，涉及插件与 Worker 的发版配对，收益是统计更可靠，不是修复缺陷，留待契约下次升级时一起做。

## A4 多层超时独立定义（中）

- 客户端总时限 32 秒，连接 3 秒，见 [BackgroundPipeClient.cs](../../src/Worker/CRS.Worker.Ipc/BackgroundPipeClient.cs) 第 26、38 行。
- 服务端读请求 5 秒、处理 20 秒（汇率刷新特例 24 秒）、回写 3 秒，见 [BackgroundPipeServer.cs](../../src/Worker/CRS.Worker.Ipc/BackgroundPipeServer.cs) 第 73、138、113 行。第 29 行限制构造参数不得超过 20 秒。
- 24+5+3 恰好等于 32，目前数值自洽，但没有任何代码表达这层依赖。
- 插件执行的 15 分钟（`BackgroundRuntime.cs` 第 400 行）是任务时限，不在请求链上，与上述数值不冲突。

建议：用同一组常量派生这些值，或把每个命令的处理时限放进 A1 的命令描述表，客户端时限由服务端时限加固定余量算出。

**整改状态（2026-12-29，已实施，未部署）：** [BackgroundPipeServer.cs](../../src/Worker/CRS.Worker.Ipc/BackgroundPipeServer.cs) 定义读请求 5 秒、回写 3 秒两个常量，单条命令最长处理期限 24 秒放在 [WorkerCommands.cs](../../src/Worker/CRS.Worker.Ipc/WorkerCommands.cs)（Linux 也链接这个文件），汇率刷新直接引用它。`ClientDeadline` 由三段相加得出，[BackgroundPipeClient.cs](../../src/Worker/CRS.Worker.Ipc/BackgroundPipeClient.cs) 改用它，数值仍为 32 秒，与已安装的 Worker 一致。`--command-table` 检查断言客户端期限为 32 秒，且所有命令的期限都不超过处理段上限。

## A5 Linux 项目通配链接 Windows 源码（中）

- [CRS.Worker.Service.Linux.csproj](../../src/Worker/CRS.Worker.Service.Linux/CRS.Worker.Service.Linux.csproj) 第 24-32 行用 `<Compile Include="../CRS.Worker.Service/Runtime/**/*.cs;...">` 引入 Windows Worker 的运行时、持久化、恢复和通知源码。
- [CRS.Worker.Ipc.Linux.csproj](../../src/Worker/CRS.Worker.Ipc.Linux/CRS.Worker.Ipc.Linux.csproj) 第 6-10 行链接 `Protocol.cs` 等文件。
- `BackgroundRuntime` 的 14 个 partial 文件因此跨两个程序集编译。

影响：共享边界由文件通配决定而不是由项目引用决定。在 Windows 侧新增的文件会悄悄进入或漏出 Linux 构建，这也是 A1 中 Linux 清单容易被漏改的原因之一。

建议：如果保留 Linux（见 A2），把共享运行时抽成显式类库项目，两个宿主各自引用；否则随 A2 一起冻结。

## A6 桌面插件热切换（中）

- 相关代码约 1.1k 行：[PluginRuntime.HotSwap.cs](../../src/PluginHost/CRS.PluginHost/PluginRuntime.HotSwap.cs) 266 行、[DesktopPluginUpdateStore.cs](../../src/PluginHost/CRS.PluginHost/DesktopPluginUpdateStore.cs) 513 行、[MainWindow.DesktopPluginUpdate.cs](../../src/Desktop/CRS.Desktop.Wpf/Views/MainWindow.DesktopPluginUpdate.cs) 274 行、[PluginHotSwapPolicy.cs](../../src/PluginHost/CRS.PluginHost/PluginHotSwapPolicy.cs) 46 行。
- 每个进程最多切换 2 次（`PluginRuntime.HotSwap.cs` 第 20 行），超过后提示重启。
- 可热切换的条件是只声明 `["navigation"]` 能力。两个第一方插件的 `plugin.json` 都只声明 navigation。

影响：单用户重启 WPF 只需几秒，而热切换带来程序集卸载、旧代次残留和测试矩阵翻倍。

建议：改为"下载并校验，下次启动生效"，删除 side-by-side 加载上下文和次数上限。

## A7 partial 类膨胀与超长单行（中）

- 各类的 partial 文件数：`MarketRepository` 29 个，`NationalTeamBackgroundSession` 23 个，`WatchStore` 19 个，`WorkerEtfWorkspace` 18 个，`BackgroundRuntime` 14 个（合计 1,550 行）。
- `src` 中超过 250 字符的行约 490 行，例如 `BackgroundPipeServer.cs` 第 21、162 行，`BackgroundRuntime.cs` 第 185 行。

影响：partial 拆分只是按文件切开，状态和锁仍由同一个类共享，掩盖了职责过多的问题。超长行让评审和合并冲突的处理都更困难。

建议：新代码停止追加 partial。下次改动到这些类时，按职责拆成独立协作类，例如把 `BackgroundRuntime` 中的数据清理、邮件、VPN 和金融数据处理各自抽成处理器，由 A1 的命令表分派。超长行交给格式化工具统一处理。

## A8 测试为手写控制台分派（中）

- 15 个 `tests/**/Program.cs` 中共有 407 个 `args is [...]` 分支，例如 [CRS.Tests.Background](../../tests/CRS.Tests.Background/Program.cs) 有 84 个，[CRS.Tests.NationalTeamWatch](../../tests/Plugin/CRS.Tests.NationalTeamWatch/Program.cs) 有 113 个。
- 没有任何测试项目引用 xUnit、NUnit 或 MSTest。workflow 中共有 415 处 `--flag` 形式的入口引用。

影响：没有用例发现、过滤、并行执行和 IDE 集成，每新增一组检查都要同时改 Program.cs 和 workflow。

建议：新增的纯逻辑检查改用 xUnit；需要 SCM、真实管道或子进程的场景继续保留控制台入口，现有入口逐步收缩。

## A9 评审与整改文档分散（中）

- `docs` 下有 152 份 Markdown，共约 15.6k 行。评审、反方审查和整改类文档有 12 份，分布在 `docs/architecture`、`docs/validation`、`docs/archive` 三个目录。
- [架构整改计划](ARCHITECTURE_REMEDIATION_PLAN.md)自称"唯一当前权威整改计划"，但最新的 [2026-12-26 整体架构复核](ARCHITECTURE_REVIEW_20261226.md)一次也没有引用它。
- [国家队并发安装记录](../validation/NATIONAL_TEAM_CONCURRENCY_INSTALLED_20261023.md)第 7 行仍以已删除的 `Upgrade-Service.ps1` 作为入口，属于历史记录，但没有标注。
- 最近 212 条提交信息都是"开发过程中提交"，而文档大量以提交基线作为证据，追溯成本高。

建议：评审结论统一汇入整改计划，作为唯一活文档，单次评审放入归档目录。validation 下的历史记录统一加"历史记录"标头。提交信息至少写明模块和意图。

## A10 第一方代码的二进制兼容重载（低）

- [Protocol.cs](../../src/Worker/CRS.Worker.Ipc/Protocol.cs) 第 57-66 行中，`BackgroundResponse` 保留了 3 个构造函数；`BackgroundHealth` 保留了兼容构造和自定义 `Deconstruct`。
- `BackgroundPipeServer.cs` 第 12 行保留二参数构造函数，另有 [Verify-WorkerBinaryCompatibility.ps1](../../tests/Verify-WorkerBinaryCompatibility.ps1) 专门检查。

原因是插件与 Worker 分开发版，导致第一方代码之间也要互相兼容。建议在发行时约定插件与 Worker 的最低配对版本，到下一次协议大版本升级时清理这些重载。

## A11 单用户管道限流（低）

`BackgroundPipeServer.cs` 第 166-189 行实现了按 SID 计数的限流：10 秒内最多 64 次，最多 256 个桶。对单用户意义不大，但代码很短且已有测试覆盖，建议保留，不再扩展。

## 值得保留的复杂度

- SQLCipher 与按用途派生密钥的 AES-GCM（见[数据库提供方边界](DATABASE_PORTABILITY.md)），保护的是个人税务与交易数据。
- 三通道管道 ACL、Windows 令牌模拟和 AI 网关专用虚拟账户（`BackgroundPipeServer.cs` 第 76-94、190-216 行）。服务以高权限运行，AI 工具又能读取数据，这层隔离是必要的。
- 持久命令幂等和 `CommandOutcomeUnknown`（`BackgroundPipeServer.cs` 第 145 行），保证重启后能回查结果，对无人值守采集有实际价值。

## 已排除的疑点

雪球插件把作者存为 JSON 正文，并用 `json_extract(body,'$.priority' / '$.active' / '$.archived')` 过滤，相关查询在 `WatchStore.*.cs` 中共 18 处。在 1,200 到 2,100 位作者的规模下，全表扫描只需毫秒级，不是采集变慢的原因。只有在需要按这些字段排序分页、并且实测出现瓶颈时，才值得改为生成列加索引。

## 建议优先级

1. A1：建立统一的命令描述表并配一致性测试。改动小，能直接消除漏改类缺陷。
2. A3：Checkpoint 超长时改为截断而不是改判失败，指标改走结构化字段。
3. A2、A5：Linux 与 PostgreSQL 移出默认 CI 和发行路径，Npgsql 改为条件引用。
4. A6：以"下次启动生效"替代热切换。
5. A8、A9：新增的纯逻辑测试引入 xUnit，评审和整改文档合并为一份活文档。

## 前端复核

基于 `b8aee685`，审查 `src/Desktop/CRS.Desktop.Wpf`（约 13.9k 行 C#、3.8k 行 XAML）、雪球桌面插件（约 5.2k 行界面代码）和国家队桌面插件。慢在哪里用本机桌面日志 `%LOCALAPPDATA%\CRS\logs\crs.log`（2026-12-18 至 12-29，共 1,028 条插件接口记录）实测，没有凭代码推测。

### 实测结论

| 现象 | 日志证据 | 原因 |
| --- | --- | --- |
| 切换标的时提及列表要等 4.6 到 6.6 秒 | 16:26:58、16:27:08、16:27:18 三次 `mentions` 分别重试 26、20、18 次，每次约 250 毫秒 | 列表滚动时逐行预读正文（`post-body-info` 加 `post-body-read`，本机日志共 856 次），和用户操作抢同一个 Worker 名额。Worker 对私有资料只允许一个在途、不排队（`BackgroundRuntime.Queries.cs` 第 57-60 行，`routing is null` 时为 `new(1, 0, ...)`），插件内部还有一把 `SemaphoreSlim(1)`（`XueqiuBackgroundEntry.cs` 第 60 行）。前台请求被拒绝后只能每 250 毫秒重试。高峰时每 10 秒约 65 次请求，也接近管道每 10 秒 64 次的身份限流 |
| "最近消息"操作 56 秒、134 秒，"标的跟踪"49.7 秒 | 这些时段的接口请求都在 10 到 250 毫秒内返回，中间只有 `browser-cookie` 或设置窗口的请求 | 计时把模态窗口算进去了：原帖浏览器（`PostBrowser.Open` 调 `ShowDialog`）和雪球设置窗口在 `RunAsync`/`withFeedback` 内打开，用户停留多久，操作就记多久。实际加载并不慢，但慢操作日志因此失真 |
| 打开页面时作者名单重复读取 | `author-directory` 每页 50 位，1,200 位作者每次 24 次往返。标的页、最近消息、设置窗口的作者管理各读一遍完整名单 | 三处各自读取，只有最近消息有 1 分钟缓存 |
| 12 条"操作=未识别" | 16:20:35 采集日志导出调用 `GetHealth`、`GetHistory` | 诊断白名单（`DesktopDiagnostics.Plugins.cs`）漏了这两个命令名 |

不是瓶颈的部分：作者表格（`AuthorEditor.cs`）分页且启用行虚拟化，帖子列表（`PostList.xaml`）启用回收虚拟化；单次 `author-directory` 5 到 150 毫秒；插件包校验（每个约 1.4 秒）已在 `Task.Run` 中执行，不阻塞界面线程；主壳页面已缓存，状态栏 3 秒轮询有防重入，且随窗口关闭或锁定停止。

### 其他发现（未修改）

- **F4 雪球插件没有 ViewModel（中）。** 约 5.2k 行界面代码直接在代码里构建控件、发请求、改界面状态（`WatchPage.xaml.cs` 552 行、`AuthorEditor.cs` 443 行、`LeadPanel.cs` 352 行）。桌面主程序有 6k 行 ViewModel，国家队插件有 1.8k 行，只有雪球插件没有。后果是这些逻辑只能靠真实 Worker 的界面验收覆盖。建议新增功能时先抽 ViewModel，从 `WatchPage` 的标的筛选和分页开始，不做一次性重写。
- **F5 `async void` 共 90 处（低）。** 分布在 30 个文件，多数是事件处理器，调用的异步方法大多自带异常处理（例如 `WithStatusAsync`、`RunAsync`），而且 `App.xaml.cs` 第 36-38 行注册了全局异常记录。抽查没有发现会导致闪退的未捕获路径，保持现状，新代码继续沿用"事件处理器只转调带异常处理的 Task 方法"的写法。
- **F6 多个页面各自用 `DispatcherTimer` 轮询（低）。** 任务中心 3 秒、插件管理 5 秒、执行日志 3 秒、Worker 状态 30 秒、国家队 1 分钟、线索覆盖 60 秒，加上状态栏 3 秒。各页面都在 `Unloaded` 时停止，同一时刻实际运行的不多，暂不需要合并。

### 整改状态（2026-12-29，已实施，未部署）

- **F1 预读让路。** 新增 [BackgroundReadPacer.cs](../../src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/BackgroundReadPacer.cs)。用户操作的请求（`AskAsync`、任务命令）发送前登记为前台；有在途预读时最多等 1 秒，然后照常发送并沿用原有繁忙重试。滚动时的正文预读改走 `AskInBackgroundAsync`：前台请求在途时等待，并限制为每 10 秒最多 40 次，给前台留出管道额度。手动展开全文仍按前台处理，不排在预读队列后面。Worker 的准入和限流规则没有改。
- **F2 计时排除模态窗口。** 打开原帖时，只在反馈范围内校验链接，浏览器在范围外打开（`PostList.xaml.cs`）。雪球设置拆成"读取偏好""打开窗口""应用改动"三段，只有第一段和第三段计时（`WatchPage.xaml.cs`）。
- **F3 作者名单共享缓存。** `WorkerWatchClient.ReadAuthorsAsync` 在 30 秒内复用上次读取的完整名单，保存作者（包括结果未知的保存）后立即失效；读取期间发生保存时不缓存旧结果。标的页首次打开、最近消息、设置窗口作者管理改为共用这份缓存。刷新按钮、设置窗口关闭后的作者刷新、作者管理页自身的刷新都强制重读。
- **诊断白名单**补上 `GetHealth`、`GetHistory`。
- 验证：雪球桌面插件和 `CRS.Tests.Wpf` Release 构建通过；新增 `CRS.Tests.Wpf --xueqiu-read-pacer` 13 项通过，覆盖额度窗口、前台让路、1 秒等待上限和取消；原有 `--xueqiu-author-list-checks`、`--author-picker-checks` 通过。真实 Worker 下的页面验收（`--plugin-log-live`）需要先发布插件包，尚未执行，所以实际提速幅度还要在部署后用同一份日志复核：预期 `mentions` 的重试次数接近 0，"最近消息""标的跟踪"的慢操作不再出现几十秒的记录。
