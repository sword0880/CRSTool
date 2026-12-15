# CRS 桌面应用版本发布与交付计划（RELEASE_PLAN）

> **状态：发布流程设计；不表示产品已经获准发布。**
>
> 版本：1.0（2026-10-10）｜适用：.NET 10 / WPF (`net10.0-windows10.0.19041.0`) / SQLite + Dapper / 目标 SQLCipher 加密保险库。
>
> **权威发布状态**以 `../validation/RELEASE_ACCEPTANCE.md` 的验收证据和 `acceptance.json` 为准。现有文档记录 `ReleaseApproved=false`；**只有权利人和业务验收责任人可以最终放行**。本规范不单独变更发布状态，不覆盖 [安全设计基线](security/SECURITY_DESIGN.md)。

## 1. 产品版本与发布策略

| 里程碑 | 对象 | 交付形态 | 最低放行原则 |
| --- | --- | --- | --- |
| `D0` 开发验证 | 开发者/受控测试环境 | 本地 Debug/Release、合成数据 | 能稳定复现计算，明确未实现能力；真实财务数据仅在经允许的受控环境使用 |
| `V1.0` 自用离线安全版 | 单人 | 可离线运行的 Windows 桌面包 | Security P0、旧明文库拒绝、加密备份恢复、核心计算回归通过 |
| `V1.5-beta` 小范围试用 | 少量获邀测试用户 | 签名测试发行包、公开限制说明 | 独立安装/升级、数据隔离、真实样本核验、隐私/许可证核查，不宣称申报结论 |
| `V1.5` 公开桌面版 | 其他投资者 | 签名正式发行包 + 完整发布说明 | 安全、计算正确性、适用性限制、可追溯性、许可证、升级恢复全部满足发布清单 |
| `V2.0+` 可选联网版 | 多设备/在线服务 | 另立设计 | 不在本计划中提前引入注册系统和云端存储 |

**当前约束：** Work 端正在修改加密实现；完成前不要在 PRD/宣传/下载页把 SQLCipher、主密码、恢复密钥、加密导出写为已支持。自用与正式发行的技术分层仍为 `Domain + Application + Security + Infrastructure + Desktop.Wpf` 五个生产项目**目标架构**，实际项目数量需以当次源码与构建结果核验。

## 2. 范围与发布阻断规则

**产品正式名称：**“小财牛”（项目标识 CRS）；**品牌口号：**“财富有数，投资有度”。面向个人提供辅助计算与来源核对，不自动申报，不作唯一税务结论。初期公开版只支持已验证的 IBKR Activity Flex XML 和指定布局的富途 XLSX / 文本 PDF，以及文档列明的普通股票/ETF和部分现金、成本事件。

**以下情况不得声称已获得完整申报金额：**

- 期初 LOT 不真实/不完整，手续费或买卖成本未知，含不支持的公司行动/转仓/衍生品、无法证明 FIFO 顺序；
- 年度文件缺少账户/现金/交易覆盖、跨来源重复、无法核对券商金额；
- 汇率采用临时平均报价或法定折算/年度适用性未获确认；
- 所得来源国、分类、成本认定、**不同市场与证券类型股票转让的特别税制**、可抵免税及法定凭证尚待人工核验；
- 历史复算缺冻结规则/输入/执行证据，或税额状态标记不允许给出预计补税。

继续遵守既有四维状态：`CalculationStatus`、`DataCompleteness`、`ReconciliationStatus`、`UsageLabel`。`Summary.SupplementTax` 不得被 UI 或导出偷换成受门槛限制的 `EstimatedTopUpCny`。适用性验证以 `tax/TAX_RULE_VALIDATION.md` 为准，证据链以 `calculation/CALCULATION_EVIDENCE_SPEC.md` 为准。

## 3. 发布包方案选型

### 3.1 优先建议：自包含文件夹发布（V1.0），正式版再确定安装器

**推荐 V1.0**：`win-x64`、Release、自包含（self-contained）文件夹发布。理由是无需先要求用户安装 .NET Desktop Runtime，便于核查 WPF、SQLCipher、NPOI、PdfPig 和原生依赖是否完整；自用阶段通过手动分发/升级更易控制。**不是已经验证的现成发布产物。**

