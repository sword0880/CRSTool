# CRS Windows 安装目录治理与清理整改方案

> 状态：**待实施方案**（本文件记录现场审计发现和目标，不代表已经执行清理或完成代码整改）  
> 现场审计日期：2026-12-25  
> 审计对象：`C:\\Program Files\\CRS`  
> 关联设计：[Windows 安装与维护架构](WINDOWS_INSTALLER_REFACTOR.md) · [版本升级目标架构](UPDATE_ARCHITECTURE.md) · [架构整改主计划](ARCHITECTURE_REMEDIATION_PLAN.md)

## 1. 背景与整改目标

CRS 已采用 WPF Desktop、Windows Worker Service、独立 C# 安装管理器和按事务执行的升级/恢复机制。随着 Desktop 多版本并存、Worker 插件独立更新以及安装恢复能力增加，Program Files 下同时出现正式运行目录、版本目录、安装器入口和事务暂存/恢复副本。

2026-12-25 的一台 Windows 现场机器显示，`C:\\Program Files\\CRS` 下四个一级目录合计约 **2,275.76 MB（约 2.22 GiB）**、**2,635 个文件**：

| 一级目录 | 文件数 | 占用 | 现场观察 |
| --- | ---: | ---: | --- |
| `Desktop` | 880 | 963.03 MB | 包含 1.0.13、1.0.14、1.0.15、1.0.16 和 maintenance 安装器目录 |
| `Background` | 584 | 417.27 MB | 包含 Plugins、Runner、Mihomo 等运行组件 |
| `Maintenance` | 973 | 816.90 MB | 包含 Background/previous 与 Desktop/staged 两组大体积事务目录 |
| `WorkerInstaller` | 198 | 78.56 MB | 安装器相关文件，具体用途需结合调用链核实 |

本次整改不是单纯追求删除文件或压缩磁盘占用，而是要明确每类文件的所有权、生命周期、清理条件和恢复责任，避免：

1. 已提交安装事务的 staged/previous 副本无限期留存，造成重复占用；
2. Desktop 旧版本超出既定保留策略；
3. Windows 安装载荷携带当前 Windows 运行不需要的其他平台原生库或调试符号；
4. 安装器、维护器、缓存和恢复证据混放，导致目录职责难以识别；
5. 清理逻辑误删正在运行、未决事务、回滚证据或用户数据。

**禁止以本方案代替事务状态核验。当前现场目录不得在完成只读诊断和恢复安全检查前手工删除。**

## 2. 现场审计证据与问题描述

### 2.1 一级目录与子目录分布

现场递归审计得到以下主要子目录：

| 父目录 | 子目录 | 文件数 | 占用 |
| --- | --- | ---: | ---: |
| Maintenance | Background | 582 | 417.11 MB |
| Desktop | 1.0.16 | 385 | 399.78 MB |
| Maintenance | Desktop | 391 | 399.78 MB |
| Desktop | 1.0.15 | 384 | 399.63 MB |
| Background | Plugins | 132 | 189.23 MB |
| Background | Runner | 198 | 77.30 MB |
| Desktop | maintenance | 14 | 70.46 MB |
| Background | Mihomo | 2 | 58.36 MB |
| Desktop | 1.0.13 | 50 | 46.85 MB |
| Desktop | 1.0.14 | 47 | 46.30 MB |
| Maintenance | WorkerInstaller | 0 | 0 MB |

说明：
- `Desktop\\maintenance`（约 70.46 MB）包含 `CRS.Desktop.Installer.exe`，是已知的 Desktop 本机维护入口，不能与可清理的安装包缓存混为一谈。
- `Maintenance\\WorkerInstaller` 在本次子目录统计中为空；它与一级目录 `C:\\Program Files\\CRS\\WorkerInstaller`（约 78.56 MB）是两个不同路径。不能因前者为空而推断后者无用。
- `Background\\Plugins`、`Runner`、`Mihomo` 是现有运行组件目录，不能仅因占用较大就删除或迁移。

### 2.2 Maintenance 中的事务副本是首要调查对象

现场发现：

- `C:\\Program Files\\CRS\\Maintenance\\Background\\faed163d9a42468f91e4663f762a4093\\previous\\...`，约 417.11 MB；
- `C:\\Program Files\\CRS\\Maintenance\\Desktop\\3bc3383cc3964f5da5666968a86dca5d\\staged\\...`，约 399.78 MB。

