# Worker 升级与恢复约束

状态更新于 2026-12-18。当前最新 Windows x64 正式发行是 [Worker 2.0.5](https://github.com/sword0880/CRSTool/releases/tag/worker-v2.0.5)，资产包含 Inno Setup 安装程序、Windows 部署 ZIP、自包含无签名 Worker ZIP 和 SHA-256 清单。该发行没有 Linux x64 生产资产；此前 Linux 内部签名发行不代表 2.0.5 已完成 Linux 发布。请以具体发行页的资产清单为准。目标机的 SCM/systemd 生命周期、断电、磁盘满及跨机恢复按[发布验收](../validation/RELEASE_ACCEPTANCE.md)取证。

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

### Windows 安装、升级、插件与恢复

Windows Worker 的正式用户维护统一使用 C# 安装管理器和 Inno Setup 安装包，不再调用 PowerShell 执行首装、升级、恢复、插件更新或冷备维护。

首次安装/升级优先运行发行资产 `CRS-Worker-Setup-x64.exe`。离线运维可使用部署 ZIP 中的 `installer\\CRS.Installer.Windows.exe`，按包内中文说明核验发行清单 SHA-256 后执行：

```text
CRS.Installer.Windows.exe status
CRS.Installer.Windows.exe verify <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe install <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe deploy <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe upgrade <发行包目录> --manifest-sha256 <可信摘要>
CRS.Installer.Windows.exe recover Status
CRS.Installer.Windows.exe recover RetryCandidate
CRS.Installer.Windows.exe recover RestorePrevious
CRS.Installer.Windows.exe recover ResumeConfirmed
CRS.Installer.Windows.exe deploy-archive <Worker ZIP> --archive-sha256 <可信摘要>
CRS.Installer.Windows.exe plugin-archive <插件 ZIP> --archive-sha256 <可信摘要> --plugin crs.national-team
CRS.Installer.Windows.exe cold-enter --manifest-sha256 <已安装发行的可信摘要>
CRS.Installer.Windows.exe cold-resume --manifest-sha256 <已安装发行的可信摘要>
CRS.Installer.Windows.exe uninstall
```

发行包 SHA-256 必须从独立可信渠道取得。管理员操作需要提升权限；不得通过删除数据目录、重装服务或复制旧快照绕过未决事务。卸载保留 `ProgramData\\CRS\\Background` 中的数据与密钥，存在未决事务或冷恢复标记时拒绝执行。

插件独立更新使用 `plugin-archive`，管理器核对完整 Worker 基线、插件索引、作用范围、版本及包哈希，再复用受保护的 Worker 维护事务。独立插件更新不执行数据库 Schema 迁移；涉及数据库迁移时必须发布完整 Worker。

冷备停写和恢复由 `cold-enter` / `cold-resume` 管理。冷恢复标记跨重启保留；只有在确认导出/恢复操作结束后，才由管理员显式恢复 Windows 调度。

PowerShell 只保留构建、打包、验收及历史兼容辅助用途。旧的 `Upgrade-Service.ps1` 和 `Enter-WorkerColdRecovery.ps1` 已移除。仓库内的 `WorkerMaintenance.psm1`、`WorkerUpgradeTransaction.psm1` 暂时仅供历史事务格式兼容测试和构建辅助，不属于正式用户维护入口，也不会进入正式 Worker 安装包。

**当前实现使用原数据目录执行候选迁移，不是候选数据代次副本。** 因此只要候选准备打开数据，就保守视为可能有新事实，不提供候选启动后的旧库自动恢复。任务/插件自身迁移仍须事务化；日志中的Healthy也不代表已经Commit。备份的逐文件验证证明复制完整，不代表备份已完成跨机解密或全部业务Schema独立验收。

恢复操作先查看状态，再按持久事务日志选择动作：

```text
CRS.Installer.Windows.exe recover Status
CRS.Installer.Windows.exe recover RetryCandidate
CRS.Installer.Windows.exe recover RestorePrevious
CRS.Installer.Windows.exe recover ResumeConfirmed
```

开发包、正式发行摘要和发布者信任均由 C# 安装管理器按当前命令策略验证。任何失败保持禁用/维护状态并保留现场，不自动覆盖旧库。RetryCandidate可继续同一候选；RestorePrevious仅在确认没有新事实且原发行/快照证据一致时允许；ResumeConfirmed只恢复日志已确认的代次。不能修复任意业务Schema或替换为另一份候选发行。需要兼容回迁、增量导出或修复包时保持NeedsManualRepair。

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

本次 Windows C# 安装器与升级/恢复 CI 的边界见[升级恢复自动验收记录](../validation/WORKER_UPGRADE_RECOVERY_CI_20261023.md)。工作流覆盖 C# 安装器首装/升级矩阵、事务关键阶段中断、候选/恢复失败和测试自有临时目录中的真实 Worker 进程启动。PowerShell 旧事务模块只用于历史格式兼容测试，不再作为正式事务执行引擎。该工作流成功只证明对应自动化覆盖，不证明生产 CMS 签名、所有真实 SCM/DPAPI/ACL 环境、硬断电/磁盘满、全部插件 Schema 或跨机器恢复已关闭；这些仍是下文列出的发布门槛。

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


### Windows Worker 发行兼容范围

正式发布工作流不再接收手工 `upgrade_from`。目标版本及最低可升级版本取自 `src/Worker/WorkerVersion.props`，自动生成发行清单兼容范围及旧工具兼容列表。当前政策限于同一 major.minor 补丁系列，跨系列必须重新评估迁移与兼容策略。旧发行包仍遵循原清单，不重新修改已发布的摘要或资产。2.0.10 遗漏 2.0.9 的原包不能用于该升级；以通过验收的新发行替代。