**拟使用的验证命令（在项目根目录执行）：**

```powershell
dotnet restore CRS.sln --locked-mode
dotnet publish src/Desktop/CRS.Desktop.Wpf/CRS.Desktop.Wpf.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=false `
  -o artifacts/publish/win-x64
```

- 上述命令需要以实际源码 `.csproj` 和包锁配置校验。发布包保留运行所需的配置/资源，不包含私人的 `crs.db`、`settings.json`、日志、报表、样本、密钥或任何真实券商文件。
- 本地桌面候选可用 `tests/Publish-Plugins.ps1 -DesktopOnly -OutputDirectory <新目录>` 打包，包含国家队与雪球的 WPF 入口。后台 Jobs 及其依赖随 Worker 安装。此命令生成框架依赖的开发候选，正式签名和分发方式按对应发行版本验收。
- `desktop-v1.0.0` 自用内部发行采用同一框架依赖的 Windows x64 目录包，运行前安装 .NET 10 Desktop Runtime x64。**Publish CRS Desktop** 工作流执行合成回归、实际包概览和插件导航冒烟，再使用 `worker-release` 环境进行 Authenticode 签名，并签署整个 ZIP 的 SHA-256 清单。ZIP 还包含已采集的第三方依赖声明。
- 目标机从发布管理员独立核验内部证书链和发布者指纹，验证清单签名和 ZIP 的 SHA-256，再解压到新目录并核对 `CRS.Desktop.Wpf.exe` 的 Authenticode 签名。后台功能使用配套的 Windows Worker 2.0.1。独立业务签认、公开分发审核与目标电脑验收仍按发布验收清单记录。
- **暂不默认启用 `PublishSingleFile=true`、裁剪（trimming）或 Native AOT**。WPF/XAML、反射、动态资源及 SQLCipher 原生库在这些优化下需专门测试；“一个 EXE”不应优先于正确打包和故障诊断。
- `self-contained` 带来应用内置运行时的安全维护责任；.NET 运行时安全更新不会自动修补已经交付的独立包，须通过新版本重新发布。
- 初期以 `win-x64` 为发布基线。`win-arm64` 或 x86 只在确有需求且已验证所有依赖（特别是 SQLCipher 原生 DLL）后开放。

### 3.2 V1.5 可选发行渠道（择一为主，不并行复杂化）

| 形式 | 优点 | 代价/风险 | 建议 |
| --- | --- | --- | --- |
| ZIP + 自包含文件夹 | 最容易验证、方便试用 | 更新/卸载需手工处理 | V1.0 自用/内部试用 |
| 签名 EXE/MSI 安装程序 | 桌面常规安装体验、快捷方式、卸载可控 | 自行管理更新、安装器依赖和签名 | V1.5 直接分发可优先评估 |
| ClickOnce | WPF 更新和版本回滚机制成熟 | 需核对发布/签名部署及原生依赖 | 试点期备选 |
| MSIX | 安装/卸载隔离、商店/应用安装器更新 | 包身份、目录/权限/兼容行为须验证 | 有 Store/企业分发需求时评估 |

**官方参考（核对截至 2026-10-10）：**
- [Microsoft：Publish your first Windows app](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/publish-first-app)
- [Microsoft：.NET application publishing overview](https://learn.microsoft.com/en-us/dotnet/articles/core/deploying/)
- [Microsoft：Single-file deployment](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)

Windows 软件分发需验证代码签名证书、签名密钥保管、安装包完整性与信誉提示；不能因为已打 ZIP 就认定为可公开安全分发。

## 4. 版本与兼容治理

应当分别管理下面四种版本，绝不混淆：

| 版本类型 | 示例/来源 | 兼容性政策 |
| --- | --- | --- |
| 应用版本 | `AppVersion`，例如待分配的 `1.0.0` | SemVer 或明确版本规则；发行与实际构建绑定 |
| 税务规则版本 | 当前 `TaxEngine.PolicyVersion = V2-2026-10` | 必须冻结历史口径；规则变更新增版本，不静默改写旧结果 |
| 算法/证据格式 | `FIFO_TOTAL_COST_V3`、`CRS.CanonicalInput.v2`；拟增加 Evidence schema | 使用显式版本验证、固定测试向量；不因名称相近认定兼容 |
| 数据/保险库格式 | SQLite `user_version`、SQLCipher/Key Envelope/Vault Format | 只升级**已受支持的加密保险库**，加密格式与业务 schema 分开管理 |

### 4.1 明文数据库政策：固定决策、无例外

1. 新安全版遇到文件头 `SQLite format 3\0` 等明文库标识时，**拒绝打开和计算**。
2. **不提供**明文 SQLite → SQLCipher 转换、旧库导入或自动迁移选项；不因打不开库而新建覆盖同一路径。
3. 仅经用户明确操作在**新的空目录/不存在的目标文件**创建加密保险库。旧明文库及 `-wal`、`-shm` 保持原样，不自动删除/重命名。
4. 新库不会继承旧历史任务、人工复核、冻结结果。必要时用户重新导入原始富途/IBKR 报表并重新核对，不能保证自动还原全部旧业务状态。
5. 该拒绝规则必须进入启动测试、发布说明和数据隐私提示；安装器不得顺手删除既有用户资料。

### 4.2 加密库间的合法升级路径

**只允许**受支持的加密保险库 `schema N → schema N+1` 或明确支持的加密格式升级。流程应当是：

- 识别 Vault/Envelope/数据库 schema 版本并验证完整性、用户凭证及兼容性；
- 在已解锁状态下创建加密、一致性、可恢复的旧库备份；事先验证备份可以解密/恢复；
- 采用事务/临时目标及版本化迁移步骤，对已加密数据实施结构升级（必要时使用新加密临时库），**不留下明文数据库临时副本**；
- 失败时恢复旧加密保险库，输出脱敏错误；禁止失败后强制初始化或抛弃历史数据；
- 完成后校验业务金额、任务数量、历史版本、证据摘要及备份恢复；
- 用户更换电脑仅通过**加密备份恢复**，不绑定 Windows SID 或 DPAPI 作为唯一恢复条件。

**兼容矩阵由实际测试建立**：最低支持的旧加密 Vault 版本、是否需要分步升级、是否有可用回滚包，不得在实现前写成已兼容。旧 `CRS.CanonicalInput.v1`/旧结转 `Version=1` 不是自动兼容承诺；沿用 `AR-05` 门槛。

## 5. 发布门禁（分层，不以覆盖率代替正确性）

| Gate | 审核领域 | 最低证据/动作 | 阻断关联 |
| --- | --- | --- | --- |
| `G0` | 构建与架构 | 零错误 Release 构建、包锁还原、五项目目标依赖检查、安全测试项目存在且通过 | SEC-00 / `Verify-Architecture.ps1` |
| `G1` | 数据安全 | 主密码/恢复密钥、SQLCipher、**离线 TOTP/扫码绑定/原子防重放/MFA 恢复码**、旧明文库拒绝、10 分钟锁定、加密一致性备份、跨设备恢复、敏感信息与日志扫描全部通过 | SEC-01～06 |
| `G2` | 业务正确性 | FIFO 金额/费用守恒、真实 IBKR/Futu 全年及期初/现金/收入基准、多账户归并、反例、不确定值/状态门槛通过 | AR-06/07/12 |
| `G3` | 可追溯与复算 | 输入一致性、规范化契约、执行版本/输出摘要、历史冻结、原子导出、旧版阻断用例通过 | AR-03/05/08/09/10/11 |
| `G4` | 税务适用边界 | `tax/TAX_RULE_VALIDATION.md` 规则状态与限制清楚；对未签认场景（含股票转让特别税制）不声称最终税额/可直接申报 | AR-06、TAX |
| `G5` | 依赖与法律 | 所有最终分发 NuGet + 原生二进制的许可证/NOTICE 核验；本项目许可证确定；隐私、用户条款和非税务建议声明通过审阅 | AR-12 / SEC-09 |
| `G6` | 打包/安装 | 签名、干净 Windows 设备安装、离线运行、卸载后用户数据政策、升级回滚、数据库不被覆盖、AV 兼容测试 | SEC-08/09 |
| `G7` | 性能与稳定性 | 业务认可的耗时/内存阈值、万级/十万级合成与真实样本、异常/取消/磁盘满测试 | AR-12 |
| `G8` | 最终批准 | 发布证据完备，责任人签字/确认，`acceptance.json` 实际更新为批准状态 | **只有有权人员能放行** |

**安全、业务、法律门禁不互相替代。** 例如：单元测试 100% 通过不能抵销税务口径未验证；SQLCipher 完成不能证明导出 Excel 已加密；法规条文存在不能证明业务场景已签认。

### 5.1 当前验收基线（历史记录，非目标承诺）

根据所提供的 `../validation/RELEASE_ACCEPTANCE.md`（2026-10-10 版记录）：

- 已有 `./tests/Run-ReleaseAcceptance.ps1 -Smoke`，可使用 `-RealManifest` 注入独立真实样本基准。
- 一次历史 Release 回归零错误、WPF 冒烟通过；在原**四项目**构建下生产代码行覆盖率记录为 **88.14%**。加上 `CRS.Security` 后必须重新统计，不可沿用旧数。
- 历史合成 1 万 / 10 万笔三次中位耗时约 **401 / 3779 ms**；不含 WPF/SQLite/Excel 的全过程，且当时**未设正式阈值**。
- 共有 48 项依赖记录，其中 10 项 OpenTK 相关包元数据缺明确许可证声明；需核对所发布具体版本和原生依赖。当前项目自身尚无发布用 LICENSE 决策。
- 真实全年样本、正式性能/内存阈值、最终许可证与隐私发布审核**仍待完成**；不可按一次历史验收结果宣布公开放行。

## 6. 必须运行的交付测试

### 6.1 构建与业务基线

```powershell
# 已存在的验收入口（具体参数以当前脚本为准）
./tests/Run-ReleaseAcceptance.ps1 -Smoke