两者分别包含 Background 的 previous 内容和 Desktop 的 staged 内容。其体积与当前 `Background`（417.27 MB）及 `Desktop\\1.0.16`（399.78 MB）接近，且最大文件清单中出现与正式目录相同的 Mihomo、插件、.NET 和 SkiaSharp 运行文件。

**问题描述：** Maintenance 中保留了完整或近完整的程序代次副本，现场总量约 816.9 MB。它们很可能是升级事务的回滚代次（previous）和候选载荷（staged），但仅凭目录名、GUID 或最后修改时间无法判断事务是否已提交、恢复是否仍需要这些文件。当前证据只能确认“存在高占用事务副本”，不能直接断言“它们已经过期”或“可以删除”。

现有 Desktop 安装设计明确使用 `Maintenance\\Desktop\\<transaction-id>\\staged` 作为安装暂存目录，并通过事务日志、载荷回执及快捷方式状态处理恢复；因此清理必须服从事务状态和安装器所有权，不能用通用按年龄删除替代。

需要进一步核对：
- Worker/ Desktop 各自事务日志中的 TransactionId、Product、CandidateVersion、PreviousVersion、Stage、提交时间和错误事件；
- staged/previous 目录与事务清单、载荷回执、文件清单/摘要是否匹配；
- 是否仍存在未决事务、恢复标记、安装锁或正在执行的安装/更新进程；
- Desktop 快捷方式实际指向、当前运行进程路径及 Worker 服务 ImagePath；
- 目录是否包含链接、重解析点、异常文件或无法核验的内容。

### 2.3 Desktop 版本保留策略未在现场结果中体现

现场 `Desktop` 下存在：

```text
Desktop/
├── 1.0.13/
├── 1.0.14/
├── 1.0.15/
└── 1.0.16/
```

项目现有文档规定正常情况下保留最新版本和最近一个旧版本；现场同时存在 1.0.13、1.0.14、1.0.15、1.0.16，表明本机目录状态尚未收敛到该目标。

源码中的 `InstalledDesktopVersions.Cleanup` 已有版本目录筛选、安装日志提交态检查、活动/已提交版本保护、链接拒绝和删除失败容错。故本次不能未经调查就认定“缺少清理实现”。需要查明：
- 安装提交后是否确实调用版本清理；
- Worker 后台资料清理是否调用同一版本保留逻辑；
- 当前活动版本、已提交候选版本和快捷方式版本是否影响保留集合；
- 清理是否因安装日志不可信、事务未提交、目录锁定、权限或链接检查而安全跳过；
- 清理跳过是否有诊断日志及 UI 可见原因。

目标是正常已提交状态下保留最新两个可用版本；活动进程、未决事务或恢复证据需要额外保留时，必须记录例外原因，并在条件解除后重新清理，不能永久静默积累。

### 2.4 Windows 安装目录包含其他 RID 的原生库

扩展名统计显示：

| 扩展名 | 文件数 | 总占用 |
| --- | ---: | ---: |
| `.dll` | 1,903 | 1,340.70 MB |
| `.so` | 109 | 535.46 MB |
| `.exe` | 21 | 190.05 MB |
| `.pdb` | 57 | 162.95 MB |
| `.dylib` | 23 | 30.70 MB |

最大文件列表显示 Desktop 版本目录及 Maintenance staged 中存在 `runtimes/linux-*` 原生库；Background 插件目录也存在较大的 `.pdb`，例如国家队插件下的 `libSkiaSharp.pdb`。这些证据说明 Windows 安装树包含多平台运行时资产和调试符号。

**问题描述：** Windows 正式部署目录可能携带当前 Windows x64 运行不需要的 Linux/macOS 原生运行时和调试符号，增加安装包、解压、版本复制和升级暂存体积。是否由项目的 RID 配置、NuGet 运行时资产选择、插件打包流程或归档复制造成，尚需追踪构建链路，不能直接通过现场删除 `.so`/`.dylib`/`.pdb` 修复。

整改原则：
- Windows Desktop/Worker 正式载荷只包含 Windows x64 运行所需文件；
- Linux Worker 继续单独构建和发布对应 Linux RID 资产，不能破坏 Debian/Linux 迁移能力；
- 插件按宿主平台和支持矩阵生成载荷，不能只处理主程序而遗漏插件；
- PDB 不进入普通生产安装载荷，除非某个明确运行场景依赖；自有程序集和必要第三方符号应归档到受控 CI 符号产物，保留版本/提交对应关系；
- 先对比构建输出与正式安装目录，再修改 Publish/Package 规则。

### 2.5 WorkerInstaller 目录职责不清

