# CRS 自动版本准备与发布

## 日常发布

源码版本由 [Desktop 项目](../../src/Desktop/CRS.Desktop.Wpf/CRS.Desktop.Wpf.csproj)、[Worker 版本定义](../../src/Worker/WorkerVersion.props)、[国家队](../../src/Plugins/NationalTeam/CRS.Plugins.NationalTeamWatch/CRS.Plugins.NationalTeamWatch.csproj)和[雪球](../../src/Plugins/XueqiuWatch/CRS.Plugins.XueqiuWatch.Wpf/CRS.Plugins.XueqiuWatch.Wpf.csproj)各自维护。插件发布还会校验后台项目的对应版本。实际发布情况以 [Releases](https://github.com/sword0880/CRSTool/releases) 的组件标签、资产及校验文件为准。README 仅维护查找方式，历史测试版本随验收记录冻结。

- Desktop：GitHub Actions → **Publish CRS Desktop** → Run workflow，选择 main，release_mode 选择 publish（或 draft）。
- Worker：**Publish CRS Worker**，release_mode 选择 publish（或 draft），version 留空；最低兼容升级版本从源码读取。
- 国家队 / 雪球：**Publish CRS Plugin**，只需从 plugin 下拉框选择插件，点击 Run workflow。插件版本自动准备，Desktop / Worker 基线自动取各自最新正式发行版，不再手动输入版本或组合基线。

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

## 手动指定版本

GitHub Actions → **Prepare CRS Release** → Run workflow，选择 main、component、bump（patch / minor / major / custom），custom 模式填写 custom_version。工作流检查已发布版本及草稿，生成版本准备 PR；审查、合并后运行对应的 Publish 工作流。此方式也适用于 main 禁止 Actions 直接提交的仓库。未合并的准备 PR 不会重复创建；若自动创建 PR 被仓库权限禁止，按任务摘要中的 compare 链接手动创建。

## 版本定义

| 组件 | 版本来源 | 发布标签 |
|---|---|---|
| Desktop | CRS.Desktop.Wpf.csproj 中 Version | desktop-vX.Y.Z |
| Worker | src/Worker/WorkerVersion.props | worker-vX.Y.Z |
| 国家队 | plugin.json 与 WPF/Jobs 中 Version（自动同步校验） | plugin-national-team-vX.Y.Z |
| 雪球观察 | plugin.json 与 WPF/Jobs 中 Version（自动同步校验） | plugin-xueqiu-watch-vX.Y.Z |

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