# 真实样本路径仅示意；不得把真实券商文件加入仓库
./tests/Run-ReleaseAcceptance.ps1 -Smoke `
  -RealManifest 'D:/本地验收/real-sample.json'
```

- 真实样本 JSON 的人工基准必须独立确定，不得将程序输出倒填为预期。
- 发布包在**脱离开发机**的干净 Windows 10/11 测试机上运行：首次创建保险库、退出重启、恢复密钥/密码错误、备份换机恢复、导入、计算、导出。
- 检查高 DPI（100/125/150/200%）、不同中文/英文 Windows 区域文化、UTC/本地时区、缺少 Internet、非管理员账户和受限目录。
- 用真实打包产物测试 SQLCipher 原生 DLL 是否在用户机器加载，不能只测试 Visual Studio F5。

### 6.2 必测故障场景

| 场景 | 必须结果 |
| --- | --- |
| 发现旧明文 `crs.db`（含 WAL/SHM） | 明确不支持；**不读、不迁、不删、不覆盖**；仅新空目录建库 |
| 密码错误/恢复密钥错误/加密库损坏 | 拒绝解锁；不回退普通 SQLite，不自动重建 |
| TOTP 未绑定/错误/被重放/并发消费 | 正常业务入口保持关闭；绑定必须首码确认；同一步原子消费仅一次成功 |
| 手机丢失/恢复码已使用/旧备份恢复 | 仅允许显式恢复流程；一次性恢复码不可重用，恢复后必须重新绑定；警告旧备份残留凭证 |
| 锁屏/休眠/超时与后台任务竞态 | 会话失效且写入/导出不能越权完成 |
| 保险库结构升级失败 | 原加密库和加密备份可恢复，原历史任务不丢失 |
| 源文件导入中被外部改写 | 输入摘要与解析使用同一不可变字节或显式失败 |
| 导出磁盘满/取消/同名目标存在 | 不留半成品文件，不静默覆盖原文件 |
| 完整快照缺失/旧版本重放 | 仅冻结查看或明确阻断，不假定用当前规则可重算 |
| 真实证券事件超出支持范围 | 显示准确问题代码及局部结果限制，不编造零金额 |
| 有抵免但缺有效凭证/来源国家未知 | 预计补税保持未知，不能宣传为已审核结果 |
| 压缩包损坏/签名失败/更新中断 | 拒绝不可信包；旧应用与已加密用户数据仍可使用 |

