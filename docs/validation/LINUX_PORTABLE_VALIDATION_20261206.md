# Linux 阶段一可移植性验证

2026-12-06 使用 Ubuntu 24.04.5 x86_64 和微软发布的 Linux .NET SDK 10.0.404。虚拟机无网卡，输入为仓库测试源码、锁文件、固定夹具和本机缓存中的 37 个 NuGet 包。使用初始为空的包缓存执行 `dotnet restore --locked-mode`，由仓库中的锁文件验证依赖。Windows 对照使用 .NET SDK 10.0.401。 [微软 .NET 10 发布清单](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json)

## Windows 对照

- Domain、Application、Security、SectorResearch、IndustryPe 和 Infrastructure 六个项目均通过锁定还原和 Release 构建。部分项目的漏洞索引不可用，返回 `NU1900`。
- Domain、Application、Security、SectorResearch 和 IndustryPe 五个现有用例通过。Infrastructure 的 IBKR 来源事实、IBKR 税务依据、Excel、加密导出及原生密码文档用例通过。
- 富途历史重算用例在补选 PDF 收入主表后失败。复验确认补选原件分类为 `Income`，新任务正确关联原任务。新旧税务汇总不同，该失败在 Windows 上独立复现。 [富途历史重算断言](../../tests/CRS.Tests.Infrastructure/FutuTaxProvenanceChecks.cs)

## Ubuntu 原生验证

- Domain、Application、Security、SectorResearch 和 IndustryPe 的锁定还原、Release 构建及测试退出码均为 `0`。覆盖 FIFO、税额与绩效基线、冻结/重放、取消和会话锁定、密码学与 TOTP、行业估值的时点与缺口语义。IndustryPe 通过 64 项隔离解析、事务和来源冷却检查。新工作流复用这五个测试入口，远端运行仍待验证。 [Linux 阶段一工作流](../../.github/workflows/linux-portable-checks.yml)
- Infrastructure 原生锁定还原和 Release 构建通过。IBKR 来源事实、XLS/XLSX 读写与格式契约用例退出 `0`，后者通过 29 项。首轮 IBKR 税务依据、富途税务依据和加密导出在 `SqlCipherVaultBackend.Promote()` 写入 Windows 设备密钥时失败。独立密码文档用例在 `PdfTextWriter` 查找 `Microsoft YaHei` 时失败。

## 保险库认证路径复验

设备登录槽由 Windows 认证路径保存。Ubuntu 上加密导出回归通过锁定、拒绝设备解锁、仅主密码时继续等待手机验证码，以及验证码通过后恢复业务会话。IBKR 税务依据通过 16 项，覆盖 SQLCipher 持久化、冻结、旧记录和备份恢复。Windows 加密导出与 Windows Hello 策略复验通过。

Ubuntu 上富途推进到补选 PDF 收入后的汇总断言，复现 Windows 的失败。工作流纳入已通过的四项 Infrastructure 专项。Linux 中文密码 PDF 仍需解决字体加载。原始构建及复验日志分别为 `artifacts/linux-native-acceptance-20261205/portable-native-20261206-serial.txt` 和 `portable-vault-native-20261206-serial.txt`。
