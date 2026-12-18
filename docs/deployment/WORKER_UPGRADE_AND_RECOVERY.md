# Worker 升级与恢复约束

状态更新于 2026-12-15。Windows x64 当前发行是 [Worker 2.0.3 无签名版](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.3)，包含安装程序、一键部署 ZIP、无签名 Worker ZIP 和 SHA-256 清单；Linux x64 当前发行仍是 [Worker 2.0.1 内部签名版](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.1)。目标机的 SCM/systemd 生命周期、断电、磁盘满及跨机恢复按[发布验收](../validation/RELEASE_ACCEPTANCE.md)取证。

## 当前可执行边界

### GitHub 发行与前台更新

桌面在「任务中心 → 服务状态 → 后台版本与更新」查询公开仓库 [CRSTool Releases](https://github.com/sword0880/CRSTool/releases)。API 限流时会读取公开发行订阅，显示发布记录并提供「查看发布页」。开发预发行版可从发布页下载，按该版本的说明手动安装。

桌面会引导用户打开最新正式发行页，优先下载 `CRS-Worker-Setup-x64.exe`。发行页只有 `CRS-Worker-Windows-Deploy.zip` 时，按一键部署包说明操作。历史在线安装支持带有 GitHub 资产 SHA-256 的 `CRS.Worker.Service-win-x64.zip`，管理员进程会校验 CMS 签名、版本、通信协议和逐文件清单，再升级已有服务。

历史签名 ZIP 继续遵守 Windows x64、机器注册表中的 `HKLM\SOFTWARE\CRS\WorkerUpdates\PublisherThumbprint` 和受信证书链要求。采用 C# 安装器的桌面版本通过 Worker 注册在系统程序目录中的安装管理器执行。

发布时先将 `src/Worker/WorkerVersion.props` 提升到新的三段版本，从 `main` 手动运行 **Publish CRS Worker**，填写发行版本和已验证的可升级来源版本。工作流使用 Inno Setup 生成 Windows 安装程序，并上传一键部署 ZIP、无签名 Worker ZIP 和 SHA-256 清单。需要同时发布签名 Linux 资产时选中 **Also publish the signed Linux package**，并在 `worker-release` 环境配置 Linux 所需的签名凭据。

### Linux 签名候选

在 `main` 手动运行 **Sign CRS Linux Worker candidate**。工作流复用 Worker Linux 七档验收，通过后在现有的 `worker-release` 环境签名。管理员须另行配置代码签名证书 DER 的 SHA256，变量名为 `WORKER_LINUX_PUBLISHER_SHA256`。使用内部 CA 时，可为签名后复验设置 `WORKER_LINUX_TRUSTED_CA_PEM`。工作流上传候选压缩包、签名回执和 CMS 分离签名为一个可下载的 Actions 产物。

从 GitHub Releases 安装时使用 `CRS.Worker.Service-linux-x64.tar.gz`、`linux-candidate.txt` 和 `linux-candidate.txt.p7s`，将下方示例中的归档名称换成下载的发行文件名。

首次启用时，先在 GitHub 配置受保护的 `worker-release`，并登记上一节的 PFX 环境密钥。管理员可用下列命令从发布证书的公有 PEM 计算指纹。目标机通过独立渠道取得该指纹和所需 CA 证书。

```bash
openssl x509 -in publisher.pem -outform DER | sha256sum
```

在目标机普通用户的私有工作目录，用受信仓库中的验签脚本展开候选。发布者证书指纹来自发布管理员的独立渠道。目标系统须信任签名证书链。若使用内部 CA，可将独立获得的 CA 文件路径设为 `SSL_CERT_FILE`。

```bash
bash tools/background/linux/Expand-WorkerLinuxCandidate.sh \
  "$bundle/crs-worker-trial-linux-x64.tar.gz" \
  "$bundle/linux-candidate.txt" "$bundle/linux-candidate.txt.p7s" \
  "$publisher_sha256" "$private_work/candidate"
```

验签输出包括签名绑定的版本、源码提交、压缩包和内部清单指纹。核对预期版本和提交后，用输出的 `manifest_sha256` 作为同一候选目录的可信清单指纹，进入现有的 Linux 首装、事务升级或恢复式首装。生产上线还需满足 [发布验收](../validation/RELEASE_ACCEPTANCE.md)。 [Linux 操作入口](../../tests/README.md#linux-worker-迁移验证) · [OpenSSL CMS 校验](https://docs.openssl.org/3.0/man1/openssl-cms/)

### Windows 安装与升级

采用 C# 安装器的发行在 Windows x64 上双击 `CRS-Worker-Setup-x64.exe` 并确认管理员提示。向导释放经过清单摘要绑定的载荷，由共享安装管理器执行首装、升级和健康检查。Worker、插件 Runner 及管理器均自带运行时。管理员可使用部署 ZIP 中的 `installer\CRS.Installer.Windows.exe` 离线操作，命令及可信摘要见包内中文说明。

2.0.5 及更早的历史发行继续按对应版本的发行说明操作。历史部署包中的 `Deploy-Worker.cmd` 有系统级 PowerShell 7 和 .NET 10 前置条件。

本地构建新向导使用 `New-WorkerWindowsDeployment.ps1 -BuildInstaller -InstallerManagerDirectory <自包含管理器目录>`，并传入自包含的 Worker ZIP。构建机需要 Inno Setup 6.7 或更新版本。管理员可用 `-InnoCompilerPath` 指定 `ISCC.exe`。安装与维护命令见[安装工具手册](../../src/Installer/README.md)。

一键包包含 Worker ZIP 和发行时写入的 SHA-256。2.0.3 的实际可升级来源以该发行包内 `release.json` 的 `upgradeFromVersions` 为准；部署前必须检查候选清单，不得沿用 2.0.2 的来源列表。管理员单独部署 Worker ZIP 时，从可信发行渠道取得 [SHA256SUMS.txt](https://github.com/sword0880/CRSTool/releases/download/worker-v2.0.3/SHA256SUMS.txt)，将无签名 Worker ZIP 对应的哈希作为 `$trustedHash`，再执行以下命令。

```powershell
.\tools\background\Deploy-WorkerWindows.ps1 -Version 2.0.3 `
    -ArchivePath 'C:\Deploy\CRS.Worker.Service-win-x64-unsigned.zip' -ArchiveSha256 $trustedHash
```

脚本在受限暂存目录核验 ZIP 哈希、目标版本和逐文件清单，再根据服务状态调用首装或事务升级。可加 `-VerifyOnly` 先校验包。升级要求版本递增并匹配候选清单允许的来源版本。同一发行已安装时，脚本核对安装清单和健康状态。在一键包目录中用 `worker\Recover-Service.ps1 -Action Status` 查看未完成的升级，恢复无签名发行时加 `-UseRecordedManifestHashes`，由恢复事务核对已记录的发行指纹。

### Windows Worker 插件独立更新

在管理员命令行运行 `CRS.Installer.Windows.exe plugin-archive <插件 ZIP> --archive-sha256 <可信摘要> --plugin <插件 ID>`。先加 `--verify-only true` 可以核对候选包及实际安装基线。管理器核对完整 Worker 指纹、插件索引、作用范围和版本，再复用 Worker 的升级及恢复事务。需要数据库迁移时使用完整 Worker 升级。

以下条目记录历史发行的构建与维护入口：

- `New-WorkerPluginRelease.ps1` 固定支持 `crs.xueqiu-watch` 与 `crs.national-team`，从正式 Worker 基线构建独立插件差分包，并绑定完整 `release.json` SHA-256、可信插件索引和共享 Runner 程序集。
- `Update-WorkerPlugin.ps1` 是通用管理员更新入口；雪球还保留 `Update-XueqiuWorkerPlugin.ps1` 兼容包装脚本。先执行 `-VerifyOnly`，确认候选包、安装基线和文件哈希无误，再在维护窗口执行实际升级。
- 实际升级复用现有 Worker 维护事务：取得维护锁、停止服务、创建数据快照、切换候选包、启动并执行健康检查。独立插件升级不允许数据库/Schema/市场库迁移；需要迁移时必须发布完整 Worker。
- **版本边界：** Worker 2.0.3 的部署 ZIP 在这些通用脚本合并前生成，不包含上述更新入口。当前 main 的 `New-WorkerWindowsDeployment.ps1` 已把 `Update-WorkerPlugin.ps1` 和 `Update-XueqiuWorkerPlugin.ps1` 加入后续部署包。下一次 Worker 发布必须提升为新版本（例如 2.0.4），重新构建并发布，不得复用 `worker-v2.0.3`。

`Install-Service.ps1` 负责只在没有已有服务和程序目录时注册服务。部署入口从已验证的 ZIP 得到清单 SHA-256，再交给首装和升级脚本核对。开发模式必须显式指定 `-AllowDevelopmentPackage`。

事务升级和恢复共用 `WorkerUpgradeTransaction.psm1` 和 `WorkerMaintenance.psm1`，使用固定 Windows 服务名、程序及数据目录和 LocalService 身份。正式升级要求候选声明 `maintenanceFormat=1` 及允许的 `upgradeFromVersions`。安装、升级与恢复均拒绝越界、链接、备用数据流、重复目标、未登记文件及哈希变化。

实际顺序：独占maintenance.lock → 持久Prepared → 禁用SCM自动启动 → 停止服务 → 独占owner.lock → 整棵数据快照及逐文件SHA256核验 → 同级目录暂存并复核包 → 原程序改名保留、候选移入固定活动目录 → Switched → 恢复延迟自动启动并启动候选 → Worker先核验原件/库/密钥备份哈希，再持久Starting/NewFactsPossible=true → 打开密钥/数据库和插件 → Healthy → 管理脚本验证应用健康并显式Committed。

Windows 程序维护目录位于 `%ProgramFiles%\CRS\Maintenance\Background\<事务 ID>`，按 `staged`、`previous`、`failed` 存放程序代次。旧事务由 C# 管理器按原同级目录恢复。维护日志位于`maintenance/upgrade.json`，快照及清单位于`maintenance/<事务ID>/snapshot`和`snapshot.json`。快照包含数据库、WAL/SHM、来源原件、审核及配置文件，排除运行租约、维护租约和维护目录。所有内容留在原有私有 ACL 树内。升级确认成功后只保留最近一份经核对的旧程序 `.previous-<事务ID>`，更早的 Worker 程序备份会清理。数据快照和 `.failed-<事务ID>` 失败候选保留。下一次维护归档已结束日志，禁止覆盖未解决事务。

**当前实现使用原数据目录执行候选迁移，不是候选数据代次副本。** 因此只要候选准备打开数据，就保守视为可能有新事实，不提供候选启动后的旧库自动恢复。任务/插件自身迁移仍须事务化；日志中的Healthy也不代表已经Commit。备份的逐文件验证证明复制完整，不代表备份已完成跨机解密或全部业务Schema独立验收。

恢复操作（先查看Status，按日志选择）：

```powershell
./Recover-Service.ps1 -Action Status
# 继续同一个候选，保留现有全部数据及NewFactsPossible标记；必须先排除原故障。
./Recover-Service.ps1 -Action RetryCandidate -TrustedPublisherThumbprint '<已核验发布者指纹>'
# 仅NewFactsPossible=false时允许，核验原发行后只恢复程序，绝不覆盖现有数据库。
./Recover-Service.ps1 -Action RestorePrevious -TrustedPublisherThumbprint '<已核验发布者指纹>'
# 已Committed或RolledBack，但启动失败：重新校验已确认发行并恢复服务启动。
./Recover-Service.ps1 -Action ResumeConfirmed -TrustedPublisherThumbprint '<已核验发布者指纹>'
```

开发验收可显式用`-AllowDevelopmentPackage`代替生产签名参数。任何失败保持禁用/维护状态并保留现场，不自动覆盖旧库。RetryCandidate能处理第一次目录改名后活动目录暂时不存在的情况；仍不能修复任意业务Schema或替换为另一份候选发行。需要兼容回迁、增量导出或修复包时保持NeedsManualRepair。

RestorePrevious在候选移往failed之后或旧程序移回活动目录之后中断，均可核验目录指纹后重试；模糊目录组合必须拒绝。ResumeConfirmed仅用于结束事务，完整包和发行指纹必须与日志一致，不能借此启动另一发行或覆盖数据库。SCM操作还核验实际服务程序路径、LocalService身份及需要时的自动启动方式。

未解决事务不能卸载或以重装绕过。已结束事务允许卸载保留数据，但重装必须使用日志记录的相同已确认发行指纹；换版本必须走升级入口。新安装保留CMS签名文件，后续维护才能重新校验同一发行来源。

已有数据必须保留service-key.dpapi、全部数据库及WAL/SHM、plugins原始来源和人工审核证据。服务未停止或无法取得独占owner.lock时，普通文件拷贝不构成一致性备份。任务库的Snapshot/Schema1迁移快照仅覆盖任务库，不覆盖ETF市场库、来源策略库、原件及发行清单。桌面PluginHost的UpgradeCoordinator未接到Worker启动路径，不能借此宣称Worker升级已闭环。

出现迁移失败、密钥缺失或版本不兼容时，保留现场，停止任务与服务；不得删除密钥后重建，不得用旧快照覆盖包含新审核/修订事实的库。可重新采集的公开份额不能替代已经保存的来源原件及人工结论。

## 后续完整状态机目标

下表保留完整目标，不能与上面的当前顺序混同。当前尚未实现独立候选数据代次、禁止业务写入的候选健康模式及Schema完整兼容矩阵；现以更保守的访问即标记风险保护数据。

| 阶段 | 进入前必须满足 | 故障后的安全行为 |
| --- | --- | --- |
| Prepare | 安装版本明确；兼容矩阵、发布者、包文件、磁盘容量均通过 | 未改变活动文件，记录拒绝原因 |
| Stop | 控制面进入维护，停止新接收；有界取消/排空全部查询与作业 | 超时则保留旧代次，不能复制仍在写入的库 |
| Backup | 独占数据租约；一致性冻结全部库与原件；记录Schema、插件及应用版本、大小和SHA256 | 缺任何必须文件则不得继续 |
| Stage | 旁路不可变程序目录和候选数据代次；原代次只读保留 | 不能在服务运行时覆盖执行文件 |
| Validate | SQLCipher只读完整性、密钥可访问、所有文件哈希、迁移前置和兼容计划 | 验证失败不启动候选写作业 |
| Switch | 先持久记录Switch意图，再原子替换代次指针 | 重启识别日志与指针两种可能状态，禁止猜测 |
| HealthCheck | 候选先以禁止业务写入方式启动；IPC、所有库、Quartz重建和核心查询就绪 | 无新事实且兼容时受控回退；其他情况进入NeedsManualRepair |
| Commit | 健康验证通过；显式确认代次并保留恢复材料 | 此后任何新事实写入先持久标记，再执行领域事务 |

本方案先Stop再Backup，以整棵后台数据的一致性为前提；若未来改为在线备份，必须提供跨库/原件一致性协议，不能只调换步骤名称。

状态记录必须包含唯一升级ID、前后发行清单哈希、插件版本/契约、数据库代次/Schema、备份文件清单及哈希、阶段、阶段时间、NewFactsPossible和恢复结果。阶段写入须Flush并原子提交；若崩溃无法证明无新写入，按已有新事实处理。恢复入口必须持有与服务相同的数据租约，幂等重试不覆盖未解决日志。

本次新增的隔离 Windows CI 与边界见[升级恢复自动验收记录](../validation/WORKER_UPGRADE_RECOVERY_CI_20261023.md)。工作流覆盖维护文件事务、各关键阶段中断、候选/恢复失败、C# 与 PowerShell 日志互操作，以及测试自有临时目录中的真实 Worker 进程启动。该工作流成功只证明对应自动化覆盖，不证明生产 CMS 签名、真实 SCM 安装生命周期、硬断电/磁盘满、全部插件 Schema 或跨机器恢复已关闭；这些仍是下文列出的发布门槛。

## 跨机器恢复包

阶段 2a 已新增内部一次性授权/审计组件与只读既有密钥入口，见[验证与门槛](../validation/WORKER_RECOVERY_EXPORT_AUTHORIZATION_20261023.md)。尚无生产导出或恢复命令，不得将组件测试通过视为可对真实服务执行灾备。

2026-10-23 第一阶段新增内部内存封装组件及合成拒绝测试，见[ServiceKey 分阶段恢复与安全审查](../architecture/WORKER_SERVICE_KEY_RECOVERY.md)。尚无授权导出、目标重封装/验库或激活入口；ARCH-005 / P0-02 仍为 Open，不得按本文目标执行真实密钥恢复。

恢复包必须独立于个人税务保险库；需要服务身份内显式授权的导出流程。不能为使管理员命令能读取原服务密钥而移除ServiceKey的SID检查。

包中包含一致性数据库/原件、完整应用及插件清单、Schema和逐文件哈希、格式版本、由独立用户恢复凭据保护的可迁移后台主密钥。采用经评审的有认证加密及有界解析，主密钥、恢复凭据均不得出现在命令参数、配置、诊断或明文临时文件中；目标运行时解封后按目标机器DPAPI及实际服务身份重新封装。原机DPAPI密文不能充当可迁移密钥材料。

恢复到全新受限目录，先验证认证、文件完整性、Schema和发行兼容，再打开SQLCipher只读核验全部库；全部通过后才允许切换活动代次及启动调度。错误凭据、篡改、缺失文件、目标非空、目标链接、超大包或未知版本必须保持原数据不变。备份目的地与恢复凭据分别保管。

## 必须留下的验收证据

- 在每个阶段持久化前后强杀；重启只恢复日志声明的代次，或明确进入维护。
- Schema迁移前/中/后、首次新事实事务前/中/后失败；不静默丢弃人工审核、修订或来源原件。
- 无新事实回退同时核对程序集、插件、所有Schema和文件哈希；不能只看SCM Running。
- 错误恢复凭据、篡改包、缺文件、未知Schema、非空目标和目录链接均拒绝且原库不变。
- 在干净Windows主机、不同DPAPI状态及实际LocalService/SID下恢复，查询原有事实与审核证据，再验证调度。

已完成隔离文件事务、真实SQLCipher/DPAPI及测试自有Worker进程的阶段阻断/强杀检查。`tests/Test-WorkerScmUpgrade.ps1`另外用唯一命名LocalService测试服务复用生产事务模块，10项检查覆盖切换失败恢复、成功提交、新心跳事实后拒绝回退、RetryCandidate、ResumeConfirmed和篡改指纹拒绝；测试服务已移除，正式服务状态/路径/进程未改变。两份测试发行来自同一构建，仅版本清单不同，不能当作真实旧新Schema升级证据。安装/卸载/重装全生命周期、全部真实插件库迁移、硬断电/磁盘满和生产签名成功路径尚未完成，ARCH-002仍未关闭；ARCH-005跨机恢复包和干净机器演练也未完成。