## 7. 签名、供应链和隐私发布要求

- **供应链**：使用受版本锁定的 NuGet 包；维护最终发布依赖 BOM（含原生 SQLCipher、许可证、哈希和出处）；对 CVE/不受维护依赖建立复查流程。包锁只限定版本，并不能单独证明安全。
- **许可证**：第三方商业使用、归属、源代码/NOTICE 分发义务需逐库审核；不得因为 GitHub 开源就假定所有依赖均为 MIT。正式决定项目自身许可证和免责声明。
- **签名**：为发行安装包/可执行文件按分发渠道进行可信签名；签名私钥不得存在 Git 仓库或打包产物中；发布清单保存包 SHA-256 和签名验证结果。
- **隐私**：默认本地离线；明确仅用户主动触发 IBKR Flex 下载时发出相应 HTTPS 请求；**不采集真实交易数据做遥测或故障上报**，除非另有单独知情同意和严格数据最小化设计。
- **客服/反馈**：只允许脱敏诊断包，禁止索取主密码、恢复密钥、完整税务报表；为用户提供本地删除/导出/备份说明以及公司受管终端风险提示。
- **安全说明**：加密保护静态数据，不宣称防护具有高权限的终端管理系统读取运行时已解密内容。
- **法律与业务表述**：所有产品描述统一为“辅助测算”，对未核验规则展示限制，不声称依法自动申报或保证税额准确。

