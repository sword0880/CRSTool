# 架构机制与整改边界

<a id="arch-followup"></a>
<a id="arch-optimization"></a>
<a id="arch-remediation"></a>
<a id="architecture-remediation-continued"></a>
<a id="nationalteam-boundary-remediation"></a>

本文归纳已经进入实现的机制；项目清单和依赖以[当前架构](../architecture/CURRENT_ARCHITECTURE.md)为准，未关闭风险以[架构状态](../architecture/ARCHITECTURE_STATUS.md)及[发布验收](../validation/RELEASE_ACCEPTANCE.md)为准，不另维护一份完成状态台账。

<a id="worker-agent-handoff"></a>

## Worker 插件升级代理交接

对应 [ARCH-101、206、207、301 的第一期](../architecture/ARCHITECTURE_REMEDIATION_PLAN.md#update-remediation)，遵循[版本升级目标架构](../architecture/UPDATE_ARCHITECTURE.md)。本次先按命名空间拆分。代理复用管理器自包含载荷，在独立 Windows 服务进程中运行。

- **安装与权限。** Setup 通过 `--register-manager true` 安装或修复 `CRSUpdateAgent`。服务以 LocalSystem 运行固定的已安装管理器 `--update-agent` 入口。Worker 继续以 LocalService 运行。单独运行旧管理器的 `upgrade` 不会新增服务，旧安装需通过新版 Setup 注册代理。管理器 `status` 分别报告两个服务，将权限不足与服务不存在区分开。
- **交接。** 本机管道仅开放给 Worker 服务 SID 和系统账户，双方核对 SCM 进程。代理自行获取固定仓库的正式发行元数据，根据已确认基线校验目标资产，接收有上限的包字节，在受保护目录完成校验。仅在代理就绪、Worker 空闲且事务已终结后提交。现有升级事务负责停服、快照、启动、指纹和插件健康验证。
- **故障隔离。** 新旧尝试回执按基线、插件 ID、版本和摘要匹配。交接失败后在维护锁下核对事务，未决事务禁止重开业务准入。代理失联或 GitHub 不可用时保持业务服务原有权限，不回退到直接启动管理员进程。
- **验证范围。** `--worker-plugin-discovery` 覆盖发现、缓存、代理协议、错误资产、回执隔离及预约释放。Windows Setup 验收加入真实服务握手及非 Worker 客户端拒绝检查。仍需隔离 SCM 实测自动安装、强杀恢复及插件连续和交替更新。

<a id="worker-plugin-bundle"></a>

### Worker 插件连续升级

[WorkerCoreFingerprint](../../src/Update/CRS.Update.Core/WorkerCoreFingerprint.cs) 由 Worker 和安装器共享。按序列化前的属性名做 Ordinal 排序，保持数组顺序，文件摘要统一大写。计算 SHA-256 时排除两个插件的升级来源标记、受信索引文件摘要以及 `Plugins/crs.national-team/` 和 `Plugins/crs.xueqiu-watch/` 两个目录。宿主版本、协议、Runner、共享依赖和心跳插件仍参与计算。此值只用于兼容性匹配。

| 环节 | V1 | V2 |
| --- | --- | --- |
| 发行 | 保留完整清单、索引及已有配套包 | 从已验证的基线和候选生成 `plugin-update.json` 与目标插件目录，解压复验后加入同一发行的摘要列表 |
| 发现 | 文件名匹配当前完整清单摘要前 12 位 | 文件名匹配 `core-` 和全部 64 位核心摘要。同版本优先选择 V2 |
| 安装 | 保持原完整清单和来源标记校验 | 根据事务记录验证本机当前发行和索引，保留其他插件，就地读取、在私有目录中合成候选 |

[WorkerPluginBundle](../../src/Installer/CRS.Installer.Core/Packages/WorkerPluginBundle.cs) 将本机完整摘要写入候选来源标记，复用全量文件校验、插件契约校验和事务恢复。代理复核正式资产、协议、实际核心和完整基线。未确认的基线、同版或降级、夹带文件、核心变化和不支持的迁移均拒绝安装。旧机器先通过新版 Setup 更新管理器与代理，再使用 V2。旧客户端仍可使用与自身完整清单匹配的 V1 包。

回归命令在仓库根目录执行。

```powershell
dotnet run --project tests/CRS.Tests.Background -c Release -- --worker-plugin-discovery
dotnet run --project tests/CRS.Tests.Installer -c Release -- --plugin-bundle-checks
```

第二组测试从相同原始发行生成六个独立包，依次更新观点追踪三次，再按国家队、观点追踪、国家队的顺序切换。文件、快照、事务日志及策略走实际实现，服务控制和健康回报使用测试替身。该测试不代表 Windows 真机停服、重启及业务健康验收。

## 联合导入与业务原子性

`DesktopWorkflow`显式建立`IDesktopCalculationSession`。解析同源回调只准备绩效投影，计算成功后适配器在同一连接和事务内保存原件、版本、税务结果及归档；提交前检查取消和原保险库会话。任一必需投影失败则整次联合导入失败，不以警告掩盖半份提交。

原件及编码投影有容量预算，按摘要去重并在结束清理副本。初始化与业务提交分离；重复计算可追加税务历史，绩效原件仍幂等。手工表单只映射输入，账户、事件、净值和覆盖校验属于应用用例；历史重放保留冻结版本、币种与Provisional，不用当前日期重新推断历史状态。

券商共享原件、独立税务/绩效投影及版本审计见[券商来源事实](../architecture/BROKER_SOURCE_FACTS.md)；北京时间实现见[时间规范](BEIJING_TIME.md)。

## 显式端口与只读隔离

必需仓储能力必须显式实现，不能通过空集合、默认null或延迟抛错伪装为可用。初始化验证必需能力并实际打开独立只读事务；失败释放连接，不回退临时库、内存库或写会话。

每次查询建立独立ReadOnly连接和延迟事务，读取不初始化或迁移数据库。证券、日期、LIMIT及行/字节预算在适当层执行，取消只中断本次读取；关闭先排空在途读再释放主连接。查询不登记或“修复”金融事实，Q15损坏/恢复由明确后台巡检事务提交。

页面依赖功能端口，完整仓储族只留在装配和执行会话。公共文件、时间、指纹和并发能力进入Common；金融模型、来源许可和私有存储继续归业务模块。删除无调用旧页面与适配壳，避免同时维护两套执行路径。

## 插件监督与来源预算

每插件独立Runner，父进程先设置Job Object，再经私有继承句柄交付绑定包摘要、随机挑战及实际PID的启动材料。Runner重新验证受信包并持目录独占租约；旧进程确认退出前不能释放写入所有权。缺失运行闭包时明确失败，不回退进程内执行。

监督协议、桌面IPC、加载契约和业务版本分别管理。结果未知保留真实失败及原命令身份，重启预算只限制故障插件，不因普通业务拒绝或证据损坏重启。固定诊断与业务回执分开，见[查询及IPC](QUERY_PERFORMANCE.md)。

宿主共享来源额度、插件来源策略、冷却及恢复边界见[共享来源预算](../architecture/SHARED_SOURCE_BUDGETS.md)。更换域名、请求ID或插件实例不能绕过同源冷却。

## 维护、容量与灾备

合法资料增长与安全故障分开：容量达到预警阈值不应直接当ACL攻击；权限、所有者、链接或路径异常仍失败关闭。运行中完整巡检可取消且不叠加，不占据调度协调循环。清理策略独立见[运行资料清理](RUNTIME_DATA_CLEANUP.md)。

2026-11-05：完整巡检改为最多连续工作20ms或128项，按实际耗时安排休息，默认工作占空比10%；一轮完成后再休息30秒，不追赶积压定时周期。根目录及顶层文件/目录的权限由独立30秒检查覆盖，完整巡检仍遍历所有历史维护副本。任一检查故障会取消另一检查，宿主立即停止；正常关闭会排空两项检查。完成日志记录目录项数、总耗时、工作耗时和休息耗时。

限速延长完整巡检周期，非顶层文件权限漂移的发现时间仍取决于文件数量及系统I/O；不把分批巡检视为即时变更监控。启动全树检查保持同步，不套用运行时限速，也未删除历史副本。计时、覆盖与部署边界见[Worker CPU优化验证](../validation/WORKER_IDLE_CPU_20261105.md)。

升级事务先持久记录维护状态、停止并快照，再切换已核验程序；候选打开数据前记录可能产生新事实，应用健康不自动等于Commit。存在新事实风险时不能把旧数据库覆盖回来，失败候选和原程序保留。具体操作见[维护与恢复](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)。

恢复导出的内部一次性授权、持久防重放和加密审计，不代表生产导出入口及跨机恢复已完成。Prepared/Consuming/Authorized重启作废，Sealed仅表示封装完成；审计失败不能交付密文，丢失索引不能初始化空索引替代。独立凭据交付、目标服务身份重封装、全部库只读验证、显式激活和双Windows演练仍需专项验收，见[服务密钥恢复](../architecture/WORKER_SERVICE_KEY_RECOVERY.md)。

## 验证入口

- 基本门禁：`tests/Verify-Architecture.ps1`、`tests/Verify-ProjectGraph.ps1`。
- 原子提交：`CRS.Tests.Infrastructure --calculation-commit`。
- 国家队端口/读取：`--repository-contracts`、`--application-boundaries`、`--read-isolation`。
- Worker隔离/容量：`--supervised-plugins`、`--storage-growth`。
- 灾备内部状态：`--service-key-recovery`、`--recovery-export-authorization`、`--recovery-export-persistence`。

上述入口的完整环境和参数见[测试说明](../../tests/README.md)。隔离成功不能代替签名、SCM维护、实际源站、跨机恢复或金融结果独立签认。
