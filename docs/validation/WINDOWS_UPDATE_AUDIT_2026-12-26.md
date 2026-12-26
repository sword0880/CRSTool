# 2026-12-26 安装更新核查与富途本机验收

基线为 `ca1795a7` 加本次工作区改动，环境为本机 Windows x64。结论是**本机常规升级、按代保留、清理和包体检查已运行，安装更新五期尚未全部完成**。本次是开发包安装，没有公开发行，没有对当前业务服务执行强杀或断电。

## 1. 与计划逐项对照

按[整改主计划的五期关闭条件](../architecture/ARCHITECTURE_REMEDIATION_PLAN.md#update-remediation)、[目标架构](../architecture/UPDATE_ARCHITECTURE.md)及[实施记录](../implementation/ARCHITECTURE_IMPLEMENTATION.md)核对。下表中的历史测试取自实施记录，本次实测另列。

| 阶段 | 已有证据 | 尚不能关闭的原因 |
| --- | --- | --- |
| 一，插件自主升级 | 已接维护代理、空闲预约、安装回执和插件 V2 包。连续三次及两个插件交替升级已用实际文件和事务日志跑过 | 上述序列的服务控制与健康反馈采用测试替身。仍需无桌面会话的隔离 Windows SCM，用 LocalService 跑完自动发现、交接、连续和交替安装，并验证代理崩溃恢复、拒绝越权与失败隔离 |
| 二，安装与恢复 | 停服前空间预检、恢复缓存、按日志恢复、超时监控已实现。本机本次正常升级核验了本地恢复缓存 | 仍需隔离真机强杀和断电模拟，覆盖程序和服务同时缺失、历史包不可用时允许及拒绝恢复的分支，核对新增业务记录与密钥不丢失 |
| 三，发现和选包 | 共享发行目录、兼容版本回退、撤销和发布回读已接入。雪球 1.0.5、国家队 2.0.6 已用原构建产物回读 | 需在下一次正式插件发布核对新工作流的发布后回读，保留构建提交、附件摘要和结果 |
| 四，启动和跨组件更新 | Desktop 已有首次渲染确认、提前退出恢复、授权去重与解锁后插件核验。安装管理器保留当前及可用上代 | 尚需持久化跨组件步骤、断点续作、统一任务状态、机器级共同保护最近启动已确认版本，并完成两代正式客户端实际更新验收 |
| 五，远程及 Linux | 本次 Linux Worker 编译通过 | 还需独立验证远端断连续作、结果回传、灰度撤销和离线行为，以及目标机权限、密钥、服务与恢复。构建成功不能证明这些行为 |

优先处理第四期的保留规则。[InstallationMaintenance.Desktop](../../src/Installer/CRS.Installer.Core/Transactions/InstallationMaintenance.cs) 按 Committed 日志、快捷方式和载荷完整性判断代次。若连续安装两个尚未成功启动的新版本，最后一个已验证可启动的版本可能掉出保留范围。应让清理器读取可信的启动确认记录，并以连续两次提前退出、锁屏、UAC 取消、跨组件中断重试验证旧版仍在且已提交步骤不重复。第一、二期的故障测试应在有快照的隔离环境完成。

## 2. 这次本机升级与清理

| 项目 | 结果 |
| --- | --- |
| Worker | 2.0.22 → 2.0.23，已安装 C# 管理器先 verify 再 upgrade，事务 `0e3af63c2dd54f82868ffc1f53ab0e55` 为 Committed。安装后的 release.json 与预检摘要一致 |
| Desktop | 1.0.21 → 1.0.22，事务 `d6e9b611-be71-413e-b8b1-bce55bd39762` 为 Committed。安装日志记录的 ZIP 摘要一致，公共开始菜单指向 1.0.22 |
| 包体 | Windows 检查通过。Worker 535 文件、321,229,227 字节，Desktop 201 文件、205,615,483 字节，均低于对应的 307 MiB 和 200 MiB 门槛 |
| 运行 | CRSBackgroundService 和 CRSUpdateAgent 均 Running。健康回读为 Worker 2.0.23，心跳、国家队及雪球均 Started |
| 清理 | 两项任务返回 0，无需重试。Desktop 保留 1.0.22、1.0.21，回收 1.0.20。Worker 保留 2.0.23、2.0.22，回收 2.0.21/previous。合计回收程序文件 526,670,088 字节，另清理维护元数据 23,165 字节 |

Worker 清单 SHA-256 为 `C5B0BB5A1BE56510D36D12B2F86A776686E570B72096AB9402D5372DFB69D0E2`。Desktop 压缩包 SHA-256 为 `55D21E242B7E2F52BDE2195104271824C221F2CBC44901F247CEF5597B11DBE2`。这些摘要用于本机完整性核对。

[安装目录维护计划第六节](../architecture/INSTALLATION_DIRECTORY_CLEANUP_PLAN.md#6-已实现的维护入口)记录现有机制。Desktop 1.0.13、1.0.14 和 1.0.12/staged 分别于 12 月 27 日 15:01、15:02 和 18:04 满 24 小时，需到期后下次任务复核。若仅按每天 04:00 调度，第一次全部到期的例行检查是 12 月 28 日 04:00。尚未观察到这三项实际到期删除。计划和现状还有差异，重试为固定 15 分钟最多六次，Desktop Setup 尚无卸载入口。

## 3. 富途金融数据源

- `dotnet run --project tests/CRS.Tests.Background -c Release -- --financial-data` 通过。模拟富途服务器使用公钥独立核验 GET、POST 签名及请求体，覆盖无权限、市场及额度、停牌、空结果、限流、旧修订拒绝和清除。原同花顺读写测试通过。
- 实际本机 Worker 从未配置状态生成密钥并回读公钥。AppKey 为空且保持禁用。同花顺修订和密钥存在状态未改变。权限及快照管道请求均返回 NotConfigured，符合预期。未向富途发送真实账户请求。
- 预发布及已安装 Desktop 以 `--smoke-test --financial-data-only` 打开设置页，读取 Worker，切换页签清除未保存输入。安装后另以 `--smoke-test --navigation-plugins-only --portfolio-local` 验证插件导航及组合页。
- 按[金融数据源配置](../guides/FINANCIAL_DATA_SOURCE.md)登记公钥并填入 AppKey ID 后，再核对真实权限和 HK.00700、US.AAPL 的快照时间与价格。暂未接入历史 K 线、组合复盘、账户或交易接口。