## 8. 更新分发、回滚与用户数据政策

1. 应用二进制、用户数据库、密钥封装信息、配置/缓存和备份相互独立；更新包不携带个人数据。
2. 下载安装与文件完整性、签名核验由明确选定的发行机制实现；不得自动执行无法验签的更新。
3. 数据库结构/保险库格式变更前先验证解锁与加密一致性备份；失败时回滚结构或恢复旧备份。
4. **应用二进制回滚 ≠ 数据格式回滚**。发布前提供受支持版本的兼容矩阵；如果旧版不支持新保险库格式，应明确阻断而不能错误读取。
5. 旧版明文 SQLite 完全不纳入新安全版的数据升级路径。
6. 卸载默认**不自动删除用户个人保险库或备份**；若提供“清理个人数据”功能，须经二次确认并披露云同步/备份/SSD 残留不可保证物理擦除。
7. 对安全和计算错误准备撤回/下架版本、冻结自动更新、受影响版本标识、客户通知、恢复旧加密备份和重新计算的应急流程。

### 8.1 GitHub 更新接入

- Windows Worker 当前公开发行是 2.0.3 无签名版，资产包括 `CRS-Worker-Setup-x64.exe`、`CRS-Worker-Windows-Deploy.zip`、无签名 Worker ZIP 和 `SHA256SUMS.txt`。安装程序与一键部署 ZIP 共用同一已校验载荷；桌面「后台版本与更新」负责 Worker 发行发现/引导，不代表 WPF 会自动更新 Worker 插件。 [部署指南](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)
- Linux Worker 当前公开发行仍为 2.0.1 内部签名版，按[部署指南](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)手动安装或升级；Linux Worker 应用内自动更新仍未实现。
- 当前公开 WPF 发行是 `desktop-v1.0.1`，无签名 ZIP + `SHA256SUMS.txt`，发行说明要求手动下载、核验、解压和运行；该 Release 没有 `CRS-Desktop-Setup-x64.exe`。当前 main 的 WPF 项目版本已提升到 1.0.2，尚未发布。
- WPF 1.0.2 源码的 `DesktopUpdateService` 在解锁后查询 `desktop-vX.Y.Z` 正式发行，过滤草稿/预发布/不完整资产，后台下载 ZIP 与校验清单，核对资产摘要、长度和 SHA-256，并复用已验证缓存。下载完成后用户在左下角点击「安装更新」并确认安装/重启；不是静默安装。新版安装到 `%LOCALAPPDATA%\\CRSTool\\DesktopVersions\\<版本>`，切换开始菜单快捷方式，保留旧程序目录。
- 当前桌面发布工作流已加入无签名 ZIP/`SHA256SUMS.txt` 生成及 Inno Setup per-user 安装程序构建步骤；这只说明下一次桌面发行的流水线配置，不能把尚未上传的安装程序描述为 1.0.1 已有资产。应用内更新仍直接从已校验 ZIP 安装到版本目录，不调用 Inno Setup。
- 无签名发行须提供 `SHA256SUMS.txt`。客户端核对文件名、下载长度、SHA-256 和 GitHub 提供的资产摘要（如有），安装前重新校验缓存并核对程序集版本。无签名包的信任来源是指定的 GitHub 仓库和 HTTPS，不等同于代码签名或发布者身份认证。若发行同时提供 `SHA256SUMS.txt.p7s`，仍需配置 Windows 证书链以及 `HKCU\\Software\\CRS\\DesktopUpdates` 的 `PublisherSha256`，以校验 CMS 签名和 EXE 的 Authenticode。
- 目标机仍需验证跨版本安装、旧版保留、快捷方式切换、插件和保险库兼容；从旧程序目录启动可回退程序，但数据格式能否回退以备份和版本兼容说明为准。