一级 `WorkerInstaller` 占用约 78.56 MB、198 个文件；最大文件清单中包含 `System.Private.CoreLib.dll`。这可能是自包含安装器/部署工具的必要运行时，也可能存在重复载荷。当前输出没有提供该目录完整文件树和调用引用。

整改前必须确认其入口、服务/快捷方式引用、安装包生成来源、版本升级方式及独立修复场景。不得仅凭名称将其迁移到 Cache 或删除。

## 3. 目标目录职责

目标是让 Program Files 只承载安装后的程序和必要的本机维护入口；用户数据、可再生成缓存、下载包和可恢复事务证据按安全属性分区。以下是目标职责，不要求在本轮一次性迁移所有路径。

### 3.1 Program Files：程序与必要维护入口

```text
C:\\Program Files\\CRS\\
├── Desktop\\
│   ├── <version>\\
│   └── maintenance\\       # Desktop C# Installer / 必要恢复入口
├── Background\\             # Worker 当前程序代次、Runner、Plugins、Mihomo
├── WorkerInstaller\\        # 仅在证明是独立必要安装/修复入口后保留
└── Maintenance\\            # 仅保留必须驻留 Program Files 的维护执行组件
```

约束：
- 不在 Program Files 长期堆积下载 ZIP、重复完整安装包和无归属临时文件；
- `Maintenance\\Desktop\\<transaction-id>\\staged`、Worker previous/staged 等事务目录仍可作为安装器安全恢复所需的短期工作区；是否最终迁移路径必须先评估 ACL、原子移动、磁盘空间和恢复兼容性；
- 不把所有 Maintenance 子目录一概视为缓存，也不将其直接整体清空。

### 3.2 ProgramData：数据、日志、缓存与恢复资料

目标布局建议：

```text
C:\\ProgramData\\CRS\\
├── Data\\
├── Config\\
├── Logs\\
├── Updates\\
├── Cache\\
├── Recovery\\
└── Backups\\
```

每类资料需定义 ACL、所有者、保留期限、是否可重建、是否包含秘密、备份策略和删除授权。数据库、密钥、用户配置、审计日志和业务证据不能归入普通 Cache。事务恢复资料只有在安装器明确支持该位置、权限和原子性后才允许迁移。

## 4. 整改任务与优先级

### P0：事务安全与版本保留闭环

| ID | 任务 | 具体要求 | 验收条件 |
| --- | --- | --- | --- |
| DIR-001 | Maintenance 事务盘点与清理判定 | 增加只读诊断输出，关联 Desktop/Worker 日志、GUID 目录、staged/previous、manifest/receipt、版本和进程/服务路径 | 对现场两个 GUID 事务明确给出 Committed、RolledBack、InProgress、Recoverable、Unknown 之一及证据；Unknown 一律不删 |
| DIR-002 | 事务终结后的暂存清理 | 对已提交或已回滚且恢复窗口关闭的事务，按产品专用策略清理不再需要的 staged/previous；保留最小审计元数据 | 成功事务不会永久保留完整重复载荷；中断/未决事务可恢复；清理失败可重试且不影响运行 |
| DIR-003 | Desktop 两版本保留闭环 | 检查安装器提交后和后台资料清理两条路径是否都执行保留；复核活动版本、快捷方式、日志和锁定目录 | 正常已提交状态仅保留最新两个可用版本；旧进程/未决事务形成有期限或可观察的例外；清理失败显示原因并可重试 |
| DIR-004 | 清理安全边界 | 所有清理在统一安装锁/维护锁下执行，二次核对路径、事务状态、进程占用、服务状态、重解析点和文件清单 | 不删除运行中/被占用版本、未决事务、无法核验目录、数据库、密钥、配置和日志；清理动作幂等且可审计 |

### P1：安装载荷瘦身与目录职责

