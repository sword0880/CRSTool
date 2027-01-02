# 当前发布验收

Windows Worker 升级前的重启文件冲突及插件运行程序缺失处置见[本机复盘与验收](WORKER_RUNNER_RESTART_20261231.md)。

> **公开产品验收为 No-Go / ReleaseApproved=false。**
> 以下日期、具体版本与当时的工作流参数用于追溯。请按[自动版本准备与发布](../deployment/RELEASE_VERSION_MANAGEMENT.md)执行本次发行，并按[独立打包方案](../architecture/DESKTOP_PLUGIN_PACKAGING_PLAN.md)检查桌面宿主与插件。最近的[本机复测](CRS_LOCAL_VALIDATION_20261228.md)仅覆盖对应环境。

## 桌面双插件热切换与宿主重建

2027-01-03，取[本机预览归档](DESKTOP_UI_ACCEPTANCE.md#1054-本机预览) 1.0.54 核对摘要并解压到临时目录。针对原宿主独立编译雪球 1.0.11、选股 1.0.10，两个插件热切换和新进程重启均通过。随后在原进程重建插件宿主，已提交的雪球退回 1.0.10，选股退回 1.0.9。旧预装程序集仍在默认加载上下文，重新验证时同名新版与它冲突，导致误回退。

修复后用 `tools/desktop/New-LocalDesktopCandidate.ps1` 生成本机候选 1.0.55，未指定安装。两个插件预装版本均为 1.0.10，再用 `New-DesktopPluginRelease.ps1` 针对候选目录分别构建 1.0.11。**下表版本仅限本次隔离测试。** 未建立发布标签，未替换本机 1.0.54。

| 归档 | SHA-256 | 核对结果 |
| --- | --- | --- |
| Desktop 1.0.55 | `955BD6286154DC6CD7AF391DB1262D9F96A141E2CBB45A5B67DD1C3B7BDE519C` | 143 个归档文件与候选目录逐一匹配，候选导航冒烟通过 |
| 雪球 1.0.11 | `9E0BF4D56C1499508D74C471363B46A0795BEDBEE7EAC3725A6F895D75FA0CD9` | 5,464,942 字节，48 项宿主基线匹配 |
| 选股 1.0.11 | `AEDB0BD05F1A69CABE1FD642682EEBD38ABDF8A3FCF97E072602B84870BEAAEB` | 122,036 字节，10 项宿主基线匹配 |

两个 ZIP 均只要求导航权限，宿主版本上下限同为 1.0.55，协议 2，元数据所需 Worker 至少 2.0.20。只读核对正在运行的本机 Worker 2.0.68，桌面协议 2，[原安装回执](CRS_BATCH4_20270101.md#最终联合检查与安装)与核对前后清单摘要相同，583 个登记文件无差异。没有验证本次源码新建的 Worker 包，也未执行服务升级。

1. Release `CRS.Tests.Wpf --research-swap-checks <候选桌面目录/Plugins> <雪球 ZIP> <选股 ZIP>` 通过。子进程加载对应宿主 DLL，用本地模拟发行响应和候选真实元数据。模拟选股路由选中，通过主窗的历史观点入口，在不激活的 WPF 窗口挂载合成快照。两次切换前后均验证北京时间截止日裁剪、防重入与卸载。浏览时暂存，退出后激活，检查事务提交、路由替换与另一插件保留。
2. 新进程加载两个已提交版本成功，同进程连续两次重建仍保留新版，隔离加载上下文数量保持 2。加入清单外文件后仅雪球回退，选股仍使用已提交版本。
3. `CRS.Tests.Wpf --desktop-plugin-update-checks <候选桌面目录/Plugins>` 11 项通过。修正测试制包重复写入宿主清单的问题。覆盖撤销、首次独立安装、冲突拒绝、回滚、启动中强退、健康确认后强退和诊断日志故障。

本次使用临时状态、模拟更新服务和合成历史消息。没有解锁真实保险库、操作实时采集或改动用户插件选择。完整锁屏解锁、实际双插件在线操作、正式签名与真实升级仍待验，发布保持阻断。

## Windows 隔离激活副本与故障复验

2027-01-02，本机 Release `CRS.Tests.Background --cold-snapshot-export` 通过。仅在测试宿主中从已核对的合成冷备组装隔离副本，不注册服务、不执行计划。空目录、合成授权编号、恢复点、源清单、目标版本及五库核验结果都参与验收。计划库事务暂停启用的计划，将运行中执行和未完成命令转为中断。重新打开目标机 DPAPI 密钥，核对原件和未修改库的摘要、计划库新摘要、回执与业务计数，切换前和切换后都复验。

- 未确认、授权不符、非空目录均被拒。回执损坏、目标密钥缺失和清单外文件均阻止改名。切换后变更目标版本、授权编号或原件同样被拒。
- 在合成计划库限制页数，并在更新命令时制造空间压力。实际收到 SQLite 错误 13，未生成激活回执或可用目录。重开后仍有 1 个启用计划、1 条运行中记录和 2 条在途命令。保留故障目录，换新目录重试。
- 子进程在 SQLite 提交前退出（76），检查回滚日志存在并重开核对。重试时在目录改名后、正常应答前退出（77），另一进程复验新目录，确认没有启用计划、运行中记录或未完成命令。密钥封装 345 项、授权 126 项、持久化 63 项通过。

2027-01-02，`e0ff8b06` 的[核心业务 CI](https://github.com/sword0880/CRSTool/actions/runs/53279278885)和[双机工作流](https://github.com/sword0880/CRSTool/actions/runs/53279286842)通过。[源机导出](https://github.com/sword0880/CRSTool/actions/runs/53279286842/job/164998033257)及[目标机复验](https://github.com/sword0880/CRSTool/actions/runs/53279286842/job/164998597186)均成功。目标机 16 条 LocalService 记录包括独立 96 MiB VHD 实际写满时的 `activation-full`，释放空间后在同卷新目录执行 `activation-prepare`，目录切换后退出 `activation-cut`，新进程重新开钥并检查五库 `activation-verify`。仍为合成测试宿主，未启动生产调度。

## 同卷联合恢复演练

2027-01-02，本机以 Release 模式依次编译 `tests/CRS.Tests.Verification` 和 `tests/CRS.Tests.Background`，执行 `dotnet run --project tests/CRS.Tests.Background -c Release --no-build -- --joint-recovery`。退出码 0。桌面进程使用合成 SQLCipher 保险库，在线备份步进时注入错误 112，未留下快照或发布备份。同路径重试生成加密容器，恢复后进程退出（78）。此时没有活动目录或联合回执。

重新验证还原副本的绩效输入、合成收益及冻结重放。目标回执同时绑定桌面备份、还原后的文件清单和 Worker 五库证据。移走桌面封套、移走 Worker 密钥或改变同名文件内容时均拒绝提交。还原异常样本后同卷改名并强退（77）。重启复验目标五库、桌面历史及源保险库，原备份摘要未变。只在验收进程中装配，未把桌面程序集引入 Worker 服务。

同日追加联合回执写入中断。两个副本均已恢复，子进程重新开钥、核验并生成回执，持锁将一半写入并刷盘后退出（79）。父进程重新取锁，拒绝切换与原地覆盖，隔离原失败目录，从原备份在新空目录重试。完整回执长度为中断时两倍，切换后复验原半份回执摘要未变，失败目录始终未激活。上述入口退出码 0。

此次联合演练没有跨机传输真实保险库，未验证生产授权、跨卷切换、生产数据同一时间点冻结或实际服务接管，继续阻断发布。

## 联合恢复切换后保全新增记录

2027-01-03，本机 Release 验收项目 `CRS.Tests.Verification`、`CRS.Tests.Background` 就绪后，执行 `dotnet run --project tests/CRS.Tests.Background -c Release --no-build -- --joint-post-commit`，退出码 0。使用独立临时目录、合成冷备和桌面保险库。

1. 同卷切换后，子进程先复验联合副本，经 SQLCipher 任务仓储提交暂停计划的时间表达式变更及终态命令。计划仍暂停，进程在正常关库前退出（80）。
2. 新进程先检查存在含数据帧的 WAL。旧联合回执复验被拒，向同一非空目标重新准备副本也被拒。未生成待切换目录，主库、WAL 和回执的文件摘要在两次拒绝前后一致。
3. 重新打开目标密钥和任务仓储，核对时间表达式、计划版本递增一次、仍暂停、命令终态 Completed / Ok。重复同一请求返回原回执，计划不变。关闭仓储后旧联合回执仍不可用。复验桌面保险库和绩效冻结重放，原备份摘要未变。

此项仅证明合成活动副本已有新记录时能拒绝原地覆盖并读回提交。没有执行计划或接管真实服务。真实跨机联合恢复、物理断电、写满后新增记录的生产保全与迁移仍待验，维持发布阻断。

## 联合恢复切换后虚拟卷写满

2027-01-02，本机以 Release 构建上述两个验收项目后，用管理员 PowerShell 7 执行 [Test-JointRecoveryVolume.ps1](../../tests/Test-JointRecoveryVolume.ps1)。脚本无磁盘参数，只新建 192 MiB VHD，检查镜像、空白磁盘、分区对象、容量和随机卷标，仅将验收进程及其子进程的临时目录指向该 NTFS 卷。本次退出码 0，已卸载并回收镜像。

- 先完成合成联合切换并复验。占位文件将虚拟卷可用空间压至约 2 MiB，未设置 SQLite 页数上限。事务先变更 1 条计划版本，再扩写 2 条中断命令，实际收到 `SQLITE_FULL(13)`。释放占位文件，用新连接核对完整性、计划版本及命令编号、状态、结果码、载荷类型和内容，均已回滚。重试同一写入成功，主动回滚后再次核对一致。
- 首次直接复用切换时的联合回执失败。分步复验确认，写满回滚后及重试回滚后的计划库文件摘要均与切换时不同。旧回执绑定文件摘要，验证必须失败。保留原校验，隔离变动副本，不为其补签。用原备份在空目录重建，五库、新联合回执、源保险库及恢复后的绩效冻结重放均通过，隔离副本的计划库摘要未再变化。
- 本项只证明合成活动副本在独立虚拟卷上的写满回滚和重建路径。旧回执不能充当运行后数据的持续一致性证明。未填满生产卷、未模拟宿主硬断电，未验证跨机联合接管或回收运行中新增业务事实。

## Worker 恢复缓存提交前中断

2027-01-02，本机 Release 安装器 `--recovery-cache-checks` 通过 14 组。新测试在合成包文件已刷盘且复验通过、目录改名之前令子进程退出（73）。重新打开缓存后，按版本或精确摘要均找不到未提交的新包，旧包可用。重试前插入同前缀的无关目录，修复前复现误删。清理现在只识别 `.staging-` 加 32 位小写 GUID 的暂存名。重试回收中断暂存、保留无关目录和文件，两代清单均通过。此测试不改变安装版保留策略，进程中断不能证明物理断电后磁盘写入顺序。

## Worker 恢复缓存空间保护

2027-01-02，`dotnet run --project tests/CRS.Tests.Installer -c Release -- --recovery-cache-checks` 通过 13 组。新场景先存上代，再让两项硬链接均失败，模拟复制后会差 1 字节侵入 1 GiB 预留。修复前测试失败。现在累计扣减回退复制开销，复制前复核可用空间，暂存校验后再检查剩余空间。另在提交前模拟可用空间骤降。两条失败路径均保留可用上代，没有残留暂存或提交新代。恢复到足额后重试成功。

这里只注入可用字节数和硬链接失败，使用真实临时文件并复验清单。未填满实际活动卷，预留值是检查时的可用空间，不能消除并发写入风险。未触发生产安装、回退或清理。

## ServiceKey 授权库写满验收

2027-01-02，Release 版 CRS.Tests.Background 执行 `--recovery-export-persistence` 通过 63 项，`--service-key-recovery` 通过 345 项，`--recovery-export-authorization` 通过 126 项。使用临时目录和合成密钥，不操作已安装服务。测试仅在隔离 SQLCipher 连接上限制数据库页数，通过临时触发器在指定审计阶段请求额外空间。实际收到 SQLite 错误码 13（SQLITE_FULL）。

| 空间耗尽阶段 | 失败后仅保留的审计记录 | 读钥结果 |
|---|---|---|
| Consumed | Prepared | 尚未读取 |
| Authorized | Prepared、Consumed | 尚未读取 |
| Sealed | Prepared、Consumed、Authorized | 已取副本清零 |

三种故障均拒绝返回封装，只通知宿主一次，当前协调器停止新授权。释放连接并重新打开后未完成请求转为 Abandoned，分别验证旧准备编号与旧包编号被拒，使用全新授权成功封装并核对。此处是库容量限制与重新打开验证。既有子进程强退检查另行运行，均不代表物理断电、活动卷写满或生产跨机激活通过。

## 安装器升级日志异常保护

2027-01-02，使用合成 `NeedsManualRepair` 记录复现缺失 `NewFactsPossible` 时安装器按 false 继续回退流程。安装器现要求格式 1 的必填构造参数完整，拒绝重复属性，旧版状态读取同步拒绝重复属性。缺写入边界、重复冲突、末尾截断、零字节四例都在暂停清理、停服和改写日志前被拒绝。原始有效记录可重读。本机 Release 升级预检 24 项、安装器全量 190 项通过，使用模拟服务与真实临时文件。此改动未部署到已安装的维护程序。

## 冷备传输中断与双机增量验收

2027-01-02，本机 Release `--cold-snapshot-export` 使用合成包截去最后一个字节，接收端已写出数据文件，读取结束帧失败。确认未写出清单和密钥封装。原目录重试在读取之前被拒，新空目录用完整包解封、对账成功，源文件摘要未变。同期密钥封装 345 项、授权 126 项、持久化 63 项和安装器 186 项通过。

2027-01-02，`003d0ed6` 的[双机工作流](https://github.com/sword0880/CRSTool/actions/runs/53276005475)通过。[源机](https://github.com/sword0880/CRSTool/actions/runs/53276005475/job/164987483771)导出合成冷备。[目标机](https://github.com/sword0880/CRSTool/actions/runs/53276005475/job/164988146312)有 12 条 LocalService 通过记录。目标密钥刷盘后、回执前中断的暂存被拒，目录已提交、返回结果前中断的暂存通过新进程复验。分别移走目标密钥和回执时拒绝使用且不补发，恢复原件后重新开钥及五库对账成功。

目标机实际写满 96 MiB NTFS VHD，暂存失败未产生可用目录。释放合成占位文件后，在同一卷新空目录重试、重启复验及另一卷原暂存复验均通过。只使用测试宿主，未激活计划。仍缺生产授权与显式激活、物理断电、升级切换或活动卷写满及联合恢复。

## 双机 Windows 灾备暂存

2027-01-01 [只读验收工作流](https://github.com/sword0880/CRSTool/actions/runs/53154870005)在 `3d2047a7` 通过。手动选择 `worker-upgrade-recovery-checks.yml`，只启用 `windows_stage=true`。此模式跳过常规安装矩阵，不发布。禁止传入真实资料、真实密钥或线上恢复包。

- 源 Windows 虚机用隔离控制台 Worker 的维护进程导出合成冷备。仅传递合成档案及元数据，独立传递元数据摘要。夹具秘密可由测试标识推导，不能用于保护任何真实资料。
- [另一台 Windows 虚机](https://github.com/sword0880/CRSTool/actions/runs/53154870005/job/164602903234)用真实 SCM、LocalService 账户及 Worker 服务 SID 启动测试宿主。先验证 ACL 和来源，再只读检查调度、预算、雪球、市场及来源策略五库与原件。目标机 DPAPI 重封装后重新开钥核对，回执绑定源清单、目标发行、包编号及事实。密钥与数据分目录，不激活调度。
- 错误秘密被拒。密钥刷盘后、回执生成前进程强退，下一进程拒绝未完成目录。在新目录成功暂存，重启后拒绝错误目标摘要、拒绝重复写入，正确复验通过。
- 新建 96 MiB NTFS 虚拟磁盘，校验盘符和镜像对应关系后写满。目标暂存收到磁盘满错误，未产生已验证目录。另一卷的成功暂存重新验库通过。只覆盖接收暂存写满，未证明升级切换、活动卷或所有写入阶段的空间故障。

本机回归通过密钥封装 345 项、授权 126 项、授权持久化 36 项和合成冷备导出。进程退出未模拟存储断电。仍需可控断电环境、生产授权接入、签名与版本校验、显式激活和联合恢复，维持 `ReleaseApproved=false`。

## 雪球后台真实 Windows SCM 验收

2027-01-01 使用一次性 Windows 虚机和合成记录。[复验步骤](../../tests/README.md#在隔离-windows-上复验真实-scm)使用只读工作流。旧版为已发布的 Worker 2.0.20 归档，SHA-256 为 `A9F9212014BC7410D5D3AC3EA0822AAC69130EC4DA96C674D462EF0E09BCD9C2`，由本次候选安装管理器部署。新宿主 2.0.21 与雪球 1.0.11 均仅供验收。

- [首轮](https://github.com/sword0880/CRSTool/actions/runs/53137914356)通过停服改名后强退恢复和全新机修复，但两组各自构建，清单不同，升级组也未安装雪球增量。
- [第二轮](https://github.com/sword0880/CRSTool/actions/runs/53139024093)改为一次构建并校验共享输入包。全新组通过，升级组完成宿主升级后，在插件预检打开 `Global\CRS.WorkerWindowsDeployment` 时被拒绝访问。日志未确认持锁者。
- `029acac6` 将打开互斥锁和等待持锁者释放合用约 10 秒预算，仅打开对象被拒时每 200 毫秒重试。保留原有权限和互斥要求，事务本身不重试。本地安装器 184 项通过。另在临时测试中替换锁构造器注入短暂和持续拒绝，验证持续失败不进入事务，事务内部权限异常也不会重放。

- [第三轮](https://github.com/sword0880/CRSTool/actions/runs/53147903160)和[第四轮](https://github.com/sword0880/CRSTool/actions/runs/53148811534)全新组均通过。第四轮两组还通过了真实卸载及同清单重装。两次升级组在测试脚本构造互斥锁时被拒，未进入插件预检。随后将生产预检提前，测试脚本仅对构造锁时的访问拒绝限时等待。

**[第五轮](https://github.com/sword0880/CRSTool/actions/runs/53149113731)在 `f42e7ac9` 上四项全部通过。** 两组在解压前校验共享工件，分别从安装目录回读的两代 release.json SHA-256 均一致。

| 验收代次 | SHA-256 |
| --- | --- |
| 2.0.21 宿主 | `6AB5410BF532730CEB5A97E4CE8FA15ABEDE6704ECCD7786CF45C35A2063430C` |
| 合并雪球 1.0.11 并恢复后 | `5458ECB8BB2F1CE9089C39C921AD756DEF79170F8896FCF6A146569E4683D5FD` |

- [升级组](https://github.com/sword0880/CRSTool/actions/runs/53149113731/job/164585415429)在停服禁用、程序改名后强退，确认尚无新事实，恢复旧代并回读旧记录。再次升级提交，恢复确认代并拒绝降级。卸载重装及插件恢复后均可读回旧版写入的加密记录。
- [全新组](https://github.com/sword0880/CRSTool/actions/runs/53149113731/job/164585415466)在真实 SCM 上恢复模拟首装失败，修复程序缺失、清单损坏、服务缺失及程序与服务同时缺失。组合缺失且没有可信历史时先拒绝，恢复历史后修复并读回原记录。
- 两组均检查服务 SID 权限、健康探针、更新代理身份和拒绝冒充。卸载移除两个服务和程序，同清单重装保留密钥与合成记录。持续占锁限时拒绝，释放后预检成功。雪球增量提交后拒绝错误插件身份的恢复，按正确身份恢复并核对来源宿主摘要。

本次只覆盖上述未签名候选及同机恢复。各插件跨 Schema 迁移、断电和磁盘满、跨机 ServiceKey 重封装、联合恢复及最终签名发行仍待验。以下本地包为另一组构建，不能混用摘要。

## 雪球后台升级与恢复候选

2027-01-01 在 `4bfa94bd` 上构建 Windows 本地隔离候选，版本只传入构建脚本。**正式宿主 2.0.20 仍不支持新版独立雪球插件。** 正式发行预检继续阻断，不跳过权限检查，不降级为直接联网。候选未签名，未发版，未覆盖安装目录。

| 完整目录 | release.json SHA-256 |
| --- | --- |
| 已发布 2.0.20，雪球 1.0.10 | `2BF1127D723A8779F619AF148C06AC0B3D786167D91C38DBF607868883977AA1` |
| 隔离 2.0.21，随包雪球 1.0.10 | `EEEBBFDC5E75129A5B274F3E7A64591F26A35CED9350B7B0C72DF7DA38340822` |
| 同一 2.0.21 合并雪球 1.0.11 | `6E2B0A41CBA4367C4660002FF6D2BBEC1692D1C8B4CF72396ECC3F07321FD3C8` |

[复验命令](../../tests/README.md#雪球后台跨版本验收)分开验证程序包、进程和恢复边界。

- 使用 New-LocalWorkerCandidate.ps1 仅验证从 2.0.20 开始的升级范围。2.0.21 归档 SHA-256 为 `4277150A74C0D4BF49BCEB78684517E1AAF8CDFEEB1F4070B3B4A2663F98A02E`。基于该宿主的 Runner 构建增量，按完整基线摘要合并并经安装器 pack-plugin 验证，核心包 SHA-256 为 `2B5920916086E3C3ED0D371B5391F5FA86CF0A388CEA58BFB2973F5E499DE928`。不得用于其他宿主或替代正式候选。
- 在无计划的临时目录执行查名反例，2.0.20 返回 Ok 且有正文，未满足 JobUnavailable 且无正文的契约。状态本身不能证明发生过外部请求。新宿主及合并包均通过无线路拒绝、暂停线路未登录提示及私有管道回归。Worker 和独立插件工作流加入包级验证，仅本地执行过新增步骤。
- 同一临时加密目录依次经历以上三个包和合并包再次启动。四次均有四个插件 Started，服务密钥摘要、合成作者、暂停计划及修订号一致。服务以独立控制台和临时管道运行，未登录真实账户或手动触发真实采集。
- 安装器使用真实清单、文件切换与事务日志，模拟服务控制和健康回执。整包升级提交后，插件切换后启动前中断可恢复原代。进入可能写入新事实的阶段后，拒绝恢复旧代，重试候选后提交，期间新增的合成数据仍在。
- ServiceKey 封装 345 项、授权 126 项、授权持久化 36 项通过。合并包实际维护进程完成合成冷备导出，验证独占停写、断连清理、数据完整性、登录配置清除和防重放。仍缺干净双机目标身份重封装、联合恢复、真实 Windows SCM 上该组精确包的升级与故障演练。

## 2027-01-01 正式宿主与独立插件复核

**暂停放行。** 本次只下载正式基线，在隔离目录验证候选。未发布、未修改版本文件或安装环境。以下 SHA-256 来自正式目录，下载后逐包复核，不代表代码签名。

| 正式宿主 | 资产 SHA-256 | 本机复核 |
| --- | --- | --- |
| [Desktop 1.0.27](https://github.com/sword0880/CRSTool/releases/tag/desktop-v1.0.27) | `8069713091fb595f3c2b3c9523200999341d1dc76abdc0956c4a36cece7855f2` | win-x64 ZIP、程序集版本、248 个文件及空插件索引 |
| [Worker 2.0.20](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.20) | `a9f9212014bc7410d5d3ac3ea0822aac69130ec4da96c674d462ef0e09bcd9c2` | unsigned ZIP、正式标记、583 个文件，release.json 摘要 `2BF1127D723A8779F619AF148C06AC0B3D786167D91C38DBF607868883977AA1` |

[插件工作流](../../.github/workflows/plugin-release.yml)从预检传递宿主版本、包名及摘要。下载时按固定摘要核对目录和文件，伴随插件也按发现时摘要核对。发布前再次核对最新正式宿主。[回归](../../tests/Test-PluginReleaseBaselines.ps1)覆盖同标签替换、损坏下载、缺失、重复、草稿、标签不符和发布前变化。发布输入、可用性及模拟发布回读通过。

| 隔离候选 | 正式 Desktop 基线 | 正式 Worker 基线 |
| --- | --- | --- |
| 雪球 1.0.11 | 首装和二次加载通过 | 编译失败 CS0246。2.0.20 未提供 IRoutedPrivateReadSession，查名需要贯通宿主、Runner 与路由。新增版本准备前的标签源码预检。旧标签实测拒绝，当前源码通过。须待兼容的正式 Worker 再全量验收。 |
| 国家队 2.0.9 | 首装和二次加载通过 | 差分包、合并和安装器核心包验证通过 |
| 价值红利 1.0.10 | 首装和二次加载通过 | 差分包、合并和安装器核心包验证通过，隔离 Runner 通过合成日线、公司行动、港股目录及授权提示 |

开发构建的桌面插件升级回归通过。双插件连续热更新使用开发宿主和两代独立候选，完成 60 次页面访问、忙时延后更新和宿主释放。页面、异常、超时三种故障均回滚，另一插件不受影响，新进程恢复旧版本。该测试不覆盖正式宿主实机迁移。强杀发生在 starting 时回滚，healthy 时提交。安装器 184 项通过，ServiceKey 封装 345 项仅为内存合成检查。仍缺旧预装宿主实机迁移与用户选择保留、正式签名、联合备份、跨机重封装及全库恢复演练。正式包基线和本机开发安装分开记录，不能把本次结果认定为生产放行。

## 2026-12-21 发布流水线故障修复

- Worker 2.0.6 已公开发布；后续针对已确认的历史开发安装基线迁移修复使用新版本 **2.0.7**，不覆盖既有发行。`WorkerVersion.props` 是目标版本来源，Windows 安装验收从该文件读取候选版本，历史 2.0.5 测试基线仍固定以验证兼容性。发布表单必须使用 `version=2.0.7`，升级来源按已核验的旧版填写（本机 2.0.5；已发布 2.0.6 需另行完成对应升级验收）。本次仅完成源版本同步及发布参数预检，不代表 2.0.7 已发布。

- Desktop 1.0.9 的 [发布运行](https://github.com/sword0880/CRSTool/actions/runs/50698491251) 已通过 package、candidate 和 9 项发行资产 SHA-256 校验，最终 `gh release create` 返回 `no matches found for '-'`。修复单项模式参数被 PowerShell 展开为字符的问题；Desktop/Worker 共用发行命令，发行说明通过独立 UTF-8 临时文件传递，不纳入发行资产。
- Worker 2.0.6 的[首次运行](https://github.com/sword0880/CRSTool/actions/runs/50698696862)和[再次运行](https://github.com/sword0880/CRSTool/actions/runs/50704567361)均输入 `upgrade_from=2.0.6`，被严格递增版本校验拒绝。正确输入为 `version=2.0.6`、`upgrade_from=2.0.5`、`include_signed_linux=false`；现将版本校验提前至构建前，并在打包时再次校验实际发行清单。
- 新增本地回归测试覆盖版本拒绝条件、草稿/公开模式参数和资产篡改拒绝。修复不表示正式发行已完成；合并后重新触发候选或草稿验收，公开发行仍须满足放行条件。


## 2026-12-19 下一轮 Windows 发行候选（待验收，未发布）

- PR #83 已合并至 main `b62f44495ad7081d24ac11d7b1664cbc53794cd3`。对应 PR 的 [Installer Validation](https://github.com/sword0880/CRSTool/actions/runs/50492536052)、[Worker 升级恢复](https://github.com/sword0880/CRSTool/actions/runs/50492536055)、[WPF UI 和架构](https://github.com/sword0880/CRSTool/actions/runs/50492536061)、[Worker PluginRunner](https://github.com/sword0880/CRSTool/actions/runs/50492536049)、[Sector Research](https://github.com/sword0880/CRSTool/actions/runs/50492536074) 均通过；本次版本变更仍需重新验收。
- 候选：Desktop **1.0.9**、Windows Worker **2.0.6**、国家队 **2.0.4**、雪球观察 **1.0.3**。Desktop/Worker 包含对应候选插件；不得复用旧版本号指代有变化的插件二进制。Linux 不纳入本次 Windows 发版。
- 发行前重新通过 CI，核验最终 EXE/ZIP、宿主匹配、首次安装、2.0.5 → 2.0.6 升级和失败恢复；Worker 工作流输入 `version=2.0.6`、`upgrade_from=2.0.5`、`include_signed_linux=false`。Desktop 工作流从合并后的 main 读取 1.0.9。
- PR #84 已合并（main `54196c6ca6c879810aeecc3e66796c6fa9ba9965`）；六组 CI 中五组成功，[Worker 升级恢复工作流](https://github.com/sword0880/CRSTool/actions/runs/50495312120) 的核心恢复测试成功，但 Windows 首装、升级两项验收在 PowerShell 测试脚本参数解析时失败，未实际运行安装验收。本轮修复参数声明与重复代码，并增加打包前静态语法检查；仍须重新通过 Windows 首装和升级验收，不得据此提前发布。
- 新增静态语法门禁首先识别出 `New-DesktopGitHubRelease.ps1` 的历史截断/重复代码；同步恢复单一打包流程，保留桌面目录和 ZIP 审计、审计报告及 SHA-256 校验。须再次通过语法门禁和实际候选验收。
- Windows 正式交付（Desktop/Worker EXE、运行 ZIP、离线部署 ZIP、独立插件 ZIP）不得包含 PowerShell 或批处理脚本；PowerShell 只用于仓库构建及 CI 验收。直接 Worker ZIP 与独立插件构建均应拒绝脚本，即使其哈希合法；在隔离 GitHub Windows Runner 执行最终发行 EXE，复核已安装目录脚本禁入后才允许上传 Release 资产。历史升级测试夹具不作为正式交付资产。
- 独立插件发行继续保留；以真实已发布宿主包为基线构建和验证。若为旧 Desktop 1.0.8 或 Worker 2.0.5 提供增量，须另外证明兼容性及回滚恢复，尤其是 Worker 插件数据库及基线指纹。未验证时只随新宿主安装包交付，不宣称旧宿主可独立升级。
- PR #85 已合并至 main `1f9843b7b8d651148f213e8298781f49c8c38b29`；[Worker CI](https://github.com/sword0880/CRSTool/actions/runs/50497216303) 三个作业（真实首装、2.0.5 升级、恢复回归）及 [WPF CI](https://github.com/sword0880/CRSTool/actions/runs/50497216307) 已全部通过。Worker 首装验收 EXE 见 [CI artifact](https://github.com/sword0880/CRSTool/actions/runs/50497216303/artifacts/17313543190)，该资产不是正式 Release。
- Desktop/Worker 发布工作流提供 `release_mode=candidate`（默认，仅通过最终 EXE 验收后保存完整资产及 SHA-256）、`draft`（从同次已核验候选创建 GitHub 草稿，不公开/不触发更新）、`publish`（仅限已取得放行批准的显式操作）。候选作业只读权限；草稿/发布作业需主分支手动触发、受保护环境与完整资产校验。Desktop 发行工作流改动的 PR 只允许候选验收。目标机应使用草稿资产或候选 artifact 验收，待获准后可直接发布同一草稿，避免重建字节变化。
- [PR #86 首次 Desktop 候选构建](https://github.com/sword0880/CRSTool/actions/runs/50499518396) 的应用及插件运行冒烟成功，但禁止开发文件门禁识别到国家队插件的原生 NuGet `libSkiaSharp.pdb`；未生成最终候选。构建目录在插件可信索引生成之前统一清理调试符号，独立插件和安装器输出同样处理；脚本、数据库等禁入仍然由审计拒绝，不能静默删除后掩盖。候选安装器在独立 Runner 执行依赖还原，避免缺少 project.assets.json。须复跑最终 EXE 安装及脚本禁入验收。
- [第二次 Desktop 候选](https://github.com/sword0880/CRSTool/actions/runs/50552897648) 已通过包与插件验收，但独立自包含发布的 RID/ILLink 依赖与常规锁不一致（NU1004）。Windows Desktop 安装管理器改用与 Worker 相同的 obj 下独立生成发布锁，CI 与实际发行共用构建入口，普通解决方案锁定还原仍保留；安装器 CI 检查不改写跟踪的锁文件。[WPF CI](https://github.com/sword0880/CRSTool/actions/runs/50552897736) 另出现 CLR 线程销毁断言，测试调整显式关闭 Dispatcher 生命周期，不放宽业务断言。两项均待复验。
- 仅在取得目标机验收和必要的发布审批后推进实际发行；新资产须核对下载与 SHA-256。公开产品验收仍为 **No-Go / ReleaseApproved=false**，当前已发布版本见下方核对记录。

## 2026-12-19 安装管理架构最终审计

- GitHub Release 已核对：[桌面 1.0.8](https://github.com/sword0880/CRSTool/releases/tag/desktop-v1.0.8)（含安装 EXE、ZIP、更新元数据、两款对应宿主的插件包及 SHA-256 清单）、[Windows Worker 2.0.5](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.5)（含安装 EXE、离线部署 ZIP、无签名 Worker ZIP 及校验清单）。当前独立插件 Release 为 [国家队 2.0.3](https://github.com/sword0880/CRSTool/releases/tag/plugin-national-team-v2.0.3)、[雪球观察 1.0.2](https://github.com/sword0880/CRSTool/releases/tag/plugin-xueqiu-watch-v1.0.2)；其独立资产标注 WPF 1.0.4，1.0.8 应选桌面发行内匹配宿主的插件资产。Worker 2.0.5 Release 未包含 Linux 资产。
- 当前 main 基线 `eca6338ded86bfd38407661508d99840c255318e` 已合并 PR #81、#82。PR #81 三组 CI 成功；PR #82 的 Installer Validation 和 Windows Worker 升级恢复成功，WPF 门禁因新测试项目未登记解决方案而失败。本轮修复后应核对新 CI，不把旧结果当作新基线通过。
- Desktop 使用真实 Windows 快捷方式、隔离目录和子进程中断验收；Worker 覆盖正式 C# 首装/升级、SCM、恢复、独立插件事务以及下载租约。安装器文档与入口见[Windows 安装架构](../architecture/WINDOWS_INSTALLER_REFACTOR.md)。旧 PowerShell 生产入口已移除，保留构建/验收/历史兼容脚本。
- 当前源码安装改进并不代表上述公开资产已经更新。待新 CI 全部通过、确定新版本和匹配资产、实际目标机器验收及发布审批后再发版。未完成的公开产品/现场验收门槛仍保留，ReleaseApproved=false。

## 2026-12-17 当时的发行与下一版本准备

- **当前公开桌面发行**：[WPF 1.0.4（无签名）](https://github.com/sword0880/CRSTool/releases/tag/desktop-v1.0.4)，包含安装程序、WPF ZIP、更新元数据及 SHA-256 清单。
- **当前公开 Windows Worker 发行**：[Worker 2.0.4（无签名）](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.4)，包含安装程序、一键部署 ZIP、Worker ZIP、Mihomo 许可证和 SHA-256 清单。Linux Worker 当前仍为 [2.0.1 内部签名版](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.1)。
- **当前独立插件发行**：[国家队 2.0.2](https://github.com/sword0880/CRSTool/releases/tag/plugin-national-team-v2.0.2)；[雪球观察 1.0.1](https://github.com/sword0880/CRSTool/releases/tag/plugin-xueqiu-watch-v1.0.1)。此前 README 中雪球 1.0.2 的发行链接不准确，现以 GitHub 实际 Release 为准。
- **当前 main 代码基线**：`04fd562b2d326f00330548e958d59180d390b58a`，WPF 项目版本 1.0.4、Worker 版本 2.0.4。相较当前发行标签，main 已合入桌面生命周期状态机、金融数据服务/同花顺适配、Worker 数据清理与恢复改进，以及雪球和国家队插件功能更新。因此两款插件均需要重新构建验证，不能只发布 WPF/Worker 主程序而继续捆绑旧插件。
- **本轮发行候选（尚未合并/尚未发布）**：WPF 1.0.5、Windows Worker 2.0.5、国家队 2.0.3、雪球观察 1.0.2。候选版本号和桌面默认插件清单在独立 release PR 中统一提升；发布必须以该 PR 合并后的 main SHA 为准。
- **发布工作流**：桌面发布通过 `.github/workflows/desktop-release.yml` 手动触发；Worker 发布通过 `.github/workflows/worker-release.yml` 手动触发，版本输入必须与 `WorkerVersion.props` 一致，升级来源至少覆盖已发布的 2.0.4；两款插件分别通过 `.github/workflows/plugin-release.yml` 手动构建，目标宿主版本须与已发布的桌面/Worker 基线精确匹配。只有工作流成功且 GitHub Release 资产可下载、哈希可复核后，才能将其记为已发布。
- **Worker 插件增量风险**：Worker 2.0.5 完整发行包会包含当前 main 的后台插件和通用维护脚本。若同时为仍在使用 Worker 2.0.4 的用户发布插件增量，必须先验证该基线的数据库 Schema/迁移兼容性；无法证明无破坏性迁移时，只发布桌面插件增量，并让后台插件随 Worker 2.0.5 完整升级。
- **验收结论仍为 No-Go / ReleaseApproved=false**：发布流水线通过只证明构建与自动化检查，不代表税务/绩效独立金额签认、生产目标机升级恢复、生产签名、许可证/隐私审核或公开分发批准已完成。

## 2026-12-15 当前发行与 main 源码状态

- **WPF 桌面公开发行**：[1.0.1 无签名版](https://github.com/sword0880/CRSTool/releases/tag/desktop-v1.0.1)，绑定提交 `f129825`。发布资产只有 `CRS.Desktop.Wpf-1.0.1-win-x64.zip` 和 `SHA256SUMS.txt`，没有安装器或分离签名。首次安装/手动升级仍需下载 ZIP、核对 SHA-256、解压并运行。发布流水线 [run 49421986524](https://github.com/sword0880/CRSTool/actions/runs/49421986524) 成功。
- **Windows Worker 公开发行**：[2.0.3 无签名版](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.3)，绑定提交 `43b0ce8`。资产包括 `CRS-Worker-Setup-x64.exe`、`CRS-Worker-Windows-Deploy.zip`、无签名 Worker ZIP、`Mihomo-LICENSE.txt` 和 `SHA256SUMS.txt`。发布流水线 [run 49244505304](https://github.com/sword0880/CRSTool/actions/runs/49244505304) 成功；目标机首装、升级和恢复回执仍需单独收集。
- **Worker 插件更新包边界**：main 的 `New-WorkerPluginRelease.ps1` / `Update-WorkerPlugin.ps1` 已支持雪球和国家队独立插件；但 Worker 2.0.3 的部署 ZIP 在这些通用脚本合并前生成，不包含更新脚本。当前 main 的 `New-WorkerWindowsDeployment.ps1` 已把两个更新入口纳入后续部署包构建；下一次 Worker 发行必须使用新版本号重新打包。

- **Linux Worker**：当前公开发行仍为 [2.0.1 内部签名版](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.1)，未发现更新的 Linux Release。
- **当前 main 功能代码基线**：提交 `03aeeb8fa8d1f06ccabb747edaf96747162395d4`（其后 main 仅有文档同步提交），WPF 项目版本为 1.0.2，Worker 项目版本为 2.0.3。WPF 1.0.2 源码增加解锁后自动检查/下载、用户确认安装、按版本并存和开始菜单切换；同时增加观点追踪/国家队桌面插件独立更新通道。上述 1.0.2 尚未作为 Release 发布。
- **当前功能代码基线的验证边界**：对 `03aeeb8` 查询 GitHub Actions 未发现对应运行记录；其后 main 只有文档同步提交。工作流已加入桌面更新、插件包发现/下载/校验/启动回退测试，但在当前功能代码基线对应的 main workflow 实际运行并取得成功结果前，不得标记为当前 main CI 已通过。无签名发行的 SHA-256 只验证完整性，不证明发布者身份。
- 因此，本次更新不改变 No-Go：生产目标机安装/升级、税务与绩效独立金额签认、生产签名/公开分发许可、跨机恢复及 NationalTeam 数据覆盖仍有未关闭门槛。


## 2026-12-14 Windows Worker 2.0.2 无签名发行

[Windows x64 Worker 2.0.2](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.2) 绑定提交 `6b65e78`。发布包含 `CRS-Worker-Windows-Deploy.zip`、`CRS.Worker.Service-win-x64-unsigned.zip`、`SHA256SUMS.txt` 和 `Mihomo-LICENSE.txt`。发行清单列出的升级来源版本为 `2.0.0` 和 `2.0.1`。 [发布工作流](https://github.com/sword0880/CRSTool/actions/runs/49217168124)

Windows 打包和发布作业通过。已下载 SHA-256 清单，确认其文件哈希与 GitHub 资产摘要一致，清单中的两份 ZIP 和许可证摘要也与发行页一致。 [SHA-256 清单](https://github.com/sword0880/CRSTool/releases/download/worker-v2.0.2/SHA256SUMS.txt)

Windows 目标机仍需按[部署指南](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)完成首装、升级、服务与插件健康和故障恢复的实机验收。Linux 目标机继续使用已发行的 2.0.1 签名包。

### Windows 安装向导验证

2026-12-14 在 GitHub 托管的 Windows Runner 上，把既有 2.0.2 发行 ZIP 打包成 Inno Setup 无签名安装程序。空环境首装、从 2.0.1 升级、重复执行及降级拒绝均通过。验证包括服务启动、应用健康探测、升级事务提交，以及升级和重复运行前后服务密钥指纹一致。实际目标机安装和更广泛的灾备验收仍待执行。 [安装向导验证工作流](https://github.com/sword0880/CRSTool/actions/runs/49221837173)

## 2026-12-10 WPF 桌面内部发行

Windows x64 的[小财牛桌面 1.0.0 内部签名正式版](https://github.com/sword0880/CRSTool/releases/tag/desktop-v1.0.0)已发布，发行标签绑定提交 `b115a8c`。[发行工作流](https://github.com/sword0880/CRSTool/actions/runs/48503603679)通过 Release 构建、架构与六组合成回归，Verification 共 67 项。桌面发行包通过概览启动和国家队、雪球插件导航检查，包含依赖许可清单。EXE 的 Authenticode 和 ZIP 校验清单的分离签名均已验证，GitHub 上的 ZIP SHA-256 与签发记录一致。

该包需要 .NET 10 Desktop Runtime x64。请用独立核对过的发布者证书链和指纹校验签名及 ZIP 的 SHA-256。后台任务使用 Windows Worker 2.0.1。目标机验收、独立业务签认及公开分发审核仍待完成。

## 2026-12-10 Worker 内部签名

Windows 和 Linux x64 的 [Worker 2.0.1 内部签名版](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.1)已发布。两套资产绑定提交 `7b91ff0`，包含 Linux 签名回执及 SHA-256 清单。[发行工作流](https://github.com/sword0880/CRSTool/actions/runs/48447484171)的 12 项作业全部通过。首次发行运行因复用工作流中的签名凭据为空而停止，修复见 [PR #49](https://github.com/sword0880/CRSTool/pull/49)。

受保护的 `worker-release` 环境保管内部签名凭据。目标机先核验并配置发布者证书链和指纹，再按[安装与升级指南](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)核对健康、插件和已安装的发行指纹。GitHub 的公开产品验收结论见下文，以上记录覆盖 Worker 的内部发行。

## 2026-12-07 GitHub 发布预检

| 发行对象 | 已核对的证据 | 待关闭事项 |
| --- | --- | --- |
| Windows Worker x64 | `aa96579` 的[升级和恢复检查](https://github.com/sword0880/CRSTool/actions/runs/47738681136)通过，覆盖签名包校验、冷备恢复和升级事务。本地开发发行清单的 235 个文件通过验证。 | 已创建仅允许 `main` 的 [`worker-release` 环境](https://github.com/sword0880/CRSTool/settings/environments/29817144980/edit)，待配置正式签名。若要从已安装的 `2.0.0` 开发版在线升级，正式版本需高于 `2.0.0`，并验收该升级路径。 |
| Linux Worker x64 | `aa96579` 的[候选检查](https://github.com/sword0880/CRSTool/actions/runs/47721284292)九个作业通过。 | 正式发布者证书及证书指纹配置、目标机签名包验收和真实资料接管待完成。 |
| WPF 桌面 x64 | `aa96579` 的[完整工作流](https://github.com/sword0880/CRSTool/actions/runs/47738637677)发现雪球原帖硬编码颜色。共享主题修复见 [PR #47](https://github.com/sword0880/CRSTool/pull/47)，修复后的 [WPF 工作流](https://github.com/sword0880/CRSTool/actions/runs/47738962021)通过。 | 正式桌面包可信签名、分发验收和独立金额签认待完成。 |

预检时 [GitHub Releases](https://github.com/sword0880/CRSTool/releases) 仅有 Windows Worker `worker-v2.0.0-preview.1`。桌面和 Linux Worker 的 GitHub 更新接入见[发行计划](../specifications/RELEASE_PLAN.md#81-github-更新接入)。

本地架构检查、六组回归及合成性能采样通过，Verification 包含 67 项，富途历史重算夹具统一汇率来源后通过 28 项专项。WPF 开发候选采用 `-DesktopOnly` 打包，实际窗口验证概览、国家队与雪球两个插件加载、导航切换和插件管理。完整启动冒烟受在线行情服务不可用影响。桌面依赖清单已采集 78 个包的许可证元数据，分发审核待完成。

## 1. 当前结论依据

1. **PR #46 代码基线的自动化 CI 已通过。** PR #46 已于 2026-11-27 合并；其 head `1088ae428312ac9f5601f7a6e4cb9c35d7633069` 与 main 合并提交 `3497e22fbc3f660af73d2a02b4d3eb377d2095c4` 的 Git Tree SHA 均为 `b9197d5a0877e53e73e30c1c73187afda7e63c2b`。该次 WPF UI 工作流 [run 45927491641](https://github.com/sword0880/CRSTool/actions/runs/45927491641) **79/79 步骤通过**，包含 Release Build、Worker 更新发现/下载完整性、税务与绩效原子导入、雪球 API/回补/迁移、官方年度汇率数据库读取、AI/MCP 附件、架构依赖及 Worker 插件监督回归。较早的 Worker PluginRunner [run 43422999954](https://github.com/sword0880/CRSTool/actions/runs/43422999954) 11/11、Worker 升级恢复 [run 43423000041](https://github.com/sword0880/CRSTool/actions/runs/43423000041)、NationalTeam storage maintenance [run 43422999950](https://github.com/sword0880/CRSTool/actions/runs/43422999950) 是旧代码基线的专项证据。CI 通过不代表正式 Worker 已部署或其他业务/安全发布门槛已关闭。
2. **正式部署证据落后于当前 main。** 最后可确认的正式 Worker 代次记录为 2026-10-31；没有本次核验后取得的新 head 正式安装回执。不得把 main 上的代码当作生产环境已运行。
3. **税务与绩效的独立业务正确性仍未签认。** 真实样本解析或内部回归通过不能替代独立金额 Golden Dataset、原币逐项对账和人工签认。
4. **NationalTeam 金融资料与模型仍有缺口。** 最近正式证据快照为 2026-10-31；ETF 历史覆盖、连续采集、报告原件、具名持仓、市场周期/广度和样本外有效性未满足完整发布条件。
5. **公开版安全/恢复门槛仍开放。** 生产签名、依赖许可与 NOTICE、隐私告知、跨机恢复、断电/磁盘满和真实 Windows 生命周期仍需验收。
6. **AI 外部接入不是已交付的生产能力。** 本机代码和专项测试已合并，但远程 ChatGPT 连接、真实附件上传/下载、用户级身份、生产 Gateway/Worker 配套部署及外发合规仍未验收。

## 2. 当前已取得的技术证据

| 范围 | 证据 | 结论 |
| --- | --- | --- |
| AI 代码合并 | PR #31 至 #35；附件功能 PR #35 已合并 | 源码已进入 main，不代表正式部署 |
| AI/附件专项 | PR #46 最新 WPF run 45927491641：AI/OpenAI 工具一致性、MCP fileParams/会话生命周期和架构依赖步骤通过 | 最新代码树的 WPF 完整工作流 79/79 步骤通过 |
| Worker 更新与监督验收 | PR #46；[WPF run 45927491641](https://github.com/sword0880/CRSTool/actions/runs/45927491641) | Worker 更新服务边界、发行检查/下载完整性、安装状态、临时包清理、架构门禁及插件监督专项通过；正式服务安装仍另验。该运行属于 2026-11-27 代码基线，不代表 2026-12-15 main head |
| WPF 桌面与插件更新（main 1.0.2） | 当前 main `03aeeb8`；`DesktopUpdateChecks`、`DesktopPluginUpdateChecks`、插件包检查已加入测试与工作流 | 当前 head 没有 Actions 运行记录；只记录为源码/测试已加入，须在当前 head 运行通过并完成目标机跨版本验收后才能关闭 |
| Worker 升级恢复（历史专项） | run 43423000041（2026-11-13 代码基线） | 18/18 自动化升级/恢复检查通过；仅作历史证据，不替代 PR #46 代码树或目标生产服务安装回执 |
| Linux Worker 候选和冷备接管 | [共用 x64 候选验收](WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#共用-linux-x64-试运行候选) | 隔离 Ubuntu 在同一份候选上通过空库首装、事务升级、通知配置切换以及 Windows 合成冷备恢复与重启回读。生产发行和真实双机接管仍待验收。 |
| Linux Worker SMTP | [回环线路验收](WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#smtp-回环线路验收) | 真实 Worker 通过强制 TLS 投递测试邮件与合成冷备恢复的失败通知。正式中继受理和指定收件方回执待目标机验收。 |
| Linux Worker 签名与 GitHub 验收 | [2026-12-07 GitHub 候选验收](WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#2026-12-07-github-候选验收) | Worker 九个作业在同一提交通过，试验签名在干净 Ubuntu 完成验签与真实首装。正式发布证书、目标机和真实业务接管待验收。 |
| Linux Worker 升级故障恢复 | [硬断电验收](WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#linux-升级硬断电验收) · [空间不足验收](WORKER_LINUX_COLD_EXPORT_VALIDATION_20261205.md#linux-升级空间不足验收) | 隔离 Ubuntu 验证断电重启、候选暂存与停写快照空间不足。修复已安装入口后通过真实升级。增量还需 GitHub CI 复跑和目标机验收。 |
| 跨平台文档与本机 Worker 开发部署 | [2026-12-06 阶段一验证](LINUX_PORTABLE_VALIDATION_20261206.md) | Windows 与 Ubuntu 的中文密码文档回归通过。Windows 本机开发升级已提交并核对密钥、快照及 IPC。富途历史重算的汇总差异仍可在两平台复现。 |
| NationalTeam | 2026-10-31 正式数据与保全快照 | 覆盖、审核和模型有效性仍未完成 |

## 3. 发布前必须完成

- [x] PR #46 合并后的 main 代码树已完成 Windows Release Build 与完整 WPF 工作流（79/79）；Worker 更新、历史复算、雪球、官方汇率、AI/MCP 和插件监督专项均通过。
- [x] Worker PluginRunner 启动、崩溃、取消、结果未知持久终态、普通失败重试与恢复矩阵已完成自动化回归；真实生产 SCM 安装仍由下一项单独验收。
- [ ] 在目标电脑验证 WPF 1.0.1 无签名 ZIP 的 SHA-256、运行时、保险库与插件；待 WPF 1.0.2 发布后，另行验证自动下载/确认安装/快捷方式切换。目标 Windows 环境完成 Worker 2.0.3 安装/升级/卸载/重装及数据保全，留存版本和服务身份回执。
- [ ] 完成 ServiceKey 跨机器恢复、生产签名、依赖许可证/NOTICE、隐私告知和发行包敏感信息扫描。
- [ ] 用 Linux Worker 2.0.1 正式包在目标发行版复验签名、发行指纹、实际来源与通知、停写后的跨机恢复及两端计划互斥。
- [ ] 完成税务独立 Golden Dataset、真实案例金额对账和人工签认。
- [ ] 完成绩效真实期初、价格、现金流/转仓及原币金额对账。
- [ ] 重新核验 NationalTeam 官方来源、ETF 覆盖、披露原件/修订、具名持仓和模型样本外表现。
- [ ] 若将 AI MCP 纳入本次产品发布，另行完成真实 ChatGPT 账号、远程连接、附件 fileParams、撤权和生产运维验收；否则保持默认关闭/仅本机测试，不宣称远程可用。

## 4. 执行入口

在 Windows + .NET 10 环境按测试总览执行：

```powershell
dotnet restore CRS.sln --locked-mode
dotnet build CRS.sln -c Release --no-restore
dotnet run --project tests/CRS.Tests.AiQuery -c Release --no-build
pwsh -File tests/Verify-Architecture.ps1
```

完整测试、真实样本和验收脚本见 [tests/README.md](../../tests/README.md) 与 [TEST_SPEC.md](TEST_SPEC.md)。以上命令不是发布批准本身；必须使用最新提交、完整工作流和目标环境回执。

## 5. 权威关联

- 未关闭问题：[KNOWN_ISSUES.md](../KNOWN_ISSUES.md)
- 当前架构与部署状态：[ARCHITECTURE_STATUS.md](../architecture/ARCHITECTURE_STATUS.md)
- 安全与认证：[安全规范](../specifications/security/README.md)
- 税务正确性：[税务规范](../specifications/tax/README.md)
- Worker 升级恢复：[部署文档](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)
