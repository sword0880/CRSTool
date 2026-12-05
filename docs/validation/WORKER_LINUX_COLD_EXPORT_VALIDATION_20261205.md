# Windows 源端冷备导出验证

2026-12-05，CRS 本地开发工作区，Windows x64，.NET SDK 10.0.401。回归使用独立临时目录、Windows ACL、DPAPI、真实 SQLCipher 和合成业务资料。

| 验证项 | 结果 |
| --- | --- |
| Windows 与 Linux 测试项目执行 Release 构建 | 通过，零警告、零错误 |
| `CRS.Tests.Background.exe --cold-snapshot-export` | 通过。维护锁和运行锁争用均拒绝导出。错误发行指纹、SQLite 日志侧车、篡改的原件和暂存副本均失败关闭。独立副本移除雪球登录配置并保留帖子线索，源库、原件与 DPAPI 文件摘要一致。确认后可用认证封装解密并对账，重复授权编号被拒绝。 |
| `--recovery-export-authorization`、`--service-key-recovery`、`--recovery-export-persistence` | 分别通过 126、345、36 项，包含三个审计阶段的独立进程强杀及重启检查。直接使用 Windows 测试程序启动子进程。 |
| `CRS.Tests.WorkerLinux --business-package <Windows 开发包>` | 在 Windows 通过真实 Runner 离线业务回归、冷备验包、暂存、复验和恢复准备。Linux 专属的 systemd、Unix socket 与 Runner 隔离需在 Linux 执行。 |
| 架构门禁及发行指纹 | 架构门禁通过。Windows 开发包 234 个文件验哈希，Linux x64 试运行包 118 个文件验哈希。Linux `SHA256SUMS` 指纹为 `f038e0c255fa1514557b7d064fc1367b1c6136a85a9ebd8bd2d1d1828aa9ce5a`。 |
| 本机 Windows 开发部署 | 事务进入 `Committed`。SCM 与应用健康均为 `Running`，PID 均为 `47704`。心跳、国家队、雪球插件均为 `Started`。已安装指纹与候选一致，为 `79180C6B443FC98023A21168188F19E35D9BAF58087260671F9E577DCAFA83CB`。代理组件沿用已通过完整性验证的本地开发包。 |

## 整包加密续项

- Windows 源端合成冷备仅发布单个 `.crsw`，解封后仍通过数据库、原件及源文件摘要复验。
- 在 Windows 运行目标端代码，用真实插件生成的合成库验证加密传输、只读暂存、回执和恢复准备。错密钥、错包标识、错发行指纹、帧换序、结束标签篡改、截断及追加数据均拒绝。验证失败清理接收工作目录，不发布暂存。使用超过两个加密块的合成原件。
- Linux x64 试运行包 118 个文件经重新校验，`SHA256SUMS` 指纹为 `00668dec8a352b6b73e9b37784031dca61ffe75ead3b389d3d78b435a7c7ce4d`。Bash 首装与恢复测试脚本语法检查通过。Ubuntu 工作流的既有历史资料用例改用 `--stage-windows-transfer`，仍需真实 Linux 运行记录。
- Windows 开发包核对 234 个文件，沿用已校验的代理组件。本机升级事务进入 `Committed`，SCM 和应用健康均为 `Running`，PID 均为 `32184`。心跳、国家队和雪球插件均为 `Started`。已安装发行与候选指纹一致，为 `CA88B78B5074651A6DC6CAE3EDF83F5226C45833A71EF36B95A1BBC90205987A`。

## Windows 冷备维护续项

- Release 构建及架构门禁通过，维护、升级、回退和卸载脚本的 PowerShell 语法检查通过。
- `CRS.Tests.Background.exe --cold-recovery-package <完整包目录>` 在隔离 Windows 进程和合成 DPAPI/业务库中启动实际 Worker 程序。验证维护模式只开放专用管道、SCM 对端冒充被拒、低级别模拟令牌被拒、未确认连接断开后清理，以及授权后发布单个加密文件。慢读客户端可收到完整回执，强杀并重启测试宿主后仍进入停写模式。这组测试已接入 Windows 工作流。
- Worker 升级和回退事务通过 156 项隔离验证。冷备标记存在时两者在执行服务操作前被拒绝，原数据摘要保持一致。
- Windows 开发包核对 235 个文件。本机升级事务进入 `Committed`，SCM 和应用均为 `Running`，PID 均为 `25668`，心跳、国家队和雪球插件均为 `Started`。确认普通模式的冷备管道关闭。已安装发行指纹与候选一致，为 `0717F9A44139CE633DDFD071C837B5D72119C42336EB93D80E5E41428C737AB9`。
- Windows 升级恢复工作流加入维护管道和停写重启专项。回执使用有界的客户端关闭等待，避免服务端过早断开丢弃未读回执。 [Windows 命名管道断开行为](https://learn.microsoft.com/en-us/windows/win32/api/namedpipeapi/nf-namedpipeapi-disconnectnamedpipe)

实际双机停写接管、Linux 恢复首装与重启尚未验收。Windows 冷备维护和导出采用隔离资料回归，真实资料尚未进入冷备维护。 [迁移计划](../architecture/DEBIAN_MIGRATION_PLAN.md) · [源端恢复设计](../architecture/WORKER_SERVICE_KEY_RECOVERY.md)

## Windows 到 Linux 的合成交接

- Windows 开发发行启动隔离维护进程，用实际国家队 Runner 建库，写入合成雪球线索、原件、已启用计划、运行中命令和排队命令。仅交接 `handoff.json` 和 `windows-transfer.crsw`。两端从合成包标识独立得出测试专用恢复值，无需上传凭据文件。
- 本机 Windows 测试将该档案交给 Linux 迁移项目的共享解包、暂存和恢复准备代码。目录有五个数据库和一份原件，保留一项来源预算、一条雪球线索和一条国家队采集记录。一个启用计划在导入副本中暂停，两条未完成命令有 `Interrupted` 回执，一条中断执行保留在历史中。篡改交接档案会在生成暂存前被拒绝。Release 构建、架构门禁、恢复验收脚本的 Bash 语法检查通过。
- 本机复验的包标识为 `18a99728-f484-49f8-9234-3fbd7fa26cdb`，档案 SHA256 为 `B6EF6B30B07B9EA714DFDE0A482B1DCAC9AA21CFCE5DE2F8AFE94F7B57C28166`。源发行与上述维护开发版一致。目标试运行发行指纹为 `00668dec8a352b6b73e9b37784031dca61ffe75ead3b389d3d78b435a7c7ce4d`。
- Ubuntu 工作流将同一份 Windows 冷备交给实际 Linux 发行包验收，再执行 systemd 恢复首装及重启回读。本机没有 Linux 实例，本轮工作流尚未执行。