| ID | 任务 | 具体要求 | 验收条件 |
| --- | --- | --- | --- |
| DIR-005 | Windows/Linux RID 分包 | 审计 Desktop、Worker、插件的 csproj、RuntimeIdentifiers、Publish 命令和打包脚本；Windows 包按 win-x64 发布，Linux Worker 按目标 Linux RID 单独发布 | Windows 正式安装树无不需要的 Linux/macOS 原生运行时；Linux 资产独立存在且通过 Linux 发布/运行测试 |
| DIR-006 | PDB 与符号归档 | 找出 PDB 被复制进正式包的来源；将必要符号归档为版本绑定的 CI 产物 | 正式 Windows 安装载荷不含不必要 PDB；故障诊断仍能按产品版本/提交获取匹配符号 |
| DIR-007 | WorkerInstaller 职责核实 | 追踪目录入口、文件清单、版本、服务/进程/注册引用、构建来源和恢复用途 | 每个文件归属明确；必要安装/修复组件有版本更新和恢复测试；确认无用的文件才可进入清理清单 |
| DIR-008 | Maintenance 目录收敛 | 区分常驻维护程序、事务工作区、下载缓存和恢复证据；评估事务工作区迁移至 ProgramData 的安全性 | 每个子目录有唯一职责、所有者、生命周期和 ACL；迁移后旧版本恢复路径兼容或有受控升级步骤 |

### P2：持续治理和可观测性

| ID | 任务 | 具体要求 | 验收条件 |
| --- | --- | --- | --- |
| DIR-009 | 目录审计与清理预览 | 提供只读目录清单：大小、文件数、版本、文件类型、事务关联、占用状态、可清理原因 | UI/诊断能区分可清理、保留、未知；先预览再执行，不按文件名猜测 |
| DIR-010 | 清理策略配置与日志 | 对可再生成缓存、已完成事务元数据、日志分别定义保留规则；记录删除数量/大小/跳过原因 | 重复执行安全；清理失败不会覆盖安装成功状态；日志可追踪到事务和文件路径 |
| DIR-011 | 发布包体积回归门禁 | CI 记录 Windows Desktop、Worker、插件包文件数量和体积，设置经基线确认的阈值/增幅告警 | RID/PDB 回归能在 PR 或发布前发现；体积变化有可解释的差异报告 |

## 5. DIR-001 第一轮实施：只读事务目录审计

分支 `fix/installation-directory-audit-dir001` 已加入只读审计实现，作为 DIR-001 的第一步，不会执行清理：

- 新增 `InstallationDirectoryAuditReader`，扫描 `Maintenance/Background/<GUID>` 和 `Maintenance/Desktop/<GUID>`。
- 分别读取 Worker ProgramData 下的 `maintenance/upgrade.json`、Desktop 安装根目录下的 `maintenance/desktop-installation.json`，按事务 GUID 关联现场目录。
- 输出每个事务目录的产品、GUID、日志阶段、前后版本、更新时间、直接子项、文件数和字节数。
- 分类规则：日志阶段未终结为 `UnresolvedKeep`；日志明确为 Committed/RolledBack 也只标为 `TerminalNeedsRetentionReview`；找不到对应日志、日志损坏或无法完整盘点时标为 `UnknownKeep` / `Incomplete`。
- 对重解析点、路径异常、访问错误和文件数超限采取 fail-closed；任何分类都不触发删除。
- CLI 新增只读命令：

```powershell
dotnet run --project src/Installer/CRS.Installer.Cli -- directory-audit `
  "C:\\Program Files\\CRS\\Background" `
  "C:\\ProgramData\\CRS\\Background" `
  "C:\\Program Files\\CRS\\Desktop"
