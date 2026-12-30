# CRS 自动版本准备与发布

## 日常发布

源码版本由 [Desktop 项目](../../src/Desktop/CRS.Desktop.Wpf/CRS.Desktop.Wpf.csproj)、[Worker 版本定义](../../src/Worker/WorkerVersion.props)、[国家队](../../src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/CRS.Plugins.NationalTeamWatch.csproj)、[雪球](../../src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/CRS.Plugins.XueqiuWatch.Wpf.csproj)和[价值红利选股](../../src/Plugins/EquityResearch/plugin.json)各自维护。插件发布还会校验后台项目的对应版本。实际发布情况以 [Releases](https://github.com/sword0880/CRSTool/releases) 的组件标签、资产及校验文件为准。README 仅维护查找方式，历史测试版本随验收记录冻结。

- Desktop：GitHub Actions → **Publish CRS Desktop** → Run workflow，选择 main，release_mode 选择 publish（或 draft）。
- Worker：**Publish CRS Worker**，release_mode 选择 publish（或 draft），version 留空；最低兼容升级版本从源码读取。
- 国家队 / 雪球 / 价值红利选股：**Publish CRS Plugin**，只需从 plugin 下拉框选择插件，点击 Run workflow。插件版本自动准备，Desktop / Worker 基线自动取各自最新正式发行版，不再手动输入版本或组合基线。

插件发布预检只接受非草稿、非预发行的正式宿主版本，并检查对应 Windows 发行资产及 GitHub SHA-256。若任一最新宿主或资产缺失，预检停止，不擅自改用历史版本。构建时再次验证下载摘要、宿主实际版本及插件兼容性。若另一插件已发布针对相同 Worker 发行指纹的较新增量包，则自动生成基于该增量的兼容包；不存在时只生成标准 Worker 基线包。独立插件 Release 不会替换 GitHub 的全项目 latest 标记。

正式发布和创建草稿在编译前自动检查全部 Release、草稿及 Git 标签，并计算补丁版本：

| 当前状态 | 处理 |
|---|---|
| 源码版本未使用 | 直接使用，不额外递增 |
| 版本已发布或插件版本已随宿主发放 | 基于最高已使用版本自动递增 patch |
| 当前版本已有草稿 | 停止构建，核对并继续原草稿 |
| 当前版本已有孤立 Git 标签 | 停止构建，核对原标签，不覆盖 |
| 查询失败、版本镜像不一致 | 停止发布 |

构建失败且没有草稿或标签时，从最新 main 重试会沿用已准备的未占用版本。

自动递增只修改选定组件的版本定义，通过普通 fast-forward push 写入 main，再把准确的提交 SHA 传给 Windows 构建、Linux 构建及签名、安装包验收和 GitHub Release。发布前再次检查版本占用。发布工作流之间与手动版本准备共用并发组；建议逐个发起发布。如果 main 在派发后变化或分支保护拒绝 push，工作流会停止；从最新 main 重新发起或使用下面的 PR 准备方式，不绕过分支保护。候选包（candidate）和 Desktop PR 验证不修改源码、不递增版本、不创建 Release。Worker / 插件非空 version 为精确断言，已占用时应清空后重新发起，而不是静默改变指定版本。

## 本机开发版领先时的检查

在已安装桌面和 Worker 的 Windows 开发机上，用 PowerShell 7.4 或以上运行以下命令。需要 GitHub CLI 能读取仓库发行记录、草稿和标签。

```powershell
./tools/release/Get-LocalHostReleasePlan.ps1 | Format-Table -AutoSize
```

脚本只读桌面安装回执、Worker 健康探测、当前工作树版本和 GitHub 记录。跨机器核对时可显式传入 `-DesktopVersion` 和 `-WorkerVersion`。使用其他仓库时传 `-Repository owner/repo`。

- `Published` 为最新正式版，`Source` 为本地源码版本，`Installed` 为本机序号。计划发布的源码应与待发布 main 一致。
- `Automatic` 估算普通发布的自动序号。若 `NeedsCustom` 为真，用下文的 Prepare CRS Release 将该宿主准备到 `Suggested`，再发布完整宿主。建议值沿用正式版本计算规则，额外把本机在用序号视作已占用。
- 查询失败或发现当前版本只有标签、存在草稿冲突时，先解决对应问题。建议不保留版本号，也不证明插件兼容性，发布时仍须执行正式预检。

## 首次发布价值红利选股

桌面 1.0.26 和 Worker 2.0.18 的正式标签缺少 `crs.equity-research` 注册信息。旧桌面无法发现该更新，旧 Worker 和其安装管理器也不支持这条通道。打包前先查看插件工作流摘要列出的缺失宿主。

1. 从已合入通道登记和真实 Runner 解码测试的 main 准备正式宿主版本。若开发机版本高于自动递增值，用下节的 custom 准备高于已安装序号的版本。例如桌面本机 1.0.39、Worker 本机 2.0.56，正式版可分别选 1.0.40、2.0.57，仍需通过发布占用检查。港股所需的目录与批量行情数据集由 Worker 宿主提供，首次上线需同时包含这两项能力。
2. 依次正式发布缺失的完整 Desktop 和 Worker。Worker 需包含选股插件，部署时安装配套的新管理器。旧管理器即使升级过服务文件，也可能只认识国家队和雪球。
3. 从最新 main 新建 Publish CRS Plugin 运行，选 `crs.equity-research`。工作流按正式标签检查通道，按完整 Worker 已带版本选取更高插件版本，并在合并后的隔离进程里验证 Parquet 导入。

后续仅修改插件且宿主与管理器均已支持该通道时，优先发布独立插件增量。涉及 IPC 或宿主契约的修改合并验收后再发布整包。开发构建序号由本机构建脚本传入，保留构建证据中的发行指纹，不把每次本机安装序号写入正式版本文件。

## 手动指定版本

GitHub Actions → **Prepare CRS Release** → Run workflow，选择 main、component、bump（patch / minor / major / custom），custom 模式填写 custom_version。工作流检查已发布版本及草稿，生成版本准备 PR；审查、合并后运行对应的 Publish 工作流。此方式也适用于 main 禁止 Actions 直接提交的仓库。未合并的准备 PR 不会重复创建；若自动创建 PR 被仓库权限禁止，按任务摘要中的 compare 链接手动创建。

## 版本定义

| 组件 | 版本来源 | 发布标签 |
|---|---|---|
| Desktop | CRS.Desktop.Wpf.csproj 中 Version | desktop-vX.Y.Z |
| Worker | src/Worker/WorkerVersion.props | worker-vX.Y.Z |
| 国家队 | plugin.json 与 WPF/Jobs 中 Version（自动同步校验） | plugin-national-team-vX.Y.Z |
| 雪球观察 | plugin.json 与 WPF/Jobs 中 Version（自动同步校验） | plugin-xueqiu-watch-vX.Y.Z |
| 价值红利选股 | plugin.json 与 WPF/Jobs 中 Version（自动同步校验） | plugin-equity-research-vX.Y.Z |

插件版本规划还考虑曾随正式 Desktop/Worker 标签预装的版本，不复用已分发版本。只更新选定组件的版本定义，不自动改变 IPC、Core 程序集、数据库 schema 或升级来源。

## 失败恢复与验证

- 发布前发现草稿时，不重复编译或删除草稿。核对原草稿资产、清单、校验和后发布原草稿。
- 发布失败时，从最新 main 新建工作流运行；若仅后续构建步骤失败，也可重试失败任务，后者继续使用预检确定的提交。
- GitHub API 查询异常时不会推测版本未使用；预检和最终发布前均检查版本状态。
- 本地验证：
  - pwsh -File tests/Test-ReleaseVersionManagement.ps1
  - pwsh -File tests/Test-ReleaseAvailability.ps1
  - pwsh -File tests/Test-AutomaticReleasePreparation.ps1
  - pwsh -File tests/Test-ReleaseWorkflowInputs.ps1
- 版本脚本仅用于仓库构建/CI，不进入安装包，用户电脑无需安装 PowerShell。
