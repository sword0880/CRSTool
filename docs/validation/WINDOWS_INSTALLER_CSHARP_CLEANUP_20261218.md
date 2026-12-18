# Windows C# 安装维护迁移与旧 PowerShell 入口清理验收

日期：2026-12-18  
仓库：`sword0880/CRSTool`  
实施 PR：[PR #74](https://github.com/sword0880/CRSTool/pull/74)  
PR 最终提交：`d1c1142472f4c829c43e6539cfad3f3271fdb78f`  
合并提交：`7b819ae5dc3c6cf573d4db522fd5b23bc8a11915`

## 1. 验收结论

Windows Worker 的正式安装维护路径已切换到 Inno Setup + C# 安装管理器。旧 PowerShell 用户维护入口已删除。Desktop 使用独立的 C# Desktop Installer，并复用共享安装事务基础设施。

PR #74 最终提交对应的五组 GitHub Actions 全部成功：

| 工作流 | 结果 | 主要覆盖 |
|---|---|---|
| CRS Installer Validation | Success | Installer Core 测试、Windows Host 构建 |
| Worker upgrade and recovery checks | Success | Windows C# 首装/升级矩阵、事务升级与恢复 |
| Worker Linux checks | Success | Linux Worker 构建、部署/恢复/通知等矩阵 |
| National Team storage maintenance | Success | 国家队存储维护与迁移检查 |
| WPF UI design checks | Success | WPF UI 回归；含 ETF 自动图表缺口专项 |

ETF 专项日志明确通过：忙碌点击、快速切换、汇总、缺口、回到单只及会话取消。

## 2. 旧生产入口删除清单

PR #74 删除：

- `Deploy-WorkerWindows.ps1`
- `Install-Service.ps1`
- `Upgrade-Service.ps1`
- `Recover-Service.ps1`
- `Uninstall-Service.ps1`
- `Update-WorkerPlugin.ps1`
- `Update-XueqiuWorkerPlugin.ps1`
- `Enter-WorkerColdRecovery.ps1`
- 旧 PowerShell `WorkerSetup.iss` 向导

这些入口不再作为正式安装、升级、恢复、插件更新、冷备维护或卸载路径。

## 3. 仍保留的 PowerShell 文件及其边界

仓库仍包含 PowerShell 文件，不能将“旧生产入口已删除”误解为“整个仓库没有 PowerShell”。

| 文件范围 | 保留原因 | 是否为生产用户维护入口 |
|---|---|---|
| `tools/background/New-WorkerWindowsDeployment.ps1` | 构建 Worker ZIP、C# 安装管理器载荷和 Inno Setup 安装包 | 否，仅构建 |
| `tools/desktop/New-DesktopSetup.ps1` | 构建 Desktop 安装包及执行包审计 | 否，仅构建 |
| `tests/*.ps1` | CI、发布、隔离测试和验收 | 否 |
| `tools/background/WorkerMaintenance.psm1` | 兼容辅助及构建归档工具函数 | 否 |
| `tools/background/WorkerUpgradeTransaction.psm1` | 历史事务格式/行为兼容测试 | 否 |

正式 Worker 打包器要求 `-BuildInstaller` 和自包含 C# 安装管理器；正式运行载荷审计拒绝 `.ps1/.psm1/.psd1`。两个历史兼容模块不应被复制进正式 Worker ZIP、部署 ZIP或 Inno Setup 安装器载荷。

## 4. Desktop 与 Worker 的一致性边界

二者共享的基础设施：

- `CRS.Installer.Core` 的安装阶段和事务日志。
- 发行包清单/摘要验证及文件路径安全基础设施。
- 安装失败后的持久状态记录和版本保留辅助能力。

二者不采用同一完整升级状态机：

**Worker**
- 管理 Windows Service Control Manager、服务身份、ACL、DPAPI。
- 升级期间停服务、取得数据独占锁、创建/校验快照、切换程序代次。
- 由 Worker 写入启动与健康回执，安装器核验后提交事务。
- 支持 Status、RetryCandidate、RestorePrevious、ResumeConfirmed 等恢复操作。
- 保护可能已经产生新事实的数据，不允许不安全的自动回滚。
- 支持插件包更新、冷备停写/恢复和保留数据卸载。

**Desktop**
- 使用独立的自包含 `CRS.Desktop.Installer`，不携带 Worker SCM/DPAPI/Runner 依赖。
- 由 WPF 更新服务检查/下载更新，C# 安装器执行本地校验和安装。
- 按版本目录安装，并通过开始菜单快捷方式切换激活版本。
- 中断恢复依据桌面安装日志、候选版本目录及快捷方式指向判断。
- 安装成功后保留最新版本和最近一个旧版本；后台资料清理也提供 Desktop 旧版本清理项。

结论：**共享事务基础设施和安全原则；按 Desktop/Worker 不同运行模型保留各自协调器和恢复行为。** 不应宣称两者每个维护命令完全相同。

## 5. 当前正式操作入口

Worker Windows：
- 推荐运行发行资产 `CRS-Worker-Setup-x64.exe`。
- 离线/运维部署使用 `CRS-Worker-Windows-Deploy.zip`，核验可信 SHA-256 后调用包内 `installer/CRS.Installer.Windows.exe deploy-archive`。
- 插件更新使用 C# 管理器的 `plugin-archive`。
- 具体命令和恢复限制见[Worker 升级与恢复指南](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)。

Desktop Windows：
- 运行发行资产 `CRS-Desktop-Setup-x64.exe`。
- 安装包内 Inno Setup 调用 `CRS.Desktop.Installer.exe desktop-install`。
- Desktop 更新由 WPF 客户端检查和下载，安装由 C# 安装器完成。

## 6. 不能由本次 CI 代替的现场验收

本次 GitHub Actions 证明对应构建与自动化测试通过，不代表以下项目均已在所有生产主机完成实测：

- 物理断电、磁盘满、存储设备异常及真实权限策略组合。
- 所有第三方插件的完整数据库 Schema 兼容矩阵。
- 真实生产环境跨机器恢复与恢复密钥保管演练。
- 不同 Windows 版本/安全基线下的真实 SCM、DPAPI、ACL 行为。
- 正式代码签名证书与发布者信任链；当前相关发行可能仍为无签名包，须以每个 Release 的资产和说明为准。

这些边界继续按[发布验收](RELEASE_ACCEPTANCE.md)和[Worker 升级与恢复指南](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)追踪，不因 CI 绿灯自动关闭。

## 7. 当前发布版本快照

截至本记录日期，GitHub Releases 页面显示：

- Windows Worker：`worker-v2.0.5`，含 Setup EXE、Windows Deploy ZIP、无签名 Worker ZIP、SHA-256。
- Desktop：`desktop-v1.0.8`，含 Setup EXE、Desktop ZIP、独立插件包及 SHA-256。
- 最新 Worker 2.0.5 Release 未包含 Linux x64 资产；Linux 资产须按具体历史/后续发行页核实，不能从 Windows 发行推断 Linux 已发布。

版本会变化，用户下载时始终以 [GitHub Releases](https://github.com/sword0880/CRSTool/releases) 的实际资产清单为准。

## 8. 代码与文档入口

- [安装器说明](../../src/Installer/README.md)
- [Windows 安装维护架构](../architecture/WINDOWS_INSTALLER_REFACTOR.md)
- [Worker 升级与恢复指南](../deployment/WORKER_UPGRADE_AND_RECOVERY.md)
- [项目 README](../../README.md)
- [PR #74](https://github.com/sword0880/CRSTool/pull/74)
