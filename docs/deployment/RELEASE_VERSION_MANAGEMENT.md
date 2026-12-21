# CRS 自动版本准备与独立发布

## 日常操作

1. GitHub Actions → **Prepare CRS Release** → Run workflow，选择 `main`。
2. 选择 `component`（`desktop`、`worker`、`crs.national-team` 或 `crs.xueqiu-watch`），以及 `bump`（默认 `patch`）。`custom` 才需要填写 `custom_version`。
3. 查看运行摘要。若源码已提前准备了尚未使用的版本，则直接使用该版本，不重复增加。否则工作流创建 `release/prepare-<组件>-<版本>` 分支及版本准备 PR；审核、通过测试后合并。若 PR 自动创建权限未开启，可从运行摘要的 compare 链接手动创建 PR；不要再次升版。如果仓库不自动运行由 Actions 创建的 PR 的检查，应手动运行相应检查并核对 PR 提交后再合并。
4. 从已合并的 `main` 运行对应的 Publish 工作流。Desktop 原本就自动读取源码版本；Worker 和插件的 `version` 输入可留空。显式输入仅用于断言已准备的版本，填错会在构建前中止。
5. Worker 仍须填写经过验证的 `upgrade_from`（逗号分隔，严格低于目标版本）；独立插件仍须选定已发布且适用的 Desktop/Worker 基线。准备操作不会自动选择兼容性、公开发布、部署生产系统或创建发行标签。

## 版本规则

| 组件 | 版本定义 | 发行标签 |
|---|---|---|
| Desktop | `CRS.Desktop.Wpf.csproj` 的 Version | `desktop-vX.Y.Z` |
| Worker | `src/Worker/WorkerVersion.props` | `worker-vX.Y.Z` |
| 国家队 | 插件 `plugin.json` 和 WPF/Jobs 的 Version（自动同步并校验） | `plugin-national-team-vX.Y.Z` |
| 雪球观察 | 插件 `plugin.json` 和 WPF/Jobs 的 Version（自动同步并校验） | `plugin-xueqiu-watch-vX.Y.Z` |

从最近使用的正式版本计算 patch/minor/major；插件还检查已由正式 Desktop/Worker 标签预装的版本，避免重复使用已分发版本号。已存在的草稿需要使用原草稿验收和批准发布，不重新增版。普通构建、候选、发布重试不改变源码版本。`custom` 必须不低于源码版本且高于已使用版本；不能回退或覆盖正式版。版本准备只会修改所选组件的版本定义，不变更 IPC 协议、Core 程序集版本、插件 schema 或其他组件版本。插件打包路径、清单及验收版本动态读取，构建与源版本不符则失败。

## 失败恢复与本地验证

- Desktop、Worker（包括可选 Linux 构建）和独立插件正式发布在构建前运行统一版本预检：已发布版本立即失败并链接版本准备入口；已有草稿直接提示在 Releases 中审核并继续原草稿；仅有 Git 标签而没有 Release 的版本也不会覆盖。未使用版本才进入构建流程。候选构建及 Desktop PR 验证不受此发行占用检查限制。
- 正式发布前再次检查，缩小并行发版或人工创建 Release 导致的竞争窗口；GitHub 最终创建操作仍负责拒绝重复 Release。GitHub API 查询失败时不允许正式发布，不当作版本未使用。预检只读，不会创建、更新或删除 Release/标签。预检任务在正式发版模式下使用可查看草稿的权限。
- 准备 PR 未合并：重新打开现有 PR，不重复增版；分支已推送但 PR 创建失败时使用运行摘要链接。
- Publish 失败：修正原因后重试同一源码版本。若已生成草稿，验收后发布同一草稿，不重建并覆盖资产。若正式版本已有 Release，修复必须准备新版本。
- 本地版本专项验证：`pwsh -File tests/Test-ReleaseVersionManagement.ps1`；CI 包含同名检查，覆盖 bump、重试、版本断言、组件隔离和插件镜像一致性。
- 发布预检专项验证：`pwsh -File tests/Test-ReleaseAvailability.ps1`，使用模拟 GitHub API 覆盖发布/草稿/标签占用、候选模式、分页和 API 异常。
- 版本脚本仅用于仓库构建/CI，不属于最终安装包或用户电脑的运行依赖。