### 8.2 雪球桌面插件独立发行

- **当前状态（2026-12-15）**：客户端通道、独立打包脚本和包校验/启动回退逻辑已进入 main；GitHub Releases 尚未发现 `plugin-xueqiu-watch-v*` 资产。不得将“代码已实现”写成“插件已发布”。
- 首期发布观点追踪的桌面组件，沿用现有插件数据格式和 Worker 查询协议。用户在「插件管理 → 检查观点追踪更新」下载兼容版，下载完成后点「重启 WPF」。安装包继续自带基础插件。
- 用已还原 NuGet 依赖的源码和目标 WPF 发行版的解压目录打包。打包脚本从目标发行读取 WPF 版本，使用该发行的共享组件编译插件，生成 ZIP 和 SHA-256 清单。

  ```powershell
  ./tools/desktop/New-XueqiuDesktopPluginRelease.ps1 -DesktopDirectory C:/CRSTool/desktop -PluginVersion 1.0.1 -OutputDirectory C:/CRSTool/xueqiu-1.0.1
  ```

- 将 ZIP 附到 `plugin-xueqiu-watch-vX.Y.Z` 正式 Release。文件名包含目标 WPF 版本。客户端用官方仓库 API 提供的 SHA-256 校验 ZIP，并在加载前核对逐文件哈希和目标 WPF 共享组件。修复已发行安装包时使用新的插件版本。
- 每个 WPF 构建独立保存插件选择。准备新的 WPF 完整包时，应捆绑已通过验收的最新兼容插件。通过页面验证后才确认新版。校验失败时直接使用上一个可用版本。新版已开始加载后若启动失败，先恢复旧版选择，再重启 WPF。

### 8.3 雪球 Windows Worker 插件独立发行

- **当前状态（2026-12-15）**：`New-XueqiuWorkerPluginRelease.ps1`、通用 `New-WorkerPluginRelease.ps1` 和管理员更新脚本已进入仓库；尚未确认独立 Worker 插件 Release 资产已发布。升级仍由管理员在维护窗口执行，不是 Worker 自动在线更新。
- 独立 ZIP 可作为同一 `plugin-xueqiu-watch-vX.Y.Z` 发行的另一份资产。它包含雪球后台插件、更新后的可信索引和候选发行清单。文件名标明 Worker 版本和基线摘要前缀，安装时比对完整摘要。
- 从正式 Windows Worker 发行解压出基线目录，从已核验的发行取得 `release.json` 的 SHA-256。构建前还原雪球后台插件的 NuGet 依赖，再使用基线的 Runner 共享程序集构建插件。

  ```powershell
  ./tools/background/New-XueqiuWorkerPluginRelease.ps1 -BaselineDirectory C:/Deploy/WorkerBase -BaselineManifestSha256 $baselineHash -PluginVersion 1.0.1 -OutputDirectory C:/Deploy/XueqiuWorker-1.0.1
  ```