```

命令输出 JSON。已安装的 Windows Worker 安装器也将通过 `CRS.Installer.Windows.exe diagnostics` 返回同一目录审计结果。退出码 2 表示发现未决/未知/不完整事务；退出码 0 仅表示扫描到的事务均可识别且日志为终态，**仍不代表可以删除**。运行前不要求修改或停止服务；建议保存输出文件并在只读管理员终端执行，以确保能读取全部目录。审计实现的隔离回归入口为 `CRS.Tests.Installer --directory-audit-checks`，默认 Installer 回归也包含该检查。

**本轮尚未获得用户现场机器的审计 JSON**，因此不能判定现场 GUID `faed163d9a42468f91e4663f762a4093` 和 `3bc3383cc3964f5da5666968a86dca5d` 是否已提交，也不能授权清理。DIR-001 只有在取得现场回执并解释所有目录后才能关闭。

## 6. 实施顺序

1. **只读现场取证（DIR-001）**：读取两个 Maintenance GUID 事务及所有安装日志、回执、进程和服务路径；不执行删除。
2. **解释 Desktop 保留异常（DIR-003）**：追踪安装提交和后台资料清理调用链，确定 1.0.13/1.0.14 未被清理的真实原因。
3. **修复事务清理（DIR-002/004）**：先补状态机与安全测试，再清理现场已证明终结的事务副本。
4. **核实 WorkerInstaller 与 Maintenance（DIR-007/008）**：明确目录所有权，再决定保留、迁移或删除。
5. **瘦身发布载荷（DIR-005/006）**：从构建和打包环节修复，不在已安装目录做临时删文件。
6. **持续治理（DIR-009/010/011）**：加入诊断、预览、日志和 CI 体积门禁。

每项任务单独提交，先测试后修改。不得把现场清理、目录迁移、RID 发布调整和事务状态机重构混成一次不可回滚的大改动。

## 7. 测试与验收矩阵

至少覆盖：

- Desktop 首装、升级成功、升级中断、恢复后再次中断、回滚完成、修复安装；
- Worker 首装、升级成功、升级中断、previous 恢复、插件独立升级、服务停止/删除/重建；
- 活动 Desktop 版本仍在运行、旧版本被锁定、快捷方式指向旧版本；
- 安装日志缺失、损坏、版本不匹配、事务状态 Unknown、manifest/receipt 缺失或摘要不一致；
- staged/previous 目录含重解析点、符号链接、路径越界或异常权限；
- 清理过程中进程退出、安装锁竞争、磁盘空间不足、权限拒绝和重启；
- WorkerInstaller 缺失/损坏时的安装修复与服务重建；
- Windows x64 包、Linux Worker 包和桌面/后台插件包分别验证 RID 内容；
- 清理任务重复运行、部分失败后重试，以及失败不影响当前服务和业务数据。

验收证据必须包含提交、测试命令、结果、关键日志/测试夹具、未覆盖范围和回滚办法。CI 通过不等于现场目录已清理；现场目录清理完成也不等于发布包瘦身已完成。

## 8. 现场清理决策（当前结论）

| 路径/对象 | 当前决定 | 原因 |
| --- | --- | --- |
| `Desktop\\1.0.16` | 保留 | 现场最新版本 |
| `Desktop\\1.0.15` | 暂时保留 | 作为最近一个历史版本候选 |
| `Desktop\\1.0.14`、`1.0.13` | **清理候选，暂不删除** | 超出目标保留数；先核对活动进程、快捷方式、事务与锁 |
| `Desktop\\maintenance\\CRS.Desktop.Installer.exe` | 保留 | 已知本机维护/恢复入口 |
| `Background\\Plugins`、`Runner`、`Mihomo` | 保留 | 当前运行组件 |
| `Maintenance\\Background\\<id>\\previous` | **待事务核验** | 可能是 Worker 回滚代次，不能仅凭年龄删除 |
| `Maintenance\\Desktop\\<id>\\staged` | **待事务核验** | 可能是 Desktop 安装候选/恢复证据 |
| 一级 `WorkerInstaller` | 待审计 | 78.56 MB 的用途和引用尚未确认 |
| `Maintenance\\WorkerInstaller` | 无需清理动作 | 本次统计为空；不是一级 WorkerInstaller |
| `.so`、`.dylib`、`.pdb` | 不在现场手工删除 | 应从构建/打包链路整改并重新发布 |

## 9. 非目标与禁止事项

- 不改变 Worker/ Desktop 的业务数据目录、数据库格式、密钥保护方式或 Windows 服务身份。
- 不把 Desktop 与 Worker 的事务状态机强行合并；共享锁、日志、诊断和清理安全契约即可。
- 不取消 Worker 插件独立更新、Desktop 自动更新或现有恢复入口。
- 不因 Windows 包瘦身而删除 Linux Worker 构建能力。
- 不将 PDB 一概丢弃；必须保留匹配版本的符号归档。
- 不按目录大小、最后修改时间、GUID 名称或文件扩展名直接删除。
- 不在安装/更新/恢复事务执行期间清理。
- 不清理数据库、密钥、配置、日志、业务证据或无法归属的文件。

## 10. 与现有文档的关系

- 本文件只定义安装目录治理专项的现场证据、任务和验收条件。
- [Windows 安装与维护架构](WINDOWS_INSTALLER_REFACTOR.md)继续作为当前安装器职责、事务和恢复行为的架构说明。
- [版本升级目标架构](UPDATE_ARCHITECTURE.md)继续作为 Desktop/Worker/插件升级目标行为的权威说明。
- [架构整改主计划](ARCHITECTURE_REMEDIATION_PLAN.md)继续管理全局 ARCH 编号和整改顺序。本专项使用 DIR 编号，避免与现有 ARCH 任务冲突。
- 只有代码、测试和现场证据完成后，才更新当前实现状态；本方案本身不代表任何 DIR 任务已经关闭。

[返回架构文档目录](README.md) · [返回项目文档中心](../README.md)
