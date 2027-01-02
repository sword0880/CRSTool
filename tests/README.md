> **本地验收产物说明：** 文中 `artifacts/` 下的验收 JSON、真实样本和报告属于本机/受控验收工作区，不纳入 Git 仓库；此处仅记录路径和证据类型，不能通过 GitHub 页面直接访问。缺少本地原件时，不得仅凭测试说明认定验收通过。

Visual Studio 的 `tests → Plugin` 对应 `tests/Plugin`，包含插件宿主和业务插件专项测试。`Plugin/Fixtures` 存放可编译的 Worker 测试插件，共享样本仍从 `tests/fixtures` 读取。

## 雪球后台跨版本验收

仅使用受信构建目录。先按[发行验收记录](../docs/validation/RELEASE_ACCEPTANCE.md#雪球后台升级与恢复候选)核对三个包，分别为已发布 Worker、包含查名路由的新 Worker 和基于该新宿主合并雪球增量后的完整目录。三个摘要均为各自 release.json 的独立可信 SHA-256，不能用现场文件自算值替代。测试从仓库根目录执行。

```powershell
dotnet run --project tests/CRS.Tests.Installer -c Release -- --xueqiu-upgrade $old $oldHash $hostPackage $hostHash $merged $mergedHash
if ($LASTEXITCODE) { throw '安装器事务失败，停止进程验收。' }
dotnet run --project tests/CRS.Tests.Background -c Release -- --xueqiu-restart-upgrade $old $hostPackage $merged
if ($LASTEXITCODE) { throw '跨版本重启验收失败。' }
foreach ($package in $hostPackage, $merged) {
    dotnet run --project tests/CRS.Tests.Background -c Release --no-build -- --xueqiu-private-data $package
    if ($LASTEXITCODE) { throw '雪球私有管道验收失败。' }
}
dotnet run --project tests/CRS.Tests.Background -c Release --no-build -- --cold-recovery-package $merged
if ($LASTEXITCODE) { throw '冷备验收失败。' }
```

安装器测试用模拟服务平台、真实目录切换和事务日志。重启测试用同一个新建的临时数据目录和不同的私有管道，依次启动旧宿主、新宿主、增量合并包，再重启一次合并包。每次结束只终止本试验启动的控制台进程树。仅写合成作者与暂停计划，不传入已安装服务目录、真实密钥、Cookie 或账户。独立的私有管道测试每次都使用全新目录，以便检查未配置线路时的拒绝行为。

### 在隔离 Windows 上复验真实 SCM

选用包含本次改动的受信分支，记录运行的完整提交号。以下工作流只读仓库，候选包作为临时工件保留一天。不要在已有 CRS 资料的机器上运行故障脚本。

```powershell
gh workflow run worker-upgrade-recovery-checks.yml --ref $branch -f pinned_scm=true
```

1. 核对 `scm-candidate` 只构建一次。两个 Windows 任务在解压前校验同一输入包的 SHA-256，日志中的 `SCM candidate` 清单摘要必须一致。
2. 在升级组核对已发布 2.0.20 归档摘要、停服改名后强退、恢复旧代、升级提交、拒绝降级及加密记录回读。全新组核对程序、清单、服务注册损坏和组合缺失修复。缺可信历史时必须拒绝组合修复。
3. 两组均须在卸载前写入合成记录。核对卸载后程序和两个服务均已移除，数据库仍在、密钥摘要不变。同清单重装后检查服务 SID 权限、健康探针、代理运行状态并回读记录。
4. 两组均须通过持续占锁拒绝、释放后预检、雪球增量提交、错误插件恢复拒绝和正确身份恢复。分别保留 `PASS SCM Worker` 中的清单摘要，核对其来源宿主。升级组最后再回读旧版写入的记录。

该模式只覆盖从 2.0.20 起的候选范围。默认历史版本矩阵、正式签名和跨机恢复需另验。

## 文档与数据库回归

- 原生仓储使用 `dotnet run --project tests/CRS.Tests.PostgreSql -c Release -- native`。只在本机专用 PostgreSQL 17 测试实例运行，地址为 `127.0.0.1:56339`，角色为 `crstest`，需允许建库并使用 SCRAM。临时口令由当前进程环境变量 `CRS_TEST_PG_PASSWORD` 提供，不写入脚本或参数。测试新建随机数据库和临时目录，使用合成 IBKR 样本，并对照 SQLite 结果。整库副本只验证同实例复制，未验证跨实例灾备。

- 从仓库根目录运行 `./tests/Verify-Markdown.ps1`，增加 `-Inventory` 可查看各文件入链、出链数。只校验本地路径和 Markdown 锚点，外部链接不联网。
- `dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --workspace` 使用合成 SQLCipher 保险库。Windows 上在[隔离 PostgreSQL 实例](../src/Worker/CRS.Worker.Storage.PostgreSql/README.md)准备好后，追加 `postgres` 运行桌面双库、插件偏好、私有记录与加密快照恢复。测试创建随机命名的新库，完成后随隔离实例回收。请勿指向共用或正式实例。

## UI-ARCH 统一视觉回归（Windows）

联网采集并行：`CRS.Tests.NationalTeamWatch --market-sync-diagnostics`包含按日期/市场的有界下载、慢来源隔离、逐日及区间计数、取消、生产任务故障和连续游标检查；`CRS.Tests.Infrastructure --performance-market-concurrency`验证指数/汇率并行、同币种不多发请求、全实例最多4个在途HTTP、正文额度及失败取消。两项使用合成网络及隔离资料，不访问官网或已安装服务。实现见[ETF与成交](../docs/implementation/NATIONAL_TEAM_ETF.md)及[投资绩效](../docs/implementation/PERFORMANCE_ANALYTICS.md)。

直接持股固定原文补齐：`CRS.Tests.NationalTeamWatch --equity-reviewed-checks <18份研究原文根目录>`在独立测试库验证A/H股隔离、未知比例、转增、未列示、事务回滚、幂等和重启回读；`--equity-reviewed-import-live <固定工作区目录>`是明确写入已安装Worker的审核登记工具，必须先完成原文逐页核对及保全维护，逐份保存稳定ID、宿主回执及业务回执，延期不算成功。同目录重试保留原ID。来源精确清单、范围与证据见[直接持股补齐](../docs/implementation/NATIONAL_TEAM_EQUITY.md#national-team-equity-reviewed-subsets)。

国家队双库迁移：`CRS.Tests.NationalTeamWatch --national-team-migration <新隔离目录>`验证双库保全、认证日志、八处中断恢复、WAL强杀和自增高水位；默认国家队回归及CI也包含此检查。`Prepare-WorkerUpgradeFixture.ps1 -Destination <新目录>`创建不可发行的合成Worker夹具，`CRS.Tests.Background --upgrade-only <夹具目录>`验证升级启动；`--storage-migration-host <夹具目录> <新目录>`验证独立维护Runner、密钥绑定、超时回收及同代次恢复。

Desktop 机器级安装恢复专项：在 Windows 运行 `dotnet run --project tests/CRS.Tests.DesktopInstaller -c Release`。链接正式安装事务代码，在隔离目录使用真实 Windows 快捷方式，覆盖八个中断点、两次恢复中断、载荷篡改、缺失回执、并发锁与日志故障；不安装到真实 Program Files 或执行物理断电。

在管理员 PowerShell 7.4+ 会话先构建 Release 桌面项目和安装器测试项目，再执行 `./tests/Test-DesktopRollback.ps1 -OutputDirectory artifacts/desktop-rollback`，每次使用新输出目录。脚本单独编译三个 WPF 测试版本，在临时受保护目录中安装，并在第二版和第三版首次渲染前注入异常退出。检查原版本认证窗口、事务绑定、快捷方式回退、切换前后中断重试、篡改拒绝和保留预览。演练以测试进程接管提权边界，使用隔离开始菜单。该演练不覆盖用户解锁、正式系统快捷方式或实际 UAC 提示。演练包禁止发布。

安装目录只读审计：`CRS.Installer.Cli directory-audit <worker-program-root> <worker-data-directory> <desktop-install-root>` 盘点 Program Files 下 `Maintenance/Background/<GUID>` 与 `Maintenance/Desktop/<GUID>` 的事务目录，关联 Worker `upgrade.json` 和 Desktop `desktop-installation.json`，输出各事务目录的文件数、字节数、直接子项和保留分类。`UnknownKeep`、`UnresolvedKeep`、清单损坏、访问失败及重解析点一律不得清理；`Committed`/`RolledBack` 只标记为 `TerminalNeedsRetentionReview`，不自动等于可删除。命令只读，不执行移动、删除或恢复。测试入口：`CRS.Tests.Installer --directory-audit-checks`，覆盖只读审计、整目录隔离和中断续作。默认 Installer 回归也运行该检查。

安装诊断：`CRS.Tests.Installer` 的 `TestUnifiedInstallationDiagnosticsAsync` 使用隔离 Worker/Desktop 事务日志，验证多产品事务聚合、未决状态识别、Worker 可用恢复动作和错误日志筛选；Windows 只读入口为 `CRS.Installer.Windows.exe diagnostics`，跨平台入口为 `CRS.Installer.Cli diagnostics <worker-data> <desktop-root>`。该诊断不执行恢复，也不替代各产品事务协调器。回归覆盖 NeedsManualRepair 的分阶段恢复动作、未知插件身份只读、长日志/截断行有界读取以及无效事务摘要拒绝。

维护事务：`tests/Test-WorkerUpgradeTransactions.ps1`仅使用唯一临时目录和合成包，不创建或控制Windows服务。149项覆盖中断、快照损坏、禁止有新事实后回退，以及升级/恢复启动等待参数越界时无停机副作用。正式维护由`CRS.Installer.Windows.exe upgrade/recover`执行；旧 PowerShell 事务模块仅用于历史兼容测试，不再作为管理员操作入口。Windows CI 还通过 `worker-upgrade-recovery-checks.yml` 对 C# 安装器的 fresh/upgrade 矩阵和恢复事务进行验收；工作流通过不替代真实生产主机的断电、磁盘满及跨机恢复验收。

完整迁移发行须显式使用`Publish-BackgroundService.ps1 -OutputDirectory <新目录> -MigrateNationalTeamStorage`。`CRS.Tests.WorkerEtf --storage-migration-pipe <完整迁移候选> <新目录>`使用未经修改的候选、生产国家队入口及真实客户端回读合成资料。管理员运行`Test-NationalTeamScmStorageMigration.ps1 -PackageDirectory <完整迁移候选>`仅创建并最终移除唯一命名的LocalService测试服务，验证真实身份、迁移后中断与禁止旧库覆盖；工作区隔离现场保留，不操作正式服务。新CI工作流登记了这些入口，远端执行不能凭配置修改宣称通过。源码、隔离LocalService与正式数据证据分别见[迁移边界](../docs/implementation/NATIONAL_TEAM_ARCHITECTURE.md#national-team-storage-migration)。

具名ETF历史：`CRS.Tests.NationalTeamWatch --named-etf-history <隔离目录>`；`CRS.Tests.WorkerEtf --named-etf-history-pipe <完整候选> <不存在目录>`。2026-11-04独立机构ETF持仓页面及其专用预览/界面专项已[移除](../docs/implementation/NATIONAL_TEAM_EVIDENCE.md#national-team-etf-holdings-removal)，后台规则与管道验证保留。同账户报告期差额、最新期冲突/原件损坏、主体分类及未知缺口见[实现与限制](../docs/implementation/NATIONAL_TEAM_EVIDENCE.md#national-team-named-etf-history)。

具名持仓公布日期：上述历史专项同时检查日期/准确时刻精度、真实首见、坏字段关闭最新基准、旧载荷字节及指纹不变。`CRS.Tests.WorkerEtf --etf-holding-publication-pipe <完整候选> <不存在目录>`验证实际客户端、管理员管道、监督Runner和普通SQLite：日期记录显式传输`PublishedAt:null`，版本协商后使用新审核操作，旧操作拒绝日期载荷。全部金融事实为隔离合成；既有资料质量事件保留，不新增金融事件、重复排队或实际投递。最终日期编辑器/候选/持仓表共9张截图覆盖640/1040/1280 DIP，控件渲染不能替代真实桌面点击验收。

联合观察：`CRS.Tests.NationalTeamWatch --joint-exit-study <隔离目录>`；`CRS.Tests.WorkerEtf --joint-exit-pipe <完整候选> <不存在目录>`；`CRS.Tests.PluginRecovery --joint-exit-visual-preview <专项输出> <截图目录>`。候选分支为合成归一输入，跨进程为实际Runner中的缺失资料场景，不关闭真实金融模型门槛，见[联合观察](../docs/implementation/NATIONAL_TEAM_MARKET_RESEARCH.md#national-team-joint-exit-study)。

广度工作流：`CRS.Tests.Background --staged-documents <新目录>`核对共用暂存；`CRS.Tests.NationalTeamWatch --breadth-workflow <新目录>`核对待核验登记、状态历史及页面；`CRS.Tests.WorkerEtf --breadth-pipe <完整候选> <不存在目录>`核对实际管理员管道、监督Runner和双回执；`CRS.Tests.PluginRecovery --breadth-visual-preview <专项输出> <截图目录>`渲染合成档案。正式来源与模型验收边界见[广度工作流](../docs/implementation/NATIONAL_TEAM_MARKET_RESEARCH.md#national-team-breadth-workflow)。

文件入口反向边界：`CRS.Tests.Background --document-ingress-boundaries <新目录>`验证服务端普通身份拒绝、实际公共通道禁止写入、仅文件块放宽至32KB和独立限流。传输分派Spy只证明协议与权限，完整金融登记仍以前述`--breadth-pipe`的Service/Runner/业务回执为证。

周期接入：`CRS.Tests.NationalTeamWatch --market-cycle-study <新目录>`覆盖只读仓储实际评估、两市成交、广度原件、知识截止、幂等与日历核对。`CRS.Tests.PluginRecovery --market-cycle-visual-preview <专项输出> <截图目录>`渲染12张合成页面。周期真实客户端跨监督进程验收纳入`--activity-knowledge-pipe`；不代表正式完整行情或模型有效性。见[周期查询接入](../docs/implementation/NATIONAL_TEAM_MARKET_RESEARCH.md#national-team-market-cycle-study)。

成交知识：`CRS.Tests.NationalTeamWatch --activity-knowledge <新目录>`验证首次系统可知、审核历史、迁移不倒填、事件完整性、回滚及界面竞态，纳入默认回归。`CRS.Tests.WorkerEtf --activity-knowledge-pipe <候选包> <不存在目录>`核对真实客户端、Runner、持久回执和历史指纹。`CRS.Tests.PluginRecovery --activity-knowledge-visual-preview <专项snapshot.json> <输出目录>`仅以合成资料渲染实际控件。范围及周期输入剩余门槛见[成交知识时间链](../docs/implementation/NATIONAL_TEAM_MARKET_RESEARCH.md#national-team-market-activity-knowledge)。

直接持股方向：`CRS.Tests.NationalTeamWatch --equity-direction <新目录>`验证同报告期、市值权重分母、分类核验、原件损坏和界面竞态；纳入默认回归。`CRS.Tests.WorkerEtf --equity-direction-pipe <新候选Worker包> <不存在目录>`验证实际客户端/Runner/持久回执，全部金融事实为合成夹具。`CRS.Tests.PluginRecovery --equity-direction-visual-preview <专项snapshot.json> <截图目录>`仅回放真实只读控件。边界及剩余门槛见[实施记录](../docs/implementation/NATIONAL_TEAM_EQUITY.md#national-team-equity-direction)。

ETF官方报告目录：`CRS.Tests.NationalTeamWatch --etf-report-index`默认回放仓库内两所响应及收据，校验完整分页、来源、事务和原件即时损坏。`CRS.Tests.WorkerEtf --etf-report-pipe <候选Worker包> <目录响应夹具> <已保存PDF目录> <不存在的隔离目录>`验证客户端排队、Runner、持久回执、明确原件登记和待审候选；不会联网或安装服务。独立机构ETF持仓页面及报告目录专用预览已移除。范围见[实现说明](../docs/implementation/NATIONAL_TEAM_EVIDENCE.md#national-team-etf-report-index)。

标题栏原生命中：`CRS.Tests.Wpf --plugin-header-native <截图目录>` 保留真实FluentWindow与TitleBar钩子，直接核对菜单中心`WM_NCHITTEST=HTCLIENT`、剩余区域`HTCAPTION`，再检查菜单展开选择、宽度和离开插件的清理；仅有按钮Invoke或普通Window截图不能替代这个检查。修复记录见[紧凑顶栏](../docs/implementation/DESKTOP_UI.md#national-team-compact-header)。

原生菜单焦点：`CRS.Tests.Wpf --plugin-menu-focus <截图目录>`要求窗口确实取得系统前台焦点，验证首次展开、分类往返、向下键、Esc和快速切换；前台不可用返回2并标记`Unavailable`。常规`--plugin-header-native`在没有前台时仍可检查命中与展开，但不会将未验证的键盘焦点算作通过。`--plugin-header-focus-preview <目录>`提供五分钟合成窗口供现场观察，不执行断言；这些入口均不启动正式服务或个人库，程序化调用不能代替真实鼠标输入回放。

设置内数据库与备份使用 `CRS.Tests.Wpf --database-backup-model` 和 `--database-backup-ui <截图目录>` 检查恢复授权、取消、凭证清理和多尺寸布局。安装测试组件后可运行 `--database-sandbox-ui <截图目录>` 验证三个仓储与隔离实例的完整交互。见[实现记录](../docs/implementation/DATABASE_BACKUP_MANAGEMENT.md)。

运行资料清理：`CRS.Tests.Background --data-cleanup` 在合成临时目录验证旧日志、默认当前及一份历史副本保留和显式保留两份、维护冲突、链接、文件变化、扫描及校验进度、重启未知计数、残留继续清理，并经真实Windows管道确认管理员控制、进度字段和后台健康。`CRS.Tests.Background --automatic-cleanup` 验证每日自动调度、持久化计划、限速取消、手动优先、维护冲突及坏状态保护；只使用隔离合成资料。`CRS.Tests.Wpf --data-cleanup-model` 验证预览、范围失效、实时进度、扫描续查和未知结果查询；`--data-cleanup-gateway` 以合成通信和真实一秒轮询实际等待超过185秒，验证三分钟后继续跟踪、只提交一次扫描及取消跟踪不取消后台操作；`--data-cleanup-progress-ui <截图目录>` 渲染仅使用合成资料的扫描、校验和确定清理进度，检查每秒用时及完成后收起；`--settings-cleanup-ui <截图目录> <只读预览JSON>` 渲染禁止删除的真实设置窗口。`CRS.Tests.Background --data-cleanup-audit <后台目录>` 是只读审计，不创建目录、不写预览或删除文件。范围和发布边界见[实现记录](../docs/implementation/RUNTIME_DATA_CLEANUP.md)。

ETF披露统一核验：`CRS.Tests.NationalTeamWatch --etf-document-boundaries`检查原件来源/Q15/首见、既有确认失效、历史回算和领取闸门、普通SQLite只读/迁移缺损及跨128引用去重；`--exit-alerts`另含解除通知的当前冻结窗口和通知原子回滚；`--etf-holder-candidates`含同值刷新状态反例，`--exit-alert-ui`核对真实核验列。范围见[原件一致性记录](../docs/implementation/NATIONAL_TEAM_EVIDENCE.md#national-team-etf-document-integrity)。

ETF持有人候选：`CRS.Tests.NationalTeamWatch --etf-holder-candidates`检查未知模板、原件/取消/页参数和界面草稿竞态；已纳入默认回归与CI。`--etf-holder-golden <原件目录>`逐行比对510300两份官方年报及独立页面摘录，再经真实后台只读分页回查，使用普通SQLite隔离库；不批准具名持仓、不访问正式Worker。通用PDF读取迁至`CRS.Documents`，富途收入回归独立验证。范围及来源见[候选接线](../docs/implementation/NATIONAL_TEAM_EVIDENCE.md#national-team-etf-holder-candidates)。

`CRS.Tests.WorkerEtf --etf-holder-pipe <完整候选包> <原件目录> <新输出目录>`在隔离服务目录回放相同公开原件，经持久命令、监督Runner及真实管道核验候选；测试夹具禁用自动计划并拒绝未列来源，既不安装服务也不联网。`--etf-holder-efund-pipe <完整候选包> <159915原件目录> <新输出目录>`复用同一验收流程，覆盖2024/2025年报与2026中期的未披露具名表状态。`CRS.Tests.NationalTeamWatch --etf-holder-golden <159915原件目录>`按已保存页面摘录逐行核对两张11行表、跨页表头、百分号、原件边界及后台分块；目录需包含三份PDF、下载收据及`159915-holder-table-expected.json`。原件保留在本地artifacts，默认回归/CI仅覆盖目录响应、公共文字坐标及客户端合同反例，不宣称运行了这些真实PDF金样。`CRS.Tests.PluginRecovery --holder-visual-preview <截图目录>`仅渲染640/1040/1280 DIP合成候选，不访问后台。

159919新增：`--etf-holder-golden <159919原件目录>`要求`159919-2024.pdf`和`159919-2025.pdf`，以[独立页面摘录](fixtures/national-team/etf-holders-159919-20261029.json)逐行核对22条，覆盖2024第62至63物理页的账户名称续行、2025第66至67页的完整续表、仅日期精度及错误证券/路径/哈希/提前首见/取消反例。`CRS.Tests.WorkerEtf --etf-holder-harvest-pipe <完整候选包> <159919原件目录> <新输出目录>`经隔离宿主、持久命令、Runner和真实客户端回放两份原件，核对跨页证据与命令重放，不批准持仓、不联网。未知159919原件保持UnsupportedTemplate。

来源等待预算续项：`CRS.Tests.NationalTeamWatch --etf-document-recovery`扩展到28项，包含明确五分钟截止、临近截止最短30秒、未知/过期截止仍保守退避，保留长冷却、HTTP403、取消及无写入反例。`CRS.Tests.WorkerEtf --etf-holder-source-budget-pipe <完整候选包> <510300原件目录> <新输出目录>`用合成35秒来源冷却和既存官方PDF，在真实宿主/Runner/加密控制库上验证Pending、准确预算、重启及同ID到期恢复；不缩短正式冷却、不联网、不把隔离结果称为正式源已恢复。

行业研究采用独立测试项目。`CRS.Tests.SectorResearch`运行完整模型领域反例；`CRS.Tests.SectorUi`默认渲染明确标记的合成曲线，`--industry-installed`使用真实Worker业务管道读取已登记公布PE。国证公布PE已接通独立后台事实链和第三页导航；完整行业价格/PB/覆盖/基本面及机会门槛仍开放。命令、口径及证据见[行业研究实施](../docs/implementation/NATIONAL_TEAM_MARKET_RESEARCH.md#national-team-sector-research)和[公布PE事实链](../docs/implementation/NATIONAL_TEAM_MARKET_RESEARCH.md#national-team-industry-pe)。

NAV来源入口专项：`CRS.Tests.NationalTeamWatch --nav-source-checks`验证固定地址、持久冷却、真实插件同步/审核/查询、提交后重放和待审不升级；HTTP均为替身。宿主预算以`CRS.Tests.WorkerEtf --source-budget`另验基金双域共享及与其他来源独立。范围见[来源接入实施](../docs/implementation/NATIONAL_TEAM_NAV.md#national-team-nav-source)。

NAV存储新增：`CRS.Tests.NationalTeamWatch --nav-storage-checks`检查独立净值修订、知识时点、冲突/审核/幂等、完整性、重启和取消。`--nav-storage-sample <已核验NAV快照目录> <新目录>`用真实公开原件验证隔离SQLCipher入库及重启回读，使用测试密钥，不连接正式Worker。见[NAV存储实施](../docs/implementation/NATIONAL_TEAM_NAV.md#national-team-nav-storage)。

国家队研究新增：`CRS.Tests.NationalTeamWatch --nav-research-checks`运行官方NAV解析及同日份额/NAV计算反例，也纳入默认回归。`--nav-research-snapshot <原件目录> <新目录>`离线导出单只159915研究样本；`--nav-research-verify <样本目录>`按冻结时间核验原件并复算完整JSON。`--nav-share-study-live <样本目录> <开始日期> <截止日期> <新目录>`只读正式Worker的份额/证据/日历/可比性，生成RetrospectiveOnly报告；`--nav-share-study-verify <报告目录>`重新核验NAV原件并复算。缺日、待审、可比性未知时保持不可计算，不写正式市场库或通知。见[开发清单](../docs/implementation/NATIONAL_TEAM_MARKET_RESEARCH.md#national-team-research-development)及[NAV来源约束](../docs/implementation/NATIONAL_TEAM_NAV.md#national-team-nav-research)。

本机配套安装留证：`CRS.Tests.NationalTeamWatch --deployment-state-live <目录>`只读保存健康、计划、ETF配置和股票记录，并要求读取前后同一Running进程。`--deployment-compare-live <升级前目录> <升级后目录>`逐项核对计划身份、Cron、时区、启用及修订，ETF配置和原执行记录；股票投影单独报告，运行中的退避/失败计数允许合法变化。`--research-feature-audit-live <目录>`保留每项耗时及失败分类，普通查询20秒，预警总览、批量验收、联合观察及周期四个异步研究客户端110秒，总观察上限6分钟；记录全池批量验收和已完成的具名持仓查询范围，拒绝覆盖原报告。`--acceptance-batch-live <已结束统计日> <新目录>`仅回查该日全池验收，记录真实协商、提交/状态/冻结分页/释放路径和前后健康；失败与空集合不代表金融验收通过。它们均不提交采集或审核，不证明模型有效。`--equity-report-sync-live <目录>`仅为600153创建一个稳定报告请求ID，文件存在时沿用；`--equity-report-status-live <目录>`只查询该ID。目录读取失败前先保存独立命令终态，超时不冒充空目录。`--p0-review-live --human-confirmed`仅用于已确认固定原件的五账户，先跑真实黄金样本；已成功账户跳过，仅正式执行证明正文前超时/冷却的终态失败才另记尝试，未知结果和业务拒绝不换ID。见[正式回执与边界](../docs/implementation/NATIONAL_TEAM_EQUITY.md#etf-equity-deployment)。

ETF/股票2026-10-24续验：`CRS.Tests.NationalTeamWatch --evidence-adversarial`为16项隔离反例，验证股票历史插入/更正不继承旧比较基线、旧页面确认拒绝、旧库缺基线保留A类快照但无差额，以及ETF原件接收/接受阶段的北京时间窗口；已加入默认回归和Windows CI。`--business-contracts`覆盖基线序列化、新绑定操作及旧服务拒绝后不降级。`--equity-ui`检查实际比较前期展示及修改报告期清除可比勾选。新增`--equity-status-live`只读正式持仓/观察池/样本目录/计划和持久历史，失败不保存完整结果；不采集、不审核、不发消息。真实数据与未关闭门槛见[续项记录](../docs/implementation/NATIONAL_TEAM_EQUITY.md#etf-equity-followup)。

直接持股逐只覆盖核查：`CRS.Tests.NationalTeamWatch --equity-coverage-live <输出目录>`只读实际Worker的全部观察股票、持仓投影、逐只已存披露和报告目录、健康及近期采集历史。每只保存`progress.json`，完整读取后保存`coverage.json`；明确分证券顺序读取的范围，并比对首尾持仓。空投影须结合已存股东表解释，不能写成实际零持仓或漏采。本命令不下载、不排队、不审核，见[2026-11-04核查](../docs/implementation/NATIONAL_TEAM_EQUITY.md#national-team-equity-coverage-audit)。

```powershell
./tests/Verify-WpfDesignSystem.ps1
dotnet run --project tests/CRS.Tests.Wpf -c Release -- --shell-brand-preview artifacts/ui-preview/main
dotnet run --project tests/Plugin/CRS.Tests.PluginRecovery -c Release -- --ui-visual-preview artifacts/ui-preview/plugins
```

第一条检查 XAML 完整性、共享品牌/语义资源是否存在、旧页面硬编码颜色总数不能增长、插件不能反向引用桌面项目；现存遗留次数见 `tests/wpf-color-baseline.json`。后两条对 1040/1280/1440 宽度与 96/120/144 DPI 位图进行**合成布局**渲染。插件预览不会发起 Worker 查询，也不代表真正的数据状态或 Windows per-monitor DPI 验收。PR 的 Windows Actions 截图存档供人工复核；真实键盘、焦点、拖拽和锁屏凭证生命周期仍须实测。设计与待办见 `docs/implementation/DESKTOP_UI.md`。

# CRS 验证项目

## Linux 阶段一验证

[Ubuntu 工作流](../.github/workflows/linux-portable-checks.yml)复用现有 Domain、Application、Security、SectorResearch、IndustryPe 以及 Infrastructure 的可移植专项。该工作流自 2026-12-29 起只能手动触发，不随 PR 自动运行。Linux 密码文档专项使用文泉驿正黑，可通过 `CRS_PDF_FONT_FILE` 配置 `wqy-zenhei.ttc` 的绝对路径。项目还原、合成输入、通过结果和已知失败见[阶段一验证记录](../docs/validation/LINUX_PORTABLE_VALIDATION_20261206.md)。

## Linux Worker 迁移验证

在仓库根目录执行 `dotnet restore tests/CRS.Tests.WorkerLinux --locked-mode`。Windows 可运行 `dotnet run --project tests/CRS.Tests.WorkerLinux -c Release --no-restore`，在临时目录验证现有心跳插件的受信加载、Quartz 调度与时区、SQLCipher 持久命令、错误密钥拒绝及重开回读。Linux 用例由 [Ubuntu 24.04 工作流](../.github/workflows/worker-linux-checks.yml) 在委派环境中执行，正式支持的发行版仍待确定。该工作流自 2026-12-29 起不随 PR 自动运行，需要时手动触发；Worker 发行勾选 `include_signed_linux` 时仍会调用它。完整 Worker 服务、权限与数据接管的后续门槛见 [Linux 迁移计划](../docs/architecture/DEBIAN_MIGRATION_PLAN.md)。

在 Linux 上，该入口还验证 Unix socket 健康通信、私有目录、符号链接及占用的端点路径、协议版本、只读授权、超限帧隔离和对端进程 PID 校验。准备 Linux 域套接字测试环境时，临时目录路径应在平台长度上限内，并保留受信上级目录权限，例如系统的 `/tmp`。

Linux 宿主检查以非 root 账号执行，覆盖缺少密钥时拒绝创建任务库、健康报文与插件状态、独占状态目录、诊断心跳落盘和同一加密库重启。独立入口为 `CRS.Worker.Service.Linux.dll`，读取 `STATE_DIRECTORY`、`RUNTIME_DIRECTORY` 和 `CREDENTIALS_DIRECTORY`，程序目录需提供可信心跳插件及其 SHA256 索引。凭据文件 `worker-sqlcipher.key` 是 32 字节的运行期凭据。`--run-heartbeat` 在公布健康端点前执行诊断，`--health` 仅探测指定的运行目录。首轮验证使用临时资料，生产凭据供应和发行安装另行验收。

管理客户端从标准输入读取一个 UTF-8 JSON 请求，从标准输出返回 JSON。由本机 root 从可信、服务账号不可写的包目录运行 `dotnet CRS.Worker.Service.Linux.dll --control <运行目录绝对路径> <服务账号数字UID>`。预期服务 UID 需来自本机服务配置。以下样例列出诊断任务，每个新请求应生成新的 `RequestId`。

```json
{"ProtocolVersion":2,"RequestId":"1d09de80-5534-4d1f-a1a6-f0de7ef1d3e9","Command":"GetDiagnosticJobs"}
```

`RunNow` 带 `PluginId`、`JobId`。`GetCommand` 带 `RelatedRequestId`，值为待回查写请求的 `RequestId`。退出码 `0` 表示查询成功或管理命令已确认，`1` 表示客户端失败，`3` 表示服务明确拒绝或报告错误，`4` 表示写请求结果仍待确认。收到 `Accepted` 或 `AcceptedNeedsReconcile` 后可继续查询终态。结果待确认时保留原 ID 和完整参数供回查和重试。

Linux 完整验证使用 `dotnet` 直接运行 Release 测试 DLL，宿主位于专用委派 cgroup 的 `worker-host` 子组。Ubuntu 工作流通过 `systemd-run` 设置 `Delegate=cpu memory pids`、`DelegateSubgroup=worker-host` 和 `KillMode=control-group`。测试使用自己创建的 Runner 组验证实际限额、父进程退出后的后代回收和 Runner 异常退出后重建。启动宿主的目录需包含构建生成的 `Runner/`，缺少委派时启动失败。

`./tests/Publish-LinuxWorkerTrial.ps1 -OutputDirectory <新目录>` 生成带 Runner、三个后台插件和 `maintenance/` 脚本的 Linux x64 试运行包。Ubuntu 工作流每次构建一份 `crs-worker-trial-linux-x64`，在作业摘要记录提交、压缩包 SHA256 和 `SHA256SUMS` 的 SHA256。各安装作业下载同一压缩包，先核对压缩包散列，再解压并验证发行清单。下载供审阅时，从同一运行的作业摘要单独取得指纹，并用已核对的仓库验证器验包。候选包保留七天，发布仍需经过正式放行。

工作流把验包目录作为测试程序的 `--business-package` 参数，以临时状态验证真实 Linux 宿主的业务离线启动、健康探测、重启、缺包拒绝及调度隔离，以及 Runner 的国家队 ETF 配置写入、雪球加密库存储、重启读回和原生库白名单。管理用例确认服务 UID 被管理端点断开，并在隔离验证机上通过 `sudo -n` 执行发布包的客户端，覆盖 root 查询、错误服务 UID、命令白名单、持久回执和重启后同 ID 重放。Windows 可传入完整 Windows Worker 开发包复核两项业务读写。

在同一类委派环境使用 `dotnet CRS.Worker.Service.Linux.dll --offline-business` 可试运行国家队和雪球。在三个插件及数据能力均通过启动检查后，`--health` 显示三项状态。业务库位于专用状态目录下的 `offline-business/plugins/`，业务插件仅做离线初始化，Quartz 和本机管理端点处理心跳任务。试运行应使用独立的测试凭据和状态目录。

Linux x64 试运行包附带 `crs-worker-trial.service`，需要 systemd 254+ 和 .NET 10。服务以专用 `crs-worker-trial` 账号运行，程序目录 `/opt/crs-worker-trial` 归 root 管理。安装器用 `systemd-creds` 生成主机绑定的 `/etc/crs-worker-trial/worker-sqlcipher.cred`。systemd 通过 `LoadCredentialEncrypted` 向服务提供运行期凭据 `worker-sqlcipher.key`。宿主接受服务 UID 独占的文件以及 root 持有、ACL 仅授权服务 UID 读取的凭据。

发布脚本输出整个发行清单 `SHA256SUMS` 的 SHA256。将包传到目标机后，从可信渠道另行取得该指纹。先运行 `bash tools/background/linux/Verify-WorkerTrialPackage.sh "$package" "$linux_release_sha256"` 验证文件清单及内容，再用 `sudo bash "$package/maintenance/Install-WorkerTrial.sh" "$package" "$linux_release_sha256"` 在干净系统首装。安装会再次校验暂存副本和本机架构，创建专用账号及随机试运行密钥，并注册服务。安装成功后可用 `sudo systemctl start crs-worker-trial.service` 启动离线试运行，再以服务账号用 `--health` 读取健康状态。下文仓库内的安装和升级入口也可由已验证包中的 `maintenance/` 提供。

Ubuntu 工作流在一次性主机运行 `bash tests/Test-LinuxWorkerTrialPackage.sh <试运行包目录> <可信指纹>` 和 `bash tests/Test-LinuxWorkerTrialService.sh <试运行包目录> <可信指纹>`。包检查覆盖篡改、额外或缺失文件、链接与异常清单路径。安装检查用无效服务定义验证首装失败回退，然后核对已安装指纹、三个插件的健康状态、心跳持久回执、重启回读和正常停止。脚本完成后保留测试资料供排查。已有部署的事务升级和生产数据接管另外验收。

带维护停启保护的首装基线可用 `sudo bash tools/background/linux/Upgrade-WorkerTrial.sh upgrade <候选包目录> <候选可信指纹> <当前可信指纹>` 执行同机升级。升级使用 GNU Coreutils、`flock` 和 `jq`，保留原 systemd 单元、网络配置及服务密钥。联网安装的候选包须包含同一受管联网配置，加载了额外覆盖或与首装登记不一致时升级会拒绝继续。`prepare` 使用同样的三个参数完成停写和快照，随后可运行 `activate` 切换，或用 `restore-previous` 恢复原程序。候选已获准启动时，使用 `retry-candidate` 重试同一指纹。升级记录及私有停写快照位于 `/var/lib/crs-worker-trial-maintenance/`，原程序由 root 保存在 `/opt/.crs-worker-trial-upgrades/`。恢复入口保留现场，禁止把旧快照覆盖到可能产生新业务记录的状态目录。

Ubuntu 工作流验证快照完整性、准备阶段恢复、候选切换后回执连续，以及候选启动失败后拒绝旧版恢复。测试使用同一构建的不同发行指纹和受控坏包，验证试运行升级机制。实际生产 Schema 升级及数据接管仍需单独验收。

服务用例也从已安装的 `maintenance/Upgrade-WorkerTrial.sh` 启动升级，确保移动旧程序目录后仍能完成发行校验。执行维护前保留一份目录独立的已验签候选或受信仓库。若断电发生在旧程序目录已移走与新目录就位之间，按事务状态使用这份外部维护入口回查并续跑。

Windows 源机使用管理员权限运行已安装的 `CRS.Installer.Windows.exe cold-enter --manifest-sha256 <已安装发行的可信摘要>`。操作完成并确认可恢复 Windows 调度后，运行 `CRS.Installer.Windows.exe cold-resume --manifest-sha256 <已安装发行的可信摘要>`。旧 `Enter-WorkerColdRecovery.ps1` 入口已删除。

在已提升的 Windows 命令提示符运行如下命令。恢复秘密是单独保管的 32 字节随机二进制文件，包标识使用带连字符的 GUID。成功回执提供文件名，加密包位于安装脚本返回的 `EncryptedOutputDirectory`。

```bat
CRS.Worker.Service.exe --export-cold-recovery WINDOWS_RELEASE_SHA256 BUNDLE_GUID --confirm < "recovery-secret.bin"
```

确认后若通信中断，先按同一包标识核对是否已经发布和接收，保留原授权记录。源机仍处于停写模式。开发维护宿主的隔离验收使用 `CRS.Tests.Background.exe --cold-recovery-package <完整 Windows 开发包目录>`。

Windows 本机历史资料的只读验包命令

```bash
dotnet CRS.Worker.Service.Linux.dll --verify-windows-snapshot "$bundle" "$bundle_id" "$windows_release_sha256" < "$recovery_secret_file"
```

由获授权的非 root 账号在本机私有目录内运行。恢复秘密须是独立生成的 32 字节随机二进制文件，另行保管。包根目录包含 `bundle.json`、`service-key.envelope` 和 `data/`，后者按原 Windows 相对路径组织。版本 1 清单包含 `Format`、`SourcePlatform`、`BundleId`、`SourceReleaseSha256` 和 `Files`。`Files` 将 `data/` 内各文件的相对路径映射到 SHA256。包身份和清单原字节的 SHA256 一并由 ServiceKey 封装认证。

验包接受已排空并完成 checkpoint 的 `scheduler-config.db`、`source-budgets.db`、当前格式的国家队 `market.db` 和 `source-policy.db`、雪球 `opinions.db`，以及国家队按 SHA256 命名的 `.raw` 原件。当前核对版本分别为 3、1、2、1 和 22。源端独立副本要清理外部登录配置，雪球验包只核对 `login_session` 为空，不读取 Cookie。输出为不含密钥的汇总 JSON，含未完成调度命令、VPN 关联和未找到的原件摘要数量，供数据接管决策使用。此入口不修改恢复包或活动服务。

核对 Linux 试运行包的完整发行清单后，以获授权的非 root 账号接收 Windows 导出的 `.crsw` 加密文件。接收目录和暂存根使用独立的 `0700` 目录。恢复秘密另行提供，通过标准输入读取。

```bash
dotnet CRS.Worker.Service.Linux.dll --stage-windows-transfer "$encrypted_bundle" "$bundle_id" "$windows_release_sha256" \
  "$private_staging_root" "$linux_release_sha256" < "$recovery_secret_file"
dotnet CRS.Worker.Service.Linux.dll --verify-staged-windows-snapshot "$staged_bundle_directory" "$bundle_id" \
  "$windows_release_sha256" "$linux_release_sha256" < "$recovery_secret_file"
```

暂存使用包标识的无连字符格式作为目标目录名。接收端认证整包、核对数据库和原件后才发布。重复运行时原目录保留。`stage.json` 绑定两个发行指纹及源清单摘要，密钥以 `staged-service-key.envelope` 保存。调度数据位于暂存目录的 `state/scheduled-business/`，`restore-pending` 标记使正常 Worker 入口拒绝直接启动这些资料。复验输出对账回执，供后续审核激活。原 `--stage-windows-snapshot` 命令仍可用于本机已受限的冷备目录。

在干净、尚未安装 CRS Worker 的 Linux 目标机，可由管理员明确选择已复验的暂存资料执行恢复式首装。

```bash
sudo bash tools/background/linux/Install-WorkerTrial.sh "$package" "$linux_release_sha256" \
  --restore "$staged_bundle_directory" "$bundle_id" "$windows_release_sha256" < "$recovery_secret_file"
```

安装器先在 root 私有目录复制并复验暂存，重新封装服务密钥，只在导入副本中暂停全部计划并为旧机未完成的运行保留中断回执。Linux 服务登记为业务调度模式，安装回执位于 `/var/lib/crs-worker-trial-maintenance/restore-audit.json`。确认 Windows 源服务已经停写后，再显式启动 Linux 单元。恢复式首装拒绝已有服务和状态，Ubuntu 流程在独立运行机验收错密钥拒绝、安装、重启、旧执行回读和计划暂停。

跨机合成验收的 Windows 步骤使用 `CRS.Tests.Background.exe --export-windows-handoff-fixture <完整Windows开发包> <新目录>`，由实际维护进程生成交接档案。Ubuntu 使用 `CRS.Tests.WorkerLinux.dll --windows-handoff-fixture <交接档案目录> <Linux试运行包> <可信目标指纹> <新暂存夹具目录>`，再运行 `Test-LinuxWorkerTrialRestore.sh`。上传的测试档案只包含加密传输文件和校验清单，Windows 与 Ubuntu 分别派生合成数据专用恢复值。真实历史资料仍使用单独保管的随机恢复秘密。

空库首装默认离线。在全新机器运行 `sudo bash tools/background/linux/Install-WorkerTrial.sh "$package" "$linux_release_sha256" --scheduled` 可直接登记业务调度模式。恢复首装也登记此模式。调度状态和来源预算位于 `STATE_DIRECTORY/scheduled-business/`，默认使用 systemd 的私有网络。首次注册或导入的自动计划均处于暂停状态，安装后由管理员显式启动服务。

要在业务调度首装时使用主机网络，在 `--scheduled` 后附加 `--online`。恢复首装在 Windows 指纹后、重定向恢复秘密前附加 `--online`。包升级保留网络模式，业务调度安装也可运行下文的原位切换命令。发布包的 `20-worker-online.conf` 会安装到 `/etc/systemd/system/crs-worker-trial.service.d/`，可用 `systemctl show -p PrivateNetwork -p DropInPaths crs-worker-trial.service` 核对。Ubuntu 工作流覆盖离线、调度、联网调度、历史恢复和联网历史恢复首装。联网用例比较进程的网络命名空间并核对计划仍为暂停，实际来源请求须在目标主机另行验证。

调度模式下，本机 root 可将下列命令传给 `--control`。每次查询生成新 `RequestId`，读取响应中的 `Payload` JSON。

| 命令 | 参数与结果 |
| --- | --- |
| `GetEtfWatchlist` | `PageSize` 为 1 到 40。后续页的 `Cursor` 使用响应中的 `Snapshot` 与 `NextOffset`，按 `快照:偏移` 拼接。 |
| `GetXueqiuAuthors` | 返回观察名单。 |
| `GetXueqiuLeads` | `Payload` 省略时显示北京时间当天，提供 `yyyy-MM-dd` 按日期筛选，`all` 读取历史。下一页用 `Cursor` 传偏移量，每页 25 条。 |

#### Linux 雪球登录设置

工作在业务调度模式的 Linux Worker 可由本机 root 设置雪球登录。恢复导入后状态为空，可在启用雪球计划前配置。`set` 只读取标准输入中的一行 Cookie。以下 Bash 示例关闭输入回显，使用现有账号的登录信息。执行前确保终端未开启命令跟踪。

```bash
worker=/opt/crs-worker-trial/CRS.Worker.Service.Linux.dll
runtime=/run/crs-worker-trial
uid=$(id -u crs-worker-trial)
sudo -v
sudo dotnet "$worker" --xueqiu-login status "$runtime" "$uid"
IFS= read -rsp '雪球 Cookie ' crs_xueqiu_cookie
printf '\n'
printf '%s' "$crs_xueqiu_cookie" | sudo dotnet "$worker" --xueqiu-login set "$runtime" "$uid"
unset crs_xueqiu_cookie
```

清除时使用 `sudo dotnet "$worker" --xueqiu-login clear "$runtime" "$uid"`。成功响应的 `Payload` 仅含 `updatedAt` 和 `restrictedUntil`。保存时间表示加密库已接收配置，账号是否有效由实际来源读取判定。配置不会提前结束来源冷却。若返回 `CommandOutcomeUnknown`，可用 `status` 核对当前保存状态。验收用例使用本地合成输入完成设置、重启回读和清除，任何外部来源访问均需独立验证。

#### Linux 失败通知查询

本机 root 可向 `--control` 提交 `GetFailureNotices`，每页 1 至 10 条，按最近入队的通知在前排序。`Payload` 是 JSON 数组，包含执行 ID、插件、任务、结果分类和北京时间。继续翻页时原样传回响应的 `NextCursor`。以 `GetExecution` 和通知的 `ExecutionId` 可回查保留期内的执行详情。查询保留待处理项和已有渠道尝试状态。`StorageFault` 表示无法读取，`Ok` 加空数组表示当前没有待处理通知。

```bash
jq -nc --arg request "$(cat /proc/sys/kernel/random/uuid)" \
  '{ProtocolVersion:2,RequestId:$request,Command:"GetFailureNotices",PageSize:10}' | \
  sudo dotnet /opt/crs-worker-trial/CRS.Worker.Service.Linux.dll --control \
    /run/crs-worker-trial "$(id -u crs-worker-trial)"
```

恢复用例同时检查旧机未完成命令的中断记录和已排入通知队列的终态失败。新建离线库查询应为空。外部渠道送达单独验收。

#### Linux SMTP 失败通知

在启用 SMTP 的目标机，用 root 将 SMTP JSON 从标准输入交给 `systemd-creds` 封装到 `/etc/credstore.encrypted/crs-worker-trial.smtp`。凭据文件归 root，权限为 `0600`。JSON 字段区分大小写，`Enabled` 为必填。示例使用无登录的 TLS 中继，需认证时同时设置 `UserName` 和 `Password`。口令不应放入命令行、环境变量、发行包或迁移文件。

```json
{
  "Enabled": true,
  "Host": "mail.example.invalid",
  "Port": 587,
  "Security": "StartTls",
  "From": "worker@example.invalid",
  "Recipients": ["alerts@example.invalid"]
}
```

以下子 shell 从终端读取一行不回显的 JSON，先生成加密临时文件，再原子替换目标文件。执行前需关闭命令跟踪。

```bash
(
  set -euo pipefail
  sudo -v
  sudo mkdir -p -m 0700 /etc/credstore.encrypted
  protected=$(sudo mktemp /etc/credstore.encrypted/.crs-worker-smtp.XXXXXXXX)
  trap 'sudo rm -f -- "$protected"' EXIT
  IFS= read -rsp 'SMTP JSON ' crs_smtp_json
  printf '\n'
  printf '%s' "$crs_smtp_json" | sudo systemd-creds --with-key=host --name=crs-worker-trial.smtp encrypt - - |
    sudo tee "$protected" >/dev/null
  unset crs_smtp_json
  if sudo test -f /opt/crs-worker-trial/CRS.Worker.Service.Linux.dll; then
    sudo systemd-creds --name=crs-worker-trial.smtp decrypt "$protected" - |
      sudo dotnet /opt/crs-worker-trial/CRS.Worker.Service.Linux.dll --check-smtp-configuration
  fi
  sudo mv -fT -- "$protected" /etc/credstore.encrypted/crs-worker-trial.smtp
)
```

在空库调度或恢复首装命令的 `--online` 后追加 `--smtp`。安装器只校验配置，服务启动后才处理待投递通知，包括恢复包内尚未处理的失败项。配置仅接受 `StartTls` 和 `SslOnConnect`。用 `--control` 发送无附加字段的 `GetEmailSettings` 查看配置及口令存在标记，发送 `TestEmailSettings` 会提交一封真实测试邮件。`SmtpAccepted` 表示服务器受理。结果未知时先核对邮件系统，避免重复发送。

恢复的状态中含有待投递通知时，先在同一网络和证书配置的空库或测试环境使用 `TestEmailSettings`，核对 TLS、证书吊销信息访问、服务器受理和实际收件。失败通知按渠道记录尝试，错误证书也会消耗一次自动尝试。目标机收到 `TlsVerificationFailed` 时，核对证书名称、信任链和吊销信息是否可从服务网络取得。 [MailKit 证书吊销校验](https://mimekit.net/docs/html/P_MailKit_MailService_CheckCertificateRevocation.htm)

已选择 SMTP 的服务可更换加密文件并重启以轮换凭据。使用 `{"Enabled":false}` 封装并重启会停用邮件并保留待处理队列。原机升级校验并保留受管 SMTP 覆盖。 [systemd-creds 封装与主机绑定](https://www.freedesktop.org/software/systemd/man/latest/systemd-creds.html#--with-key=)

#### Linux Webhook 失败通知

用上节相同的目标机凭据封装方式，将文件名和 `systemd-creds --name` 替换为 `crs-worker-trial.webhook`，凭据检查参数改为 `--check-webhook-configuration`。Linux 和 Windows 一样只使用已固定的钉钉及 PushPlus 服务地址。钉钉需 Token 和加签密钥，PushPlus 只需 Token。字段区分大小写。单个渠道可省略或明确设为停用，`{}` 停用全部 Webhook。

```json
{
  "DingTalk": {"Enabled": true, "Token": "YOURTOKEN", "SigningSecret": "YOURSECRET"},
  "PushPlus": {"Enabled": false}
}
```

空库调度或恢复首装可加 `--online --webhook`，需要 SMTP 时用 `--online --smtp --webhook`。原位切换可使用下节的 `online-webhook` 或 `online-smtp-webhook`。所有外部渠道停用时，已排队的失败项继续保留。已启用的渠道沿用每条失败通知的尝试记录和限流规则。

把 `GetWebhookSettings` 或 `TestWebhookSettings` 交给 `--control`，仅在 `Payload` 填入 `dingtalk` 或 `wechat`。前者回报启用状态和凭据存在标记，后者会实际提交一条测试通知。`Accepted` 表示提供商受理，`OutcomeUnknown` 表示提交结果待核实。收到 429 时按渠道冷却，结果未知时先核对渠道。

#### Linux 原位切换网络和 SMTP

使用同一工作树的 `Upgrade-WorkerTrial.sh` 切换已安装的调度服务，传入当前可信发行指纹。`isolated` 保持私有网络，`online` 使用主机网络，`online-smtp`、`online-webhook` 和 `online-smtp-webhook` 按所选渠道装载加密凭据。选择通知前先配置目标机凭据，发行包需要包含对应的覆盖文件。空库离线试运行和业务调度使用各自的状态目录，网络切换只适用于已经登记为 `--scheduled-business` 的安装。

```bash
sudo bash tools/background/linux/Upgrade-WorkerTrial.sh set-network online-smtp "$current_release_sha256"
```

原先运行的服务会停写并在配置重载后进行一次启动和健康核对，原先已停止的服务保持停止。`prepare-network` 接受相同参数，只登记事务并停写。`activate-network` 完成切换或接续中断的切换。`restore-network` 可在事务提交前恢复旧配置。如果已经提交，可重新发起切换。模式切换与包升级互斥。操作仅更新受管配置，原程序、服务密钥、数据库和执行记录保留。已发送邮件和已执行任务的外部结果无法通过配置恢复撤回。

`/var/lib/crs-worker-trial-maintenance/network-transaction` 保存阶段、前后模式、发行指纹和原服务状态。网络配置重载或重启失败时仍保留原停启保护，先用事务命令接续或恢复，再做包升级。可用 `systemctl show -p PrivateNetwork -p DropInPaths -p MainPID crs-worker-trial.service` 核对已加载配置和进程。 [systemd 起服条件](https://www.freedesktop.org/software/systemd/man/latest/systemd.unit.html#ConditionPathExists=)

原件租约随 `CRS.Tests.WorkerLinux` 在 Linux 验收，覆盖同字节替换、散列期间重写、路径大小写、链接和非常规文件、提交期间截断及句柄释放。Windows 继续用国家队测试的 `--collection-commit` 和 `--prepared-alert-evaluation <新目录>` 验证原有份额提交和预警事务。

2026-10-19减持预警增量：先完整构建，再运行NationalTeamWatch的 `--exit-alerts`（纯规则、加密事件/Outbox事务、进程重建、历史修订回算及真实后台入口的假渠道投递）及 `--exit-alert-ui`（真实WPF窗口和合成截图）。Background的 `--notifications` 验证公共渠道、受保护邮件配置及管理授权。完整WorkerEtf隔离包套件增加真实命名管道的预警、证据、订阅和默认停用渠道检查。这些均不连接真实收件人，不能替代真实SMTP、ETF公告黄金样本、历史回测、250日覆盖或连续20日采集验收；详见[实施记录](../docs/implementation/NATIONAL_TEAM_EVIDENCE.md#national-team-exit-alert-implementation)。

2026-10-16架构整改：`./tests/Verify-ProjectGraph.ps1`核对当前架构清单、直接依赖与循环；已接入`Verify-Architecture.ps1`。`./tests/Test-ProjectGraph.ps1`验证四种结构回退均被拒绝。后台`WorkerRemediationChecks`新增真实15秒插件查询、2秒控制面SLA、插件级限额、异常隔离、取消与维护排空；完整后台测试需真实Windows管道/ACL权限并使用独立TEMP目录，见[实施记录](../docs/implementation/ARCHITECTURE_IMPLEMENTATION.md#arch-remediation)。

Worker升级专项：先构建当前Release并发布新的HeartbeatOnly测试包；`./tests/Test-WorkerMaintenance.ps1 -CheckStartupInterop`使用隔离合成文件验证历史维护模块的包核验、快照/原件及状态兼容，不操作SCM；正式事务行为以 C# Installer 测试为准。`dotnet run --project tests/CRS.Tests.Background -c Release --no-build -- --upgrade-only <全新Worker测试包目录>`使用真实SQLCipher/DPAPI与测试自有进程验证升级阶段及强杀；已接入完整后台套件。需独立TEMP目录及Windows管道测试权限，不能替代真实安装服务升级或跨机恢复验收。

插件/ETF开发预览：说明与未完成门槛见[实施记录](../docs/implementation/NATIONAL_TEAM_ARCHITECTURE.md#national-team-modular-refactor)。新增验证入口：`dotnet run --project tests/Plugin/CRS.Tests.NationalTeamWatch -c Release`；`dotnet run --project tests/Plugin/CRS.Tests.PluginHost -c Release -- artifacts/plugin-preview/Plugins`。双插件测试前用 `./tests/Publish-Plugins.ps1 -IncludeDemo` 生成全新发布目录。测试仅用合成研究数据和独立临时库，不把状态恢复测试称为断电验收。

桌面日常开发：编译解决方案或 `CRS.Desktop.Wpf`（Debug/Release、VS F5 均适用）会先构建国家队双入口和 Demo 插件，再由 `Build-DevelopmentPlugins.ps1` 把完整输出、清单和 SHA256 可信索引同步到桌面输出的 `Plugins/<id>/<version>`。无需手动复制 DLL，也无需运行发布/同步脚本。纯后台 Heartbeat 不进入桌面包。更新已加载 DLL 前需停止桌面调试；复制失败会使构建失败。可用 `-p:SyncDevelopmentPlugins=false` 关闭开发同步；`Publish-Plugins.ps1` 已显式关闭此步骤并继续独立生成发行开发包。新增桌面插件时需在 WPF 项目登记同样的仅构建引用；Core 等依赖随入口输出复制。此开发哈希索引不替代生产签名发行链。

覆盖率与原件导出回归已加入ETF验证：交易日历损坏不跳日、缺口分母、无日历/超界不冒充完整、待审核/拒绝分列、人工日历证据替换、同值拒绝后再提交，以及精确原字节导出、取消/损坏不覆盖目的地、私有目录保护。宿主窗口检查会实际切换所有插件页签并捕获绑定错误。

敏感导出专项：`dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --sensitive-exports-only`。应用与界面回归同时覆盖本次明文声明、恢复确认及锁定取消；生产界面不开放临时目录明文特许，合成验收明确授权其隔离临时目的地。说明见 [敏感导出](../docs/implementation/SENSITIVE_EXPORT.md)。

2026-10-13 P0 续修：应用 `AccountPeriodChecks`、基础设施 `AccountPeriodFileChecks` 与 `LockInterruptionChecks`、界面 `ImportInteractionChecks` 增加有凭证的生命周期、快照重放、严格凭证清单和长备份锁定回归。中断可单独执行 `dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --lock-interruption-only`。独立税额记录未提供，人工金额验收仍未通过。

最新整体验收：`./tests/Run-ReleaseAcceptance.ps1 -Smoke -LocalRealDirectory Sample/FUTU -IbkrRealDirectory Sample/IBKR -OutputDirectory artifacts/resource-protection-acceptance`。资源专项单独入口：`dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --resource-limits-only`。构造超过 128 MiB 的隔离 SQLCipher 库验证分块恢复；不读取或修改用户现有数据库。此前结构升级和金额展示回归继续执行，以下旧产物路径保留。

当前整体验收：`./tests/Run-ReleaseAcceptance.ps1 -Smoke -LocalRealDirectory Sample/FUTU -IbkrRealDirectory Sample/IBKR -OutputDirectory artifacts/schema-protection-acceptance`。`SchemaUpgradeChecks` 覆盖升级前加密备份、失败回滚、恢复与程序集归档；`TaxPresentationChecks`、`TaxAmountViewChecks`、`ExportChecks` 覆盖金额展示。单独运行 IBKR 技术验证：`dotnet run --project tests/CRS.Tests.Verification -c Release -- --verify-ibkr-real Sample/IBKR src/Desktop/CRS.Desktop.Wpf/config artifacts/ibkr-real-acceptance`。报告仅含期间、计数、问题代码及原件摘要；独立金额签认仍待完成。

加密底稿与新目录恢复专项：`./tests/Run-ReleaseAcceptance.ps1 -Smoke -LocalRealDirectory sample/FUTU -OutputDirectory artifacts/encrypted-export-acceptance`。独立密码机制、容器与实际锁定检查、前台密码清理分别在 Security／Infrastructure／Wpf 项目；原加密备份用例仍执行以确认用途隔离兼容。

冻结专项入口：`./tests/Run-ReleaseAcceptance.ps1 -Smoke -LocalRealDirectory sample/FUTU -OutputDirectory artifacts/frozen-evidence-acceptance`。真实私有原件仅读取，报告不含身份文件名或交易金额；该技术检查不替代 `-RealManifest` 的独立金额验收。IBKR 真实样本现已加入单独技术验证。冻结与证据测试见 `CRS.Tests.Application/FrozenEvidenceChecks.cs`。

新增 CRS.Tests.Security 的密码学与 RFC6238 向量检查，以及 Infrastructure 的 SQLCipher/MFA/恢复/并发防重放专项。认证专项入口：`./tests/Run-ReleaseAcceptance.ps1 -Smoke -OutputDirectory artifacts/auth-acceptance`。WPF 模型与窗口冒烟使用独立日志，避免 Windows 大小写文件名覆盖；人工手机及跨电脑验收见 docs/guides/AUTH_IMPLEMENTATION.md。

分层验证保持独立控制台入口，运行时失败会返回非零退出码；没有引入仅用于改目录的测试框架替换。

| 项目 | 验证内容 |
| --- | --- |
| CRS.Tests.Domain | FIFO 含费成本守恒、1,225 种跨年半分拆分、稳定排序与同秒歧义隔离、税额基线、领域程序集独立性 |
| CRS.Tests.Application | [100 个独立金额基准、2,048 组三年守恒测试](fixtures/core-amounts-v1/README.md)、取消不保存、冻结历史导出、结转门槛、复核、依赖、年度覆盖、账户对账、历史汇率与指纹隔离、无效重放输入、执行口径、跨年状态与元数据门槛 |
| CRS.Tests.Infrastructure | 旧结果 JSON、会话交易隐私、年度汇率、设置保存与日志开关、超过百份历史分页与父运行、年度汇总持久化与来源导出 |
| CRS.Tests.Wpf | 概览、忙碌门槛、输入失效、历史分页／复算／取消、跨页年度汇总选择及归属确认、富途文件独立替换与清除 |
| CRS.Tests.Verification | 金额、导入、状态、旧规则导出、跨年结转版本与余额、SQLite、NPOI、Flex 模拟和富途综合回归 |

运行 `dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --withholding-review` 可单独核对 IBKR 跨账户扣退税、汇总、逆序和重放。默认 Infrastructure 套件也运行此检查。完整命令和预期金额见[核心业务整改计划](../docs/implementation/CORE_BUSINESS_REMEDIATION_PLAN.md)。

在仓库根目录运行：

Windows Hello 专项：`dotnet run --project tests/CRS.Tests.Infrastructure -- --hello-only`。端口替身只验证策略与失败路径，真实 SQLCipher、DPAPI、加密备份仍运行。首次选择和日常 Hello 界面门槛纳入 WPF 套件；真实 PIN、指纹/人脸、取消和锁屏中断见 [Hello 验收边界](../docs/implementation/WINDOWS_HELLO.md)。

```powershell
dotnet build CRS.sln -c Release -m:1
./tests/Verify-Architecture.ps1
dotnet run --project tests/CRS.Tests.Domain -c Release --no-build
dotnet run --project tests/CRS.Tests.Application -c Release --no-build
dotnet run --project tests/CRS.Tests.Infrastructure -c Release --no-build
dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build
dotnet run --project tests/CRS.Tests.Verification -c Release --no-build
```

窗口验证使用隔离的临时数据库，不读取真实账户历史：

```powershell
dotnet run --project src/Desktop/CRS.Desktop.Wpf -c Release -- --smoke-test --fixture tests/fixtures/ibkr_activity.xml
dotnet run --project src/Desktop/CRS.Desktop.Wpf -c Release -- --smoke-test --futu
```

WPF 窗口检查会导航十个页面、检查绑定错误、历史 / 复核 / Excel 导出、取消不保存及输入清理。窗口检查还验证折叠菜单、设置窗口保存和最小窗口尺寸下的历史分页栏；传入 --image 的绝对 PNG 路径可输出折叠、设置、概览、导入、税务和历史截图。

`dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- --compact-navigation artifacts/compact-navigation` 使用合成窗口检查分类浮层、选页关闭、当前分类/页面标识、Esc/方向键、展开态菜单树、动态入口、禁用状态及锁定清理，并输出浮层与折叠主窗体截图。不加载正式插件或连接个人保险库；分类控件执行真实 OnClick，菜单项使用自动化调用，鼠标/键盘采用路由事件，不代表物理输入回放或跨显示器验收。

携带 IBKR fixture 的窗口检查还会执行原件摘要校验、冻结口径复算另存、父运行及取消不保存验证；汇率页面检查数值调整和手动输入后读取。

该窗口流程还会勾选 IBKR 与富途来源任务、确认归属并执行年度汇总，验证另存、清空选择、导航及来源表格；截图包括年度汇总选择和结果。

WinForms 项目已删除。当前解决方案保留 WPF 前台、Domain／Application／Security／Infrastructure 四个后台项目；新增三个插件契约/宿主项目、ETF与演示插件，以及三个插件验证项目，原六个验证项目保留。

插件专项先生成全新的开发预览目录，再运行；Debug同样执行并传入对应Debug发布目录，不能混用不同配置的业务程序集：

```powershell
./tests/Publish-Plugins.ps1 -OutputDirectory artifacts/etf-recovery-preview -IncludeDemo
dotnet run --project tests/Plugin/CRS.Tests.PluginHost -c Release --no-build -- artifacts/etf-recovery-preview/Plugins
dotnet run --project tests/Plugin/CRS.Tests.NationalTeamWatch -c Release --no-build
dotnet run --project tests/Plugin/CRS.Tests.PluginRecovery -c Release --no-build -- artifacts/etf-recovery-preview/Plugins
```

PluginRecovery现验证UI只申请导航、同一双入口清单、UI程序集无Jobs/SQLite引用、实际宿主加载/布局、不创建桌面任务库/市场库、退出清理及拒绝旧调度能力。旧桌面库七中断点测试已随执行归属切换退役；Worker恢复由CRS.Tests.WorkerEtf验证，不继承旧结果作为新服务升级证明。

当前双入口包见[ETF Worker迁移](../docs/implementation/WORKER_RUNTIME.md#etf-worker-migration)。PluginHost保留调度辅助类的隔离时钟回归；实际桌面会话不创建调度器。NationalTeamWatch覆盖纯格式/质量/加密仓储；WorkerEtf覆盖真实独立子进程、命名管道、关闭客户端继续采集、重启恢复及业务去重。`dotnet run --project tests/Plugin/CRS.Tests.PluginRecovery -c Release --no-build -- --official-live`只读实际安装服务已取得的两市结果，不创建桌面下载器或写库连接；技术验证不替代250日历史或连续20日采集。

发布验收、合成性能与许可证清单请运行 ./tests/Run-ReleaseAcceptance.ps1 -Smoke，具体门槛见 [发布验收](../docs/validation/RELEASE_ACCEPTANCE.md)。抵免证据链与界面检查已加入 Infrastructure / WPF 验证项目。

新增 CRS.Tests.Security（纯密码学）与保险库集成／交互验证。所有持久化回归现由 TestStores 显式创建加密库，不提供明文测试兼容通道。


绩效专项：先编译，再运行 dotnet run --project tests/CRS.Tests.Infrastructure --no-build -- --performance-only；真实输入专项使用 --performance-real-only，从仓库根目录只读 Sample/IBKR 与 Sample/FUTU，仅读取结构并输出计数/问题码。领域与 WPF 套件已包含绩效，场景与缺口见[绩效 P0 验收](../docs/validation/PERFORMANCE_ACCEPTANCE.md)。

计划任务专项（2026-10-15）：PluginHost的TaskScheduleChecks使用真实Quartz和独立存储，Wpf的ScheduledTasksInteractionChecks验证计划编辑与结果；窗口冒烟额外打开任务管理和执行记录。运行中日志恢复用现场重建验证，不与升级套件的独立进程强杀混用结论。当前实现及边界见[主程序计划任务](../docs/implementation/WORKER_RUNTIME.md#scheduled-tasks)。

独立后台专项（2026-10-15，Worker v2）：先用 `Publish-BackgroundService.ps1 -OutputDirectory <不存在的新目录> -HeartbeatOnly` 发布，再运行 `dotnet run --project tests/CRS.Tests.Background -c Release --no-build -- <该发行目录>`。65项（原29项、整改27项及权限9项）涵盖真实Quartz、SQLCipher、Windows管道、存储失败停调度、持久命令强杀恢复、插件超时与隔离、查询和控制独立容量、分页、Schema迁移及重试；Debug须单独发布并使用对应配置。需要正常完整性Windows令牌，不能使用放宽生产ACL的方式兼容低完整性沙箱。测试夹具不随正式插件发布，当前证据与待办见[Worker整改记录](../docs/implementation/WORKER_RUNTIME.md#worker-remediation)。

实际管理员安装后，可运行 Background 项目的 `--probe` 只读查看健康/计划/历史；`--acl-probe` 用移除管理员组的真实线程令牌验证只读权限。窗口检查：`dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- --background-ui artifacts/background-service-ui/window.png`，只查询公开后台任务，不解锁税务库。安装、卸载、开发签名边界和未实现的 ETF 迁移/升级恢复范围见[后台实施记录](../docs/implementation/WORKER_RUNTIME.md#background-service)。

Worker权限巡检续修新增9项检查，当前Release后台总计65项。需要正常Windows令牌与创建测试符号链接的权限，仅改变隔离目录和测试自有进程。`dotnet run --project tests/CRS.Tests.Background -c Release --no-build -- --storage-acl-probe` 只读检查当前已安装服务的数据树，不调整权限；它与隔离套件的结果分开记录，见[第二批整改](../docs/implementation/WORKER_RUNTIME.md#worker-remediation)。

ETF服务化专项：先以默认参数发布完整Worker包，再运行 `dotnet run --project tests/CRS.Tests.WorkerEtf -c Release --no-build -- artifacts/worker-new`。默认包包含ETF，不用于仅心跳的65项宿主故障套件。完整说明见[迁移记录](../docs/implementation/WORKER_RUNTIME.md#etf-worker-migration)。
## 来源策略专项（固定HTTP响应，无真实官网请求）

```powershell
dotnet run --project tests/CRS.Tests.WorkerEtf -c Release --no-build -- --source-policy
```

验证持久冷却、来源间隔、Retry-After、临时故障退避、两市超时隔离、正文20秒期限、取消语义和普通策略库无密码可读/损坏拒绝，共22项，另含持久故障恢复专项。测试临时目录可设为工作区artifacts下；不代替官网长期覆盖验收。

## ETF可编辑配置

2026-10-16：生产新库默认启用24只内置观察候选，手动停用状态在重启后保留。新增`HistoryRangeChecks`覆盖深市区间分页、逐日切分、跨页重复/截断/超界拒绝及每轮缓存清理，减少全清单历史补采请求；服务故障夹具显式限制为5只合成来源。实际启用已有目录使用`CRS.Tests.WorkerEtf --enable-reference-live`，明确提交历史采集用`--backfill-live 2026-09-01 2026-10-16`，均会修改正式服务状态。

实际安装的ETF图表只读核验：`dotnet run --project tests/CRS.Tests.WorkerEtf -c Release --no-build -- --installed-chart-probe`检查单只/全池历史和成交额真实返回码，`--installed-chart-ui`逐只选择实际ETF并截取上下图窗口；两者不保存配置、不触发采集。2026-10-16复现旧服务`UnknownQuery`并完成配套后台更新后的验证见[修复记录](../docs/implementation/NATIONAL_TEAM_ETF.md#etf-charts-and-market-activity)。

ETF自动图表与市场温度：`CRS.Tests.NationalTeamWatch` 新增选择并发、全池同日汇总、缺口/日历、官方成交格式/单位、均值/冲突/损坏检查；可加 `--market-live` 只读核验2026-10-13官网单日并写工作区隔离证据。`CRS.Tests.WorkerEtf <完整Worker包>` 覆盖独立市场任务和真实管道，`--chart-ui <完整Worker包>` 仅跑隔离服务与图表窗口检查（包含LiveCharts延迟绘制等待）。范围与发布目录见[实现说明](../docs/implementation/NATIONAL_TEAM_ETF.md#etf-charts-and-market-activity)。

ETF配置增量：`CRS.Tests.NationalTeamWatch` 覆盖目录初始化、元数据修改、旧修订拒绝、命令去重、超过20只启用/编辑/重启、旧触发器移除及停用保留事实；`CRS.Tests.WorkerEtf <完整Worker包>` 增加真实服务配置和WPF新增/修改、第21只启用及滚动回归。20仅指表格视口，不限制监控数量。只读核验已安装目录用 `dotnet run --project tests/Plugin/CRS.Tests.PluginRecovery -c Release --no-build -- --configuration-live`。配置、排队与参考目录边界见[实施记录](../docs/implementation/NATIONAL_TEAM_ETF.md#etf-configuration)。

## 单次执行日志

阶段增量使用 `artifacts/worker-progress-heartbeat-v3` 跑后台故障套件、`artifacts/worker-etf-progress-v3` 跑ETF服务化套件；后者包含运行期间的来源阶段查询。新增仓储阶段8项覆盖持久化、截断、重启、过滤及501次心跳后保留业务历史，故障注入覆盖进度落盘失败；来源策略增加HTTP429及冷却阶段验证，窗口专项增加3秒自动刷新、最近进展和真实写入数量分类。`--etf-progress-probe` 只读查看实际安装的最近ETF执行，详细保留策略见[执行日志实现](../docs/implementation/TASK_CENTER.md#worker-execution-logs)。

`dotnet run --project tests/CRS.Tests.Wpf -c Release --no-build -- --execution-log-ui artifacts/execution-log-ui/log.png` 使用合成管道验证实际行双击、模态窗口、刷新、北京时间、记录清理与会话取消。已安装服务只读查询可用 `dotnet run --project tests/CRS.Tests.Background -c Release --no-build -- --execution-probe`，不触发新任务。服务的7项新增日志检查并入原65项回归，共72项，仍需显式HeartbeatOnly隔离包。边界见[执行日志实现](../docs/implementation/TASK_CENTER.md#worker-execution-logs)。

## 2026-10-16并发及维护增量

先完整Release构建，再生成新的HeartbeatOnly包。完整Background套件包含查询隔离、升级启动、权限、阶段日志及调度检查；当前数量及最终日志见[本轮整改记录](../docs/implementation/ARCHITECTURE_IMPLEMENTATION.md#arch-remediation)，前文65/72项为历史批次。

```powershell
# 22项真实Quartz调度检查：不需要已安装服务，不请求真实来源。
dotnet run --project tests/CRS.Tests.Background -c Release --no-build -- --scheduling-only
# 23项隔离文件维护检查及C#启动互操作。
./tests/Test-WorkerMaintenance.ps1 -CheckStartupInterop
# 管理员专用：唯一命名的LocalService测试服务，复用生产事务模块。
./tests/Test-WorkerScmUpgrade.ps1 -PackageDirectory artifacts/worker-new-heartbeat
```

SCM检查需要管理员令牌、创建服务和私有ACL权限，只创建`CRSWorkerUpgradeTest<GUID>`测试服务并在finally移除注册，保留隔离证据；不升级或停止正式服务。测试发行使用同一构建的两份版本清单，不能替代真实插件Schema兼容矩阵。受限环境完整管道/ACL回归须在获准的正常Windows令牌下执行，不放宽生产ACL。并发配置、会话安全并行声明及健康等待指标见[当前架构](../docs/architecture/CURRENT_ARCHITECTURE.md)。

## 设置窗口分类导航

`dotnet run --project tests/CRS.Tests.Wpf --no-build -- --settings-ui artifacts/settings-redesigned` 渲染真实窗口，验证两级树选择、分类关键词搜索/空结果、草稿保留、最小尺寸保存区和锁定凭证清理。使用隔离设置与保险库替身，不保存个人配置、不发送邮件。布局与新增分类约定见[设置导航实现](../docs/implementation/DESKTOP_UI.md#settings-navigation)。

## 减持预警历史研究回放（2026-10-19追加）

2026-10-20新增`--monitor-audit-live`、`--monitor-backfill-live yyyy-MM-dd yyyy-MM-dd`、`--monitor-backfill-status`和`--monitor-apply-reviewed-metadata 清单路径`，分别用于真实服务只读核验、提交官方历史补采、读取原补采命令回执/执行记录、应用已逐项核验的官方原件口径。补采提交和口径应用会写入后台；口径应用先检查外发渠道和期初/期末交易所份额，下载哈希不符立即停止，缺事实或份额范围不符保留待核查。详见[核验记录](../docs/implementation/WORKER_RUNTIME.md#monitor-readiness)。完整回归及`--exit-alerts`包含12项原件范围、日历依赖、执行中SQL中断和取消恢复检查；回填不计入20日连续采集。

以下命令通过`tests/Plugin/CRS.Tests.NationalTeamWatch`的Release构建运行。`--exit-alert-replay-checks`验证14项合成规则及文件复算；同时包含在完整ETF回归与`--exit-alerts`中。

```powershell
dotnet run --project tests/Plugin/CRS.Tests.NationalTeamWatch -c Release --no-build -- --exit-alert-replay-checks
dotnet run --project tests/Plugin/CRS.Tests.NationalTeamWatch -c Release --no-build -- --exit-alert-replay inputs.json artifacts/replay-restored
dotnet run --project tests/Plugin/CRS.Tests.NationalTeamWatch -c Release --no-build -- --exit-alert-replay-installed 2025-09-30 2026-06-30 artifacts/replay-real
```

前两项不需要正式服务；第三项只读当前启用池、规则、已接受份额、日历覆盖及机构证据，要求正式服务查询可用。导出`report.md`、`report.json`、`inputs.json`；服务快照另附`evidence.json`原件哈希/来源/修订。所有回放均为事后研究且时效`NotProven`，不发信、不补采、不审核。当前池不是历史无偏样本；无数据或无可计算窗口不能被解读为未发生异常。2026-10-19用户授权清理旧后台数据后，服务及预警IPC已恢复；旧历史需重新采集和核验，不能把新库可查询视为历史回测通过。


### 2026-10-20架构续验

证据与命令见[架构整改续记](../docs/implementation/ARCHITECTURE_IMPLEMENTATION.md#architecture-remediation-continued)。`CRS.Tests.Infrastructure --performance-only`包含类型化手工账户/事件/净值/覆盖确认与拒绝输入无写入检查；`CRS.Tests.Wpf`包含表单映射及用例错误呈现。`ScopedEvidenceChecks`验证查询无写、巡检幂等及事务故障回滚。宿主可靠性回归使用`Publish-BackgroundService.ps1 -HeartbeatOnly`生成的隔离包；ETF服务化使用完整双入口包，不能混用无上下文宿主夹具。

监控`--monitor-summary-live`仅回读逐证券250/20日验收，保存`current-acceptance.json`。状态查询限流/繁忙只在总期限内重读，不生成补采命令，失败不覆盖最终报告。


`CRS.Tests.NationalTeamWatch --business-contracts`在隔离目录验证业务V1默认/显式、可选新字段、缺字段/重复属性、UTF-8超限、未知版本拒绝、旧服务响应、真实管道客户端错误呈现和未知市场Schema拒绝。也已纳入默认ETF回归。它不操作已安装服务；生产部署与旧发行升级矩阵另外验收。


`CRS.Tests.Background --lifecycle-only`在隔离目录验证插件四阶段超时、禁止失控后清理、健康与分派拒绝、诊断异常、迟到结果及真实子进程退出。`--lifecycle-exit-child`仅供该夹具创建的测试子进程使用，不操作SCM。该专项已纳入后台默认回归。

品牌仅需预览时，可指定完整项目`src/Desktop/CRS.Desktop.Wpf/CRS.Desktop.Wpf.csproj`及参数`--smoke-test --brand-icons --image <绝对PNG路径>`，只用合成隔离保险库输出主窗口与身份验证页。不要用该预览声称全部财务/设置回归通过。


`CRS.Tests.Infrastructure --broker-source-facts`验证共享来源的确定性、实际同步回调、未知字段/位置保留、取消及结构拒绝；也包含在`--performance-only`。`--compare-ibkr-before <工作前受信Infrastructure程序集绝对路径>`用于本次变化前后技术比较，不是独立金额签认，不纳入需要旧二进制的常规CI。既有金融冻结JSON不自动更新。


### 宿主共享来源预算（ARCH-209）

`dotnet run --project tests/CRS.Tests.WorkerEtf/CRS.Tests.WorkerEtf.csproj -c Release -- --source-budget`：隔离SQLCipher与固定HTTP，验证跨插件共享、域名归并、FIFO/容量/取消、Retry-After、重启恢复、旧策略预合并、存储故障锁定、真实请求间隔及健康字段。配合既有`--source-policy`检查保留原网关行为；不访问官网，不操作安装服务。不能替代长期容量与真实升级/断电验收。


`--source-budget`还覆盖来源存储故障后的重复健康查询、失败关闭与启动校验。`dotnet run --project tests/CRS.Tests.WorkerEtf/CRS.Tests.WorkerEtf.csproj -c Release -- --source-budget-soak 90`运行90秒真实时间负载（可选60～600秒），固定120个消费者/8个插件，不访问网络；检查持续容量、来源故障、三秒间隔、排空和重启冷却。成功摘要写入`artifacts/source-budgets-soak-90s.json`，与本次退出码/日志一起使用，不能拿旧摘要冒充失败运行已通过，也不能替代跨日负载或真实升级验收。


`CRS.Tests.Infrastructure --broker-provenance`验证实际读取/投影版本、原件与数据摘要绑定、历史冻结/指纹、事务回滚、备份恢复、设置1读取/写2、旧历史签名兼容及重复导入不补旧版本；纳入`--performance-only`。不重新生成金融冻结期望值。

`CRS.Tests.Background --source-budget-process <已验证宿主开发包目录>`在隔离目录启动自有真实Worker与两个插件，通过持久命令模拟429，跟踪本次RequestId/ExecutionId完成态，再强杀/重启核验来源期限、跨插件阻断、另一来源及原密钥。需要正常Windows ACL/DPAPI/管道权限，不操作安装服务，不访问网络。它是进程崩溃验收，不是SCM、真实源站或物理断电验收。

数据库替换边界：`CRS.Tests.WorkerEtf --source-budget`现含7项存储端口替换/生命周期检查与原SQLCipher专项，合计63项；内存替身只验证策略解耦，不验证其他数据库持久性。`Verify-Architecture.ps1`禁止来源预算规则和端口暴露数据库实现，设计约束见 `docs/architecture/DATABASE_PORTABILITY.md`。

`CRS.Tests.Background --task-storage-boundary`：任务仓储真实SQLCipher事务/读取故障12项，加IO及通用数据库异常的宿主保护18项，合计30项；全部隔离运行，不需安装服务发行目录。此入口验证异常/原子性边界，不代表已支持第二数据库。

可插拔数据库：`CRS.Tests.Infrastructure --vault-providers`及`CRS.Tests.WorkerEtf --storage-providers`各10项，验证未知/重复类型拒绝、配置与自定义注册接线。替身注册转发现有SQLCipher，不是第二数据库验收。配置样例 `config/storage-providers.example.json`；默认无配置仍为SQLCipher。

ARCH-208税务版本审计：`CRS.Tests.Infrastructure --tax-provenance`验证实际IBKR来源/税务投影版本、原件/批次绑定、年度/期初报告、持久化/冻结、无原件重放、修改/剥除拒绝、旧形态未知、底稿、年度汇总及加密备份恢复；也纳入默认Infrastructure回归。版本信息随现有结果JSON保存，不新增数据库提供方依赖；不代表独立税额Golden验收。

富途税务版本：`CRS.Tests.Infrastructure --futu-tax-provenance`共16项，亦纳入默认完整回归；`--compare-futu-tax-before <旧Infrastructure.dll>`增加三种输入组合的旧构建逐字段对照，共19项。采用合成Excel/PDF/交易夹具和真实隔离SQLCipher库，旧形态保持未知，不代表独立金额Golden。
`CRS.Tests.Background --notifications` 覆盖公共邮件与钉钉/个人微信HTTP适配器：DPAPI、修订冲突、签名、纯文本、明确拒绝、未知结果、UTF8上限、管理员配置隔离，全部使用假传输，不外发。`CRS.Tests.Wpf --settings-ui <隔离截图目录>` 同时渲染钉钉/个人微信设置页，验证搜索、草稿与锁定清理。
`--broker-provenance` 另含12项冻结投影比对：真实加密历史只读、变化字段、增删、行序、缺失版本、不同原件、篡改/重复身份及取消。`CRS.Tests.WorkerEtf --source-policy` 在既有20项后运行13项旧策略库故障恢复检查，仅用隔离库和网络替身。
`CRS.Tests.Background --storage-startup` 使用独立加密库验证新建、无变更重开、摘要回填、相同时间排序、旧时间归一、错误密钥和未来版本保护。内存汇率适配器验证不创建数据库文件的导入及读取。600 条合成历史、同连接热缓存的摘要 SQL 中位耗时只用于比较语句，不等于服务启动时间。完整性与原子性另见 `--task-storage-boundary`，实机分段解释见[存储提供方](../docs/implementation/ARCHITECTURE_IMPLEMENTATION.md#worker-storage-provider)。

`CRS.Tests.Background --ipc-boundaries` 覆盖11项真实隔离管道边界；`--ipc-compatibility <包>` / `--plugin-package-compatibility <包>` 分别核验通信与同包插件。交叉验证使用 `--plugin-package-compatibility <宿主包目录> <插件包目录>`，从第二个完整 Worker 发行目录同时读取插件和信任清单。两代包应交换顺序各执行一次，使用隔离数据库，不改写正式服务。`Verify-WorkerBinaryCompatibility.ps1` 比较旧/新契约及IPC公开接口。`CRS.Tests.WorkerEtf --overview-query-plan` 验证覆盖索引、结果一致和原件损坏拒绝；`--installed-refresh-probe` 仅只读核验真实概览/配置/历史/成交统计。`CRS.Tests.Wpf --shell-brand-preview <目录>` 脱离窗口生命周期渲染主窗口品牌区，检查新单行布局的展开/收起点击、插件页面偏移、图文可见性和 1280/1040 宽度，保存两种状态的 PNG；无插件启动。真正的标题栏鼠标命中、拖拽和高 DPI 仍须在 Windows 实机验证。
`CRS.Tests.WorkerEtf --startup-ui` 验证真实插件会话启动不等待数据、页面首次刷新去重、受控慢查询超过15秒、失败提示与重试。`--ipc-boundaries`已增至12项，补充等待响应期间的调用方取消。
`CRS.Tests.PluginHost --load-probe <Plugins目录> [--host-assemblies <桌面输出目录>]` 用真实PluginRuntime校验信任清单、依赖、入口、会话和页面构造/布局；可预载桌面通信依赖以排查默认上下文冲突。使用新建隔离存储，不读取真实保险库，不显示窗口、不触发页面Loaded或后台查询，不能替代数据刷新验收。
`CRS.Tests.WorkerEtf --initial-directory`验证24只初始化目录、重建、保留用户配置和缺事实保持空值；`--startup-ui`现含9项，增加慢概览不阻塞清单和失败不清空清单。`--raw-batch`验证每次重新核验、缺失/篡改和取消；`--raw-read-profile <原件目录>`只读A/B对比旧串行和新批校验，输出数量、时间和结果一致性。`--installed-directory-probe`只读核对实际后台的内置目录缺项数。

成交日志/查询取消：`CRS.Tests.Wpf --market-log`检查旧历史缺失计数、新收到/复用计数和ETF计数兼容；`CRS.Tests.WorkerEtf --cooling-progress`验证真实插件进度进入加密任务仓储、分类计数持久化及缺失/负数拒绝。`--raw-batch`另含正在等待的异步文件读取取消、句柄释放和I/O失败不返回部分结果；`--market-query-reliability`验证真实仓储查询取消释放门槛后采集继续、成交证据扫描范围、完整巡检仍发现无关损坏以及整页只读事务不抢占写锁。全部为隔离数据，不代表正式服务未发生中断。`CRS.Tests.Background --lifecycle-only`另检查操作级诊断、耗时及URL/参数拒绝，保留原有失控退出回归。

`CRS.Tests.WorkerEtf --installed-dashboard-probe`只读调用正式主页面的整页分页查询，输出概览/历史/成交行数、总时间，并要求查询前后健康Running及同一进程；失败输出Unavailable/分类，不把失败解释成空集合。繁忙时可能超时，不代表采集已中断。

## 2026-10-23架构四项整改专项

当前Release构建后可分别运行Infrastructure的--calculation-commit、NationalTeamWatch的--read-isolation、Background的--supervised-plugins与--storage-growth。均使用合成资料和隔离目录；storage-growth会创建101000个空文件，需预留目录容量和测试时间。受限环境将TEMP/TMP指向工作区独立artifacts目录。监督专项使用真实子进程、Job Object和持久回执，不操作已安装服务。范围见[实施记录](../docs/implementation/ARCHITECTURE_IMPLEMENTATION.md#arch-optimization)。

2026-11-05巡检CPU预算：`CRS.Tests.Background --storage-scan-budget` 用1000个真实NTFS文件对比同步与默认分批巡检的CPU/工作/休息时间，验证相同覆盖、嵌套受保护文件越权拒绝、轮后休息、取消、完整扫描中与轮间休息时的关键权限复核。`--storage-security <HeartbeatOnly包>` 单独运行真实ACL、链接和宿主故障退出回归。`--storage-growth` 保留十万项完整覆盖与预警验证，显式使用无休息预算以免将容量回归变成长时间CPU预算测试；它不用于证明默认限速效果。生产数据和已安装服务不参与这些测试。

架构续项验证：CRS.Tests.NationalTeamWatch --repository-contracts 检查必需方法无默认实现与启动能力门禁；CRS.Tests.WorkerEtf --storage-providers 包含正式会话拒绝残缺提供方。应用默认回归含北京时间年度跨年边界；CRS.Tests.Background --recovery-export-persistence 使用真实 SQLCipher 和自有子进程，检查持久重放索引、故障关闭及三个阶段强杀。它不是生产导出入口，也不代表跨机恢复验收。详见[实施记录](../docs/implementation/ARCHITECTURE_IMPLEMENTATION.md#arch-followup)。

`CRS.Tests.Background --cold-snapshot-export` 使用隔离的 Windows ACL、DPAPI 及合成业务库，验证停写租约、SQLite 日志阻断、发行与原件核对、登录配置清除、持久防重放，以及确认后才发布兼容 Linux 验包格式的本机包。测试账号需能在临时目录设置和核验私有 ACL。实际 Linux 安装与重启由 Ubuntu 试运行验收覆盖。
行业公布PE独立检查：`dotnet run --project tests/Plugin/CRS.Tests.IndustryPe -c Release -- --output artifacts/industry-pe-checks-20261025`，覆盖严格解析、加密修订/知识时点、双回执、取消、原件健康和来源持久冷却；使用合成及隔离资料，不代表正式数据或机会有效性验收。

工行真实原件隔离检查：`dotnet run --project tests/Plugin/CRS.Tests.NationalTeamWatch -c Release -- --icbc-golden artifacts/national-team-equity-expansion-20261025`，要求原件摘要匹配，7项覆盖A/H股、简称、未知投资目的、重启回读及严格大文件额度。正式回执另见[股票扩展证据](../docs/implementation/NATIONAL_TEAM_EQUITY.md#national-team-equity-expansion)，隔离测试不能代替实机验收。

指数事实链本地原件检查：`dotnet run --project tests/Plugin/CRS.Tests.IndexResearch -c Release -- --source artifacts/national-team-index-research-20261025/source --output artifacts/national-team-index-research-20261025/isolated`。冻结原件配合显式测试时钟、日历、密钥和合成许可，覆盖解析、金融证明、修订/双回执、取消及来源默认拒绝。`CRS.Tests.SectorUi --index <ui-replay-report.json> <截图路径>`验证11条非空曲线、受理/待审/终态、改日期取消和来源未获准按钮；`CRS.Tests.WorkerEtf --index-pipe <完整候选包> <原件目录> <不存在的输出目录>`验证完整宿主/监督进程/管道，不访问正式服务或互联网。真实原件暂不提交/上传CI；远端只构建新专项，不能将其称为黄金样本运行成功。开放门槛见[指数实施记录](../docs/implementation/NATIONAL_TEAM_MARKET_RESEARCH.md#national-team-index-series)。

农行原件隔离：`CRS.Tests.NationalTeamWatch --abc-golden artifacts/national-team-abc-research-20261025`验证10项固定原件、A股口径、表决权不改股数、损坏回滚和重启边界。`--abc-read-live <目录>`仅查询，`--abc-review-live <目录>`会以稳定请求逐账户正式审核，不可当成普通测试运行。`CRS.Tests.SectorUi --index-installed <起日> <止日> <截图>`仅核验正式未配置新来源许可、无指数事实时的缺口和按钮状态，隐藏空图默认零刻度；有真实已核资料后应采用相应的新验收预期。

`CRS.Tests.NationalTeamWatch --cnd-comparison-golden artifacts/national-team-comparison-research-20261025`使用逐页核对的建发两期原件和正式只读摘录，验证未进前十不补零、原文增减算术及未经可比审核不输出差额。它不新增正式前期、不伪造SSE历史JSON，也不批准真实期间交易比较，见[比较缺口](../docs/implementation/NATIONAL_TEAM_EVIDENCE.md#national-team-period-comparison)。

ETF超时性能专项：`CRS.Tests.WorkerEtf --adaptive-query-pages`验证V1新旧分页、46KB缩页、同快照并发写入隔离、连续游标/总行数及异常释放；`--raw-batch`验证默认8并发的完整原件校验、取消和新损坏；`--query-cancellation`及`--market-query-reliability`沿用真实隔离管道/仓储取消与采集继续检查。`--raw-parallel-profile <公开原件目录>`仅只读比较4/8/16并发完整核验；`--query-performance-live <不存在的目录>`通过正式后台测三次整页、510300历史/证据，失败也记录健康与PID，每页记录行数/逻辑字节/耗时，未受控的操作系统缓存不称严格冷盘。两项live/profile测量不在CI运行，不读取密钥或修改金融事实。见[性能实施记录](../docs/implementation/QUERY_PERFORMANCE.md#etf-query-timeout-performance)。

`--market-query-reliability`另含应用写门槛阻塞反例：真实加密仓储写用例尚未提交时独立读取可完成，提交后新读取可见；关闭等待在途读取，取消后释放，已关闭不再接收新查询。该检查针对读取准入与生命周期，不等同正式规模的延迟承诺。

`--raw-batch`还验证同一原件库跨巡检/查询共享默认八句柄、查询等待优先及每八次让后台前进一次；取消等待不打开原件，取消在途读取释放文件及额度。`--adaptive-query-pages`包含取消快照清理等待本地在途查询超过两秒的反例；清理排队期限与网络期限分开，产品查询期限保持不变。

历史PDF独立登记：默认国家队回归包含6项无需原件的目录/拒绝合同；`CRS.Tests.NationalTeamWatch --historical-pdf-checks <真实年报PDF>`核验32项真实原件和隔离事务失败边界。`CRS.Tests.WorkerEtf --historical-command-checks`检查11项稳定请求/重开客户端/双回执边界（隔离控制器，已加入CI配置，未声称远端执行）。`--historical-pipe <完整候选包> <原PDF> <不存在的输出目录>`用独立宿主、监督进程和真实管道回放公开原件，并渲染WPF登记/回查界面；源站、正式数据不参与。`--historical-live <目录>`会显式提交真实来源登记，先保存稳定请求；`--historical-status-live <原目录>`仅沿原ID回查，不能当普通测试运行。见[口径和验收边界](../docs/implementation/NATIONAL_TEAM_EVIDENCE.md#national-team-historical-pdf)。

`CRS.Tests.WorkerEtf --equity-read-live <SSE或SZSE> <六位代码> <不存在的目录>`只读冻结指定证券候选/完整披露/历次事件/报告目录及待处理检索，不提交任务或登记持仓；同一健康PID后才生成完整取证凭据。`CRS.Tests.NationalTeamWatch --dashboard-profile-checks`检查5项诊断结果一致、新损坏和读取中取消；`CRS.Tests.WorkerEtf --dashboard-profile-live <不存在的目录>`仅在新后台支持时采样有限阶段，失败保存Unavailable与前后健康。见[分段口径](../docs/implementation/QUERY_PERFORMANCE.md#etf-query-stage-profile)，不能把单次结果当性能验收或把准入/投影混合时间叫纯磁盘/IPC耗时。

`CRS.Tests.NationalTeamWatch --dashboard-batch-checks`验证7项有界批量SQL、跨市场身份、停用/缺失/待审与取消边界。`CRS.Tests.WorkerEtf --query-performance-live-load <不存在的目录>`最多等待六分钟，实际观察国家队至少两个在途任务才采样并保存任务句柄；不提交任务制造负载，超时仍是观测未满足。

`CRS.Tests.Background --runner-diagnostic-cancel`以真实隔离子进程验证8项慢诊断、取消确认、同PID后台作业、来源额度归还及诊断熔断/停止边界；不操作正式SCM、不注入正式日志延迟。见[真实事故与修正证据](../docs/implementation/QUERY_PERFORMANCE.md#etf-runner-diagnostic-cancellation)。旧实现失败与新实现通过须分开保留，不能替代正式安装和在途作业核验。

`CRS.Tests.WorkerEtf --query-cancel-live <不存在的目录>`只读等待两项自然在途作业，取消本客户端尚未返回的整页查询，并在两分钟内回查原执行ID；未结束或非Succeeded都保留Unconfirmed。插件PID需另用独立进程快照核对，不能用主服务健康替代，也不把客户端取消等同于所有服务端工作已确认取消。该入口不提交或重试后台采集。

`CRS.Tests.NationalTeamWatch --gongniu-golden <原件目录>`读取固定SSE原件与发行人162页PDF做8项隔离核验；`--gongniu-read-live <目录>`只回读正式状态，`--gongniu-review-live <目录>`会按已核PDF审核两个具名账户，先保存请求并回查原句柄，仅UnknownRequest才以同ID提交。正式审核必须待支持精确来源的包Committed及独立保留核验，投资性质Unknown、期间变化null。来源及页码见[公牛披露记录](../docs/implementation/NATIONAL_TEAM_EVIDENCE.md#national-team-gongniu-disclosure)；普通CDN路径和官网网页未获准作为原件，官网/CDN共享冷却由source-budget/source-policy专项覆盖。

## NationalTeam 分层重构续项（2026-10-26）

2026-10-27文档与顶栏：Infrastructure的`--excel-documents`验证共用XLS/XLSX读写；`--compare-excel-before <旧Infrastructure程序集>`按单元格/格式对照，`--compare-futu-tax-before <旧程序集>`复验券商输入。WPF的`--compact-navigation <截图目录>`验证顶栏移交和清理，SectorUi的`--navigation`验证工作台按需导航，PluginRecovery的`--workspace-visual-preview <目录>`输出紧凑工作台及布局测量。两份实施记录：[Excel归层](../docs/implementation/DOCUMENTS.md)、[紧凑顶栏](../docs/implementation/DESKTOP_UI.md#national-team-compact-header)。

先构建，再运行 `--bounded-content`（8项容量/取消负例）、`--common-time`（公共时间语义）及 `--etf-loading`；完整NationalTeam默认回归和 `--exit-alerts` 覆盖持久存储、回滚、重启、修订与投递。`Verify-NationalTeamFeatureLayout.ps1` 检查按功能端口及独立持股/预警模块，禁止旧宽接口和SQL回流。环境和最终结果见[重构记录](../docs/implementation/NATIONAL_TEAM_ARCHITECTURE.md#national-team-modular-refactor)。

`CRS.Tests.NationalTeamWatch --acceptance-batch-checks`在真实隔离普通SQLite库验证超过128证券的批量验收、同次原件去重、跨请求重新核验、跨市场同代码、最新阶段/独立尝试、额外阶段原件、取消及损坏失败关闭。诊断JSON保存在该次隔离目录并打印路径；不使用磁盘耗时断言替代正式性能。`--exit-alerts`另经真实插件入口验证`acceptance-profile`与正常验收结果一致且不投递通知。两者不操作已安装Worker，也不证明正式总览超时已关闭。

模块注册、批量及异步研究客户端统一由现有`--business-contracts`覆盖：原25项任务保留，新增沪深两项手动原件采集后共27项；仅批量能力的旧后台24只ETF两次往返，声明异步能力时先提交批量作业、凭冻结快照读取并释放，两种路径均拒绝缺行、重复、日期、池指纹和版本失败，不降级逐只请求。研究提交幂等、固定分母、参数绑定、两项额度、重复释放、失败及重启失效；真实测试管道验证客户端取消只释放原作业、本地队列满返回可展示的繁忙错误及取消后短读恢复。`--shared-read-admission`同时验证公共有界队列的满额、等待预算、取消竞争及多租约排空。`--snapshot-verification <独立新目录>`验证只读事务内原件复用，不在写入/通知或跨查询保留结果。默认NationalTeam回归包含上述业务/原件专项。

`CRS.Tests.Background --query-workloads`在进程内及真实Runner分别验证同插件短读/研究读并行、独立并发和等待预算、排队取消、后续恢复以及维护取消并排空异步研究。`CRS.Tests.WorkerEtf --market-query-reliability`以实际文件读取阻塞验证研究读期间短配置读、写入、采集及取消隔离。`CRS.Tests.NationalTeamWatch --read-isolation`当前28条通过，另覆盖采集自身的成交前后核验和历史缺口读验暂停时写入仍提交、取消不返回部分成功及恢复；一万条以上范围外修订不阻断缺口投影，待审/Q15语义保留。该入口已在默认回归及Windows CI中，未声称远端CI已执行。当前实现、候选包和正式服务证据统一见[当前架构状态](../docs/architecture/ARCHITECTURE_STATUS.md)，这些隔离测试不代替正式资料验收。

`CRS.Tests.Background --runner-failures <不存在的目录>`验证公共准入异常实际跨加载/Runner边界、固定错误白名单、研究容量PluginBusy、原命令自然30秒退避后一次写入、同PID及Common字节不符拒绝；合成包同时包含Common，不能靠缺失依赖绕过真实重复加载。当前39项含InputsChanged退避，不触发正式服务或真实通知。`--read-isolation`及默认NationalTeam回归新增写门槛占用时巡检仍捕获只读依赖、核验原件、取消不影响原写入和恢复检查。源码、反例、候选及安装状态分别见[模块续项](../docs/implementation/NATIONAL_TEAM_ARCHITECTURE.md#national-team-modular-refactor)与唯一状态索引。

`CRS.Tests.NationalTeamWatch --prepared-alert-evaluation <不存在目录>`及默认回归当前34项，验证旧新评价九张表一致、Windows原件稳定锁、同库/其它连接变更拒绝、三次持续变更后退避、并发写入、取消、尾部提交故障、跨库/重复提交拒绝、6000份文件规模及句柄排空。正式耗时回执区分准备总时间、持有单写名额及提交体，跳过评价不用于提交耗时证明。`CRS.Tests.WorkerEtf --fixture-execution-history <本套件GUID临时目录/service> <新JSON>`仅在已结束的合成夹具上取得独占租约、验证ACL并只读调度回执，硬性拒绝正式路径，不创建新密钥；用于保留失败原因，不替代正式IPC验收。准备/短提交及采集解耦见上述模块续项，内存/句柄上限明确失败关闭，不截断金融结果。

`CRS.Tests.NationalTeamWatch --collection-commit`当前18条，包含份额提交前原件暂停时配置仍能保存、启用池变化重算、原始/规范化文件锁、取消、其它连接持续池变更三次退避、无关写入不触发重算、并行新增原件及损坏/同哈希修复、下载后读预算超限保存中断及恢复、跨库/伪造/重复能力、旧耗时保持未知和可取消重复保存。现有`--read-isolation`、默认回归及对应Windows CI入口均包含该专项，不新增重复工作流或正式采集。提交体仍复核当前库原完整范围及期间新增引用，逐页事务和未完成/失败语义保留；源码、候选与正式安装证据分别验收。


## 国家队公开研究存储与连接所有权

正式ETF资料取证复用`CRS.Tests.NationalTeamWatch`：`--etf-report-coverage-live <新目录>`只读配置池的目录、登记原件、候选状态及已核验持仓，不可用保留null；`--etf-report-sync-live <SSE或SZSE> <代码> <目录>`显式检索2025-01-01至首次请求当日的公告，`--etf-document-live <市场> <代码> <正式目录URL> <目录>`显式登记原件并读取待审候选。后两者会写正式公开研究资料，不能当普通回归；同名`--etf-report-status-live`和`--etf-document-status-live`沿原参数/目录只回查。先保存稳定ID，不覆盖身份，不审核持仓或发送通知；同一RunNow任务须串行，AlreadyRunning不代表该证券已受理，来源失败保留冷却。见[当前架构状态](../docs/architecture/ARCHITECTURE_STATUS.md)。

`--etf-document-recovery`复用预警后台专项的28项检查，验证连接/超时/来源冷却/排队、实际HTTP适配器403、取消、无效原件与同命令恢复；默认国家队回归、既有`--exit-alerts`及其CI步骤均包含，不新增测试工作流。`CRS.Tests.WorkerEtf --etf-holder-recovery-pipe <完整候选包> <510300已保存年报目录> <新目录>`沿实际宿主、监督Runner、加密命令库和公开研究普通SQLite验证一次合成来源排队失败，重启后保留原请求和NotBefore，真实等待至少30秒后恢复。它使用本机保存的公开PDF和合成HTTP，不联网、不安装、不缩短生产预算，也不批准金融事实；不能替代正式服务来源可用性验收。

`--etf-document-collection`当前36项，验证按市场的手动采集声明、来源和参数校验、取消、登记与待评价标记同事务、命令绑定及会话重建复用，并用真实测试管道复现同一客户端等待沪市时仍能保存设置和登记深市。`CRS.Tests.Background --command-tracker`的10项无网络检查覆盖跨任务隔离、原ID重试、同任务互斥、容量和迟到回执。`CRS.Tests.WorkerEtf --etf-document-isolation-pipe <完整候选包> <510300原件目录> <159919原件目录> <新目录>`进一步验证来源延期与已提交但未回执两个窗口的实际宿主重启；不连接或安装正式服务。新版`--etf-document-live`为新请求协商`etf-document-collection-v1`，缺能力明确拒绝；已有请求文件仍保留其旧入口、ID和参数，禁止转换旧Pending来绕过等待。

`--etf-evidence-ownership <旧发行Jobs程序集> <不存在的目录>`通过隔离加载旧发行，对照新旧表结构、登记、审核、命令、来源失效、原ID恢复及待评价故障的整事务回滚，22项通过后直接用新代码重开旧库复查；不连接正式库或发送通知。默认国家队回归包含新实现自身10项，不要求CI额外准备旧发行。分层检查另外拒绝预警Store直接查询或初始化ETF证据四张表，窄端口转发不允许SQL回流。正式状态只以[唯一架构索引](../docs/architecture/ARCHITECTURE_STATUS.md)为准。

`--etf-holder-golden <510050三份原件目录>`复用已有持有人候选入口，读取`510050-2024.pdf`、`510050-2025.pdf`和`510050-2026-interim.pdf`；独立视觉金样保存在`tests/fixtures/national-team/etf-holders-510050-20261030.json`，核对22行、跨页续表、公告日期、损坏、证券/URL错配、取消及中报未披露。默认回归含新版本/状态合同的真实管道检查，不要求CI取得远端PDF。`CRS.Tests.WorkerEtf --etf-holder-china50-pipe <完整候选包> <原件目录> <新目录>`经实际宿主/Runner验证三份原件及同ID重放；仅替换HTTP为公开副本，既不安装服务，也不批准持仓。源码及正式取证范围见本轮凭据（本地验收产物：`artifacts/china50-holders-20261031/source-acceptance.json`，未纳入 Git 仓库）。

`--application-boundaries`现含20项，额外检查ETF原件/口径/具名持仓的仓储和远程合同归属、预警用例不持有候选解析器，以及ETF页面不注入预警接口。源码中新增或修改的关键说明使用中文，注释应交代业务口径、授权、事务、取消和恢复条件。2026-10-30全src目录623份C#源码的文件级中文说明清点、87份旧文件及14处流程注释的逐字节还原核验见注释凭据（本地验收产物：`artifacts/chinese-comments-20261030/acceptance.json`，未纳入 Git 仓库）；该核验仅证明注释阶段未改原代码，不替代同期功能接口迁移的业务回归。

本次端口归层候选的实际进程28项及旧入口20项恢复通过后，按既有授权正式保全安装；正式回读另逐项比较原件和候选内容，并核对升级前已成功的沪市原请求仍保留同一执行绑定。见本次正式凭据（本地验收产物：`artifacts/etf-evidence-ports-20261030/acceptance.json`，未纳入 Git 仓库），当前发行及未关闭门槛仍只由上述架构索引汇总。

评价准备专项当前36项，新增在真实原件读暂停时采集配置仍能读取的两条反例，分别验证准备取消与版本变更后重算。评价准备读的独立1项名额、1项等待及2秒准入随应用统一排空，采集读预算与全局任务8并发保留。离线迁移工作副本名缩短，为原生SQLite回滚/主日志后缀预留路径空间；全部原长目录迁移和篡改用例保留，不以缩短测试目录或放宽超时通过回归。

`CRS.Tests.NationalTeamWatch --public-storage`验证普通SQLite文件/快照、无密码读取、只读写入拒绝、连接释放、旧加密库保留式离线导出、错误密钥/占用/已有目标拒绝、来源退避保留以及真实隔离子进程崩溃遗留WAL的恢复。`--public-storage-wal-fixture`仅供该专项创建并强制结束合成子进程，不连接正式服务。默认回归及CI包含专项。原市场库测试连接已同步去除密码；收入/报税保险库及Worker管理存储测试保持原加密边界。完整实现及迁移发布限制见[ETF存储拆分](../docs/implementation/NATIONAL_TEAM_ARCHITECTURE.md#national-team-etf-storage-boundary)。

`CRS.Tests.NationalTeamWatch --application-boundaries`检查客户端合同全部要求显式实现、八组后台用例不实现界面合同、初始化前/关闭后拒绝读写、重复初始化与取消、必需能力缺失时释放连接。默认回归及CI包含专项；旧`EtfWorkspace`已删除，WPF合成夹具通过测试专用端口转发实际用例，未配置能力明确拒绝。并发读取、完整性核验和47项独立后台检查继续验证真实执行行为，见[应用边界](../docs/implementation/NATIONAL_TEAM_ARCHITECTURE.md#national-team-application-boundary)。

`CRS.Tests.NationalTeamWatch --nav-workspace`验证NAV与份额研究的同一只读快照、1/5/20窗口、缺失/损坏/待审更正、完整JSON块、真实后台分页及证券与日期身份。独立NAV桌面页面已于2026-11-05移除，后台研究能力保留。`CRS.Tests.WorkerEtf <完整后台包>`增加真实Runner的NAV研究读取；完整冻结输入可做数学复算，仍不是原件现场验收、具名机构成交或模型有效性证明。见[NAV工作区](../docs/implementation/NATIONAL_TEAM_NAV.md#national-team-nav-workspace)。
后台完整清理任务：`CRS.Tests.Background --cleanup-tasks` 验证快速受理、重复提交、任务/通知持久化、服务重启中断识别、Queued继续执行、落盘中途退出后的原编号重试，以及只读审计不修改任务。`CRS.Tests.Wpf --cleanup-task-model` 验证提交即返回、前台重建读取通知、已读确认、未知数量与响应丢失重试；`--cleanup-task-ui <目录>` 渲染设置仅提交入口及主窗口提醒。原 `--data-cleanup-progress-ui` 是此新界面专项的兼容别名，不再渲染旧进度页面。此前手动预览/等待专项仅验证兼容API，当前设置不再暴露该流程。见[后台任务交付](../docs/validation/DATA_CLEANUP_BACKGROUND_TASKS_20261106.md)。

清理任务可见性：`--task-activity-checks` 验证清理排队、扫描/核验、删除、完成和失联状态与插件任务的合并；`--shell-status-checks` 验证底栏仅显示运行/等待、同一快照去重及未知数量；`--task-center-refresh-checks` 验证慢历史不阻挡采样、去重反例与失败后撤回旧等待数。`--cleanup-task-ui <目录>` 另覆盖实际主窗体底栏、任务中心清理行及完成撤回，输出6张合成截图。`--cleanup-task-status-probe` 仅通过现有管理员IPC读取已安装后台的摘要、健康及当前任务，输出桌面合并后的状态；不会提交任务、确认通知或操作正式文件。见[清理任务显示验收](../docs/validation/CLEANUP_TASK_CENTER_20261106.md)。

任务详情启停：`--schedule-editor-checks` 使用隔离管道验证禁用状态、固定任务/修订、启停后保存频率、草稿保留、权限及冲突、响应丢失确认和会话关闭；`--schedule-editor-ui <目录>` 在620/720 DIP渲染已启用/已禁用及操作按钮，共4张合成截图，不更改正式任务。

后台任务整理（2026-11-06）：`CRS.Tests.Background --diagnostic-jobs` 验证旧心跳转诊断、隐藏周期计划及按需执行；`--automatic-cleanup` 另覆盖实际循环参数和暂停对应的计划摘要。`CRS.Tests.NationalTeamWatch --automatic-collection-window` 验证ETF 23:15、成交23:30的北京时间边界及跨年回退；`--market-sync-diagnostics` 保留历史续采与取消回归。`CRS.Tests.Wpf --cleanup-task-ui <目录>` 另生成自动清理与插件任务的统一计划列表及维护详情截图；`--task-button-checks` 覆盖维护行分页去重、选择同步和清理提交路由。已安装Worker的 `--diagnostic-heartbeat` 是管理员手动执行调度自检，会创建一条诊断执行记录；普通健康探测继续使用只读 `--health-probe`。

### Worker 存储提供方与连接耗时

运行 `CRS.Tests.Background --storage-startup`。独立临时目录中用相同的两个加密文件交替测量顺序与联合打开各三次，包含初始化、读取和释放。每次禁用连接池，不以机器负载相关耗时判定成功。注入调度连接、预算连接故障以及取消，并独占重开文件检查泄漏。新数据库应执行等价的成功、取消、两路故障、持久化和重启恢复测试；特定数据库的文件、模式及密钥断言归适配器测试。

### 雪球启动与数据库适配器

- `--xueqiu-stock-directory` 检查延迟索引、同名消歧、改名、取消及目录更新，输出合成目录映射与两次名称识别耗时。
- `--xueqiu-startup <发行包目录>` 在新的隔离数据目录建立合成密钥和 8000 条证券，再拉起配套宿主与 Runner。验证雪球、国家队启动及国家队概览。对照不同发行包时使用同一构建的测试程序，交错运行。分别记录插件加载与整机就绪时间。
- `--storage-startup` 同时运行提供方契约测试。完整 SQLCipher 与内存预算组合使用相同输入、相同断言，详见[提供方接入说明](../src/Worker/CRS.Worker.Storage.Contracts/README.md)。

## 来源预算与雪球启动

独立 [PostgreSQL 联合验证](../src/Worker/CRS.Worker.Storage.PostgreSql/README.md) 使用临时实例。默认 Worker 测试无需 PostgreSQL。CRS.Tests.Background 的 --xueqiu-stock-directory 校验完整库路径、缺表与索引修复和阶段计时，--xueqiu-timeline 覆盖历史迁移，--xueqiu-startup <候选包> 验证 8000 条目录下的独立 Runner。

--storage-cold-start <发行包> 在隔离目录预建加密双库和 8000 条股票目录，计时从新宿主进程启动开始。查看日志中的 ParallelOpen、SchedulerConnected、BudgetConnected 和 StorageReady，不能将驱动准备与实际连接混为一项。

任务仓储共享契约 VerifyTasks 在 --storage-startup 和独立 PostgreSQL 测试中执行。完整测试包含命令去重、并发修订、事务回滚、通知、进度、筛选和中断恢复。时间组件执行 CRS.Tests.NationalTeamWatch --common-time 和 CRS.Tests.Background --beijing-time。二进制 API 检查还要加载 CRS.Timing 与 CRS.Serialization 并验证旧引用。

## 第三阶段结果可信性回归

在 Windows 仓库根目录执行以下命令。Application 检查逐账户期间覆盖、重放、汇总与金额守恒。Infrastructure 使用隔离库核对旧索引、重复导入比较、历史结转、Excel、年度汇总及抵免复核。WPF 检查金额表、标签与结转命令。

```powershell
dotnet run --project tests/CRS.Tests.Application -c Release
dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --tax-trust
dotnet run --project tests/CRS.Tests.Wpf -c Release -- --tax-trust
```

## 第五阶段实账核验

明细日期使用原件当地交易日（`yyyy-MM-dd`）。`Trades` 填 `TradeDate`，`Matches` 填 `BuyDate` 和 `SellDate`，`Lots` 填原始 `BuyDate`。跨年结转和账户升级保留原买入日。旧底稿缺日期须按原件补齐。私有脚本要求富途每年一份 `年份_*.xlsx` 活动原件及一份同年收入表，发现歧义即停止。

成交、FIFO 匹配和期末库存的每条签认明细都须填写 `Instrument` 和 `Market`。IBKR 使用原件 conid 和空字符串市场，富途使用去除首尾空格并转大写的代码、市场。旧清单缺字段时须由复核人按原件补齐。同一金额不能用于推定证券归属。验收只查询 Worker 已有的年度汇率快照和历史记录，缺失时先核实汇率资料，验收不会替用户刷新或迁移。

从仓库根目录执行，Python 环境需有 openpyxl 和 pypdf。独立脚本默认使用本机 Sample 截至 2025 年的 11 份原件。在私有报告路径后添加 `--ibkr-2026` 可核对 2025 与 2026 连续期间。另用 `dotnet run --project tests/CRS.Tests.Verification -c Release -- --verify-ibkr-real Sample/IBKR artifacts/phase5/IBKR` 验证五种组合的加密往返。仅在有授权的私有环境运行，勿将样本或输出提交到仓库。

```powershell
dotnet build tests/CRS.Tests.Verification -c Release
python tests/CRS.Tests.Verification/private_amounts.py Sample tests/CRS.Tests.Verification/bin/Release/net10.0-windows/CRS.Tests.Verification.dll artifacts/phase5/private-comparison.json
dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --futu-tax-provenance
dotnet run --project tests/CRS.Tests.Verification -c Release --no-build -- --verify-local-real Sample/FUTU artifacts/phase5/FUTU
```

脚本通过子进程在内存中读取 CRS 明细。请勿单独运行或记录 `--private-real-pipe` 输出。检查脱敏报告中各组 differences、跨年匹配和分年重算数量、持仓缺口及汇率状态。最后一条命令只验证原件导入、持久化和复算一致性。

正式签认另用 `--accept-real`。在私有目录复制[模板](templates/real-sample.example.json)，由独立复核人提供全年范围、授权说明、Expected 和 Details。OpeningZero、OpeningPath、CarryPath 三选一，非零期初须关闭 OpeningZero。Details 按 [RealAmountDetails](CRS.Tests.Verification/RealAmountDetails.cs) 填写 Trades、Matches、Lots、Withholding、Income、Rates 六组明细及 IncomeTax、GainTax、Credit、Estimated、CanCarry。明细忽略顺序，精确比较数值、空值及重复次数。禁止从待验结果反填基准。缺少独立依据时保持待签认。


签认清单还须填写 Review。Reviewer 为复核人标识，SignedOff 和 IndependentRates 仅在签认及独立汇率核验后设为 true。WorkpaperPath 指向私有独立底稿，WorkpaperSha256 为其 SHA-256。SourceSha256 按 Files 顺序列出原件摘要，最后追加期初或结转文件摘要。Accounts 填写账户集合，Cash、Pnl 按[对账记录](../src/Core/CRS.Domain/Trades/TradingRecords.cs)填写，Cash 的 File 统一留空字符串。旧清单缺证据时须补齐，不自动升级。程序核对声明、文件摘要及逐行结果，不能认证复核人身份或判断底稿独立性。

运行 `python tests/CRS.Tests.Verification/test_private_amounts.py` 可用合成文本复核收入 PDF 的分列与合并行。发布验收脚本的技术复算回执分别保存在本次新建的 local 和 ibkr 前缀子目录中，目录名见 acceptance.json。

## 第六阶段跨模块回归

```powershell
dotnet run --project tests/CRS.Tests.Domain -c Release
dotnet run --project tests/CRS.Tests.Application -c Release
dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --performance-only
dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --futu-tax-provenance
dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --ibkr-flex-only
```

仅在本机具有第五阶段样本时执行 `dotnet run --project tests/CRS.Tests.Infrastructure -c Release -- --cross-module-real`。默认核验富途 2021–2025 及 IBKR 2025 的 1,016 条记录与收益率阻断。在 `--cross-module-real` 后追加 `--ibkr-2026` 核验 1,116 条。输出按年度和账户序号列示，差异两侧分别表示未匹配或字段不符的笔数及剩余行数。复核标准见[绩效验收](../docs/validation/PERFORMANCE_ACCEPTANCE.md)。


## 第七阶段核心业务门禁

Windows 仓库根目录运行 `./tests/Verify-CoreBusiness.ps1`。每周固定种子扩展验证使用 `./tests/Verify-CoreBusiness.ps1 -Stage Extended`。分组复跑、舍入反例、复杂度预算和远端合并条件见[核心业务 CI](../docs/validation/CORE_BUSINESS_CI.md)。