- 管理员在运行 Worker 的 Windows 电脑上使用当前部署工具中的更新脚本。先带 `-VerifyOnly` 模拟组装并核对候选，确认维护窗口后执行升级。摘要来自正式发行的校验清单。

  ```powershell
  ./tools/background/Update-XueqiuWorkerPlugin.ps1 -ArchivePath $pluginZip -ArchiveSha256 $pluginHash -VerifyOnly
  ./tools/background/Update-XueqiuWorkerPlugin.ps1 -ArchivePath $pluginZip -ArchiveSha256 $pluginHash
  ```

- 升级流程先核对安装基线和影响范围，再用现有维护流程停机、备份、切换并检查插件健康。只有雪球后台插件版本递增，Worker 二进制、其他插件和业务数据均沿用现有版本。维护中断时用 `Recover-Service.ps1 -Action Status` 查看状态。有写入可能时保留候选数据，沿用 `RetryCandidate -UseRecordedManifestHashes` 继续原候选。

### 8.4 国家队插件独立发行

- **当前状态（2026-12-15）**：国家队桌面/Worker 包构建与校验入口已进入 main；尚未确认 `plugin-national-team-v*` 独立发行资产已发布。桌面激活需重启 WPF；Worker 更新需管理员维护窗口。
- 国家队的桌面 ZIP 和 Windows Worker ZIP 可作为 `plugin-national-team-vX.Y.Z` 的独立资产。客户端在「插件管理」中选中国家队，再检查并下载适合当前 WPF 发行的桌面更新。重启 WPF 后验证页面和导航，失败时使用已确认的旧版本。
- 发行前分别核对目标 WPF 和 Worker 的共享程序集。Worker ZIP 绑定目标 Worker 的完整发行指纹，组装时核对雪球及其他插件的索引和文件哈希。

  ```powershell
  ./tools/desktop/New-DesktopPluginRelease.ps1 -PluginId crs.national-team -DesktopDirectory C:/CRSTool/desktop -PluginVersion 2.0.1 -OutputDirectory C:/Deploy/NationalTeamDesktop
  ./tools/background/New-WorkerPluginRelease.ps1 -PluginId crs.national-team -BaselineDirectory C:/Deploy/WorkerBase -BaselineManifestSha256 $baselineHash -PluginVersion 2.0.1 -OutputDirectory C:/Deploy/NationalTeamWorker
  ./tools/background/Update-WorkerPlugin.ps1 -PluginId crs.national-team -ArchivePath $pluginZip -ArchiveSha256 $pluginHash -VerifyOnly
  ```

- 国家队代码更新要求沿用现有 Worker 查询契约和存储结构。独立 Worker 更新会校验现有迁移入口，并拒绝带存储迁移计划的候选。需要变更市场库或原件存储结构时，使用现有 Worker 维护发行，单独验证快照、迁移回执和恢复流程。

## 9. 发布产物目录和元数据（建议）

```text
artifacts/
  publish/
    win-x64/                      # 干净 self-contained 产物，不含任何个人数据
  acceptance/
    acceptance.json                # 现有验收入口生成的实际状态
    build.log
    benchmark.json
  release/
    <version>/
      CRS-win-x64-<version>.zip     # 或后续签名安装包
      SHA256SUMS.txt
      RELEASE_NOTES.md
      dependency-inventory.csv
      THIRD_PARTY_NOTICES.txt
      release-manifest.json
      signing-verification.txt
      release-approval.md
```

建议 `release-manifest.json` 包括 `AppVersion`、`GitCommit`、`BuildId`、`TargetFramework`、`RID`、`SelfContained`、`PackageHash`、`Signer`、`TaxPolicyVersion`、`FifoAlgorithmVersion`、`EvidenceSchemaVersion`、`VaultFormatVersion`、`SchemaVersion`、`AcceptanceReportDigest` 及批准人；**实际值均由构建过程采集**，不得手填未实现的版本号。

## 10. 发行版本说明模板

每次发布至少填写以下内容，并写入 `RELEASE_NOTES.md`：

```markdown
# CRS <版本> 发布说明

发布渠道：内部自用 / 邀请测试 / 公开发行
应用版本 / 构建标识：<实际构建值>
支持 Windows / CPU：<实测>
支持券商与文件格式：<实际列表>
支持业务类型及不支持事件：<实际范围>
税务公式、FIFO、汇率与证据版本：<实际值>
数据库政策：拒绝明文 SQLite；已加密库兼容范围：<实测版本>
备份/恢复/升级注意事项：<实测>
已知影响计算结论的问题：<编号及用户提示>
许可证 / 隐私 / 网络行为：<核验链接>
包哈希 / 签名信息：<真实检验结果>
验收证据与审批：<路径、审批人、日期>
```

**发布停止条件：** 如果 `ReleaseApproved=false`、安全基线未完成、真实独立验收未通过、计算法律适用性披露不足、主要分发依赖许可证未核实或安装回滚失败，均不得对外宣称“正式版已验收通过”。可以继续内部开发、修复与受控验证。

---

## 11. 与现有文档及 Work 并行实施的协作边界

| 文件 | 职责 | 本次与 Work 并行的注意事项 |
| --- | --- | --- |
| `security/SECURITY_DESIGN.md` | 密码、密钥、SQLCipher、锁定、备份、拒绝明文库 | **由 Work 的安全实施实际结果更新**，本文件不重复定义密码学接口 |
| `tax/TAX_RULE_VALIDATION.md` | 具体税务规则的法律适用/验收 | 不直接改 `TaxEngine` 公式；先完成差异矩阵和样例 |
| `calculation/CALCULATION_EVIDENCE_SPEC.md` | 证据封套、一次读取、冻结、输出摘要和复算 | 不绕过应用解锁；加密库下保存证据 |
| `../validation/RELEASE_ACCEPTANCE.md` | 现有发布门禁及结果 | 只有在真实运行/验收后同步修改，不凭计划更改批准状态 |
| `KNOWN_ISSUES.md` | AR / SEC 事项唯一任务跟踪入口 | 实施后补验收证据和状态，避免创建平行任务清单 |
| `PRIVACY.md` | **当前**个人数据存储/网络事实 | Work 完成后按实测更新，不提前宣称已加密 |
| `../architecture/PROJECT_STRUCTURE.md` / `../architecture/SAD.md` | 实际分层及设计目标 | 创建 `CRS.Security` 后以当前源码引用核实 |

**推荐执行顺序**：Work 完成并测试 SEC-00～06 → 真实样本及税务规则核验（AR-06/12）→ 计算证据与严格复算（AR-03/08/09/10/11）→ 发行试点、许可证/隐私和打包验收 → 公开版最终审批。可以并行写测试与验证资料，但**不要并行编辑 Work 正在改写的安全实现文件**。


### TOTP 发布门禁新增项（P0）

[离线 TOTP 认证规范](security/SECURITY_AUTH_SPEC.md)为认证专项契约；与[安全设计基线](security/SECURITY_DESIGN.md)、`KNOWN_ISSUES.md` 配套。`G1` 须有 `AUTH-01`～`AUTH-18` 的可审计结果，至少覆盖 RFC6238、Microsoft Authenticator 断网互操作、绑定失败、TOTP 重放/并发、限制次数、10 分钟锁定、手机丢失恢复、跨机恢复以及不支持明文库。不能因为主密码和 SQLCipher 测试通过就宣布 MFA 已完成。

> 这是从 2026-10-10 Library 文档快照生成的合并候选稿。若正在修改安全/加密规范，先做逐节差异合并，不能覆盖更新中的正文。
