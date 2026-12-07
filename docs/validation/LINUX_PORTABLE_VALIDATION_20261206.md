# Linux 阶段一可移植性验证

2026-12-06 使用 Ubuntu 24.04.5 x86_64 和微软发布的 Linux .NET SDK 10.0.404。虚拟机无网卡，输入为仓库测试源码、锁文件、固定夹具和本机缓存中的 37 个 NuGet 包。使用初始为空的包缓存执行 `dotnet restore --locked-mode`，由仓库中的锁文件验证依赖。Windows 对照使用 .NET SDK 10.0.401。 [微软 .NET 10 发布清单](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json)

## Windows 对照

- Domain、Application、Security、SectorResearch、IndustryPe 和 Infrastructure 六个项目均通过锁定还原和 Release 构建。部分项目的漏洞索引不可用，返回 `NU1900`。
- Domain、Application、Security、SectorResearch 和 IndustryPe 五个现有用例通过。Infrastructure 的 IBKR 来源事实、IBKR 税务依据、Excel、加密导出及原生密码文档用例通过。
- 富途历史重算用例在补选 PDF 收入主表后失败。复验确认补选原件分类为 `Income`，新任务正确关联原任务。新旧税务汇总不同，该失败在 Windows 上独立复现。 [富途历史重算断言](../../tests/CRS.Tests.Infrastructure/FutuTaxProvenanceChecks.cs)

## Ubuntu 原生验证

- Domain、Application、Security、SectorResearch 和 IndustryPe 的锁定还原、Release 构建及测试退出码均为 `0`。覆盖 FIFO、税额与绩效基线、冻结/重放、取消和会话锁定、密码学与 TOTP、行业估值的时点与缺口语义。IndustryPe 通过 64 项隔离解析、事务和来源冷却检查。工作流复用这五个测试入口。 [Linux 阶段一工作流](../../.github/workflows/linux-portable-checks.yml)
- Infrastructure 原生锁定还原和 Release 构建通过。IBKR 来源事实、XLS/XLSX 读写与格式契约用例退出 `0`，后者通过 29 项。首轮 IBKR 税务依据、富途税务依据和加密导出在 `SqlCipherVaultBackend.Promote()` 写入 Windows 设备密钥时失败。独立密码文档用例在 `PdfTextWriter` 查找 `Microsoft YaHei` 时失败。

2026-12-07 GitHub 在提交 `aa96579cc99a393bcfa2e4f423dd14c96ec7ef7c` 完成六档 Linux 可移植性检查。Infrastructure 的固定字体验证及已列入流程的五项专项均通过。富途历史重算仍保留为开放问题。 [Linux portable checks #1](https://github.com/sword0880/CRSTool/actions/runs/47721336325)

## 保险库认证路径复验

设备登录槽由 Windows 认证路径保存。Ubuntu 上加密导出回归通过锁定、拒绝设备解锁、仅主密码时继续等待手机验证码，以及验证码通过后恢复业务会话。IBKR 税务依据通过 16 项，覆盖 SQLCipher 持久化、冻结、旧记录和备份恢复。Windows 加密导出与 Windows Hello 策略复验通过。

Ubuntu 上富途推进到补选 PDF 收入后的汇总断言，复现 Windows 的失败。原始构建及复验日志分别为 `artifacts/linux-native-acceptance-20261205/portable-native-20261206-serial.txt` 和 `portable-vault-native-20261206-serial.txt`。

## 中文密码 PDF

Noto 中文字体在本轮对照中可渲染文字，独立读取时有些汉字映射为部首码位，中文复核和页码的逐字断言失败。文泉驿正黑在同一 SkiaSharp／PdfPig 回归中逐字通过，因此用于 Linux 默认字体和 CI 夹具。CI 核对字体归档指纹并只解出文件。 [文泉驿字体归档与校验值](https://packages.debian.org/uk/trixie/all/fonts-wqy-zenhei/download)

Ubuntu 原生 Release 构建、默认字体和带空格的显式字体路径用例均退出 `0`。用例覆盖错误配置拒绝、Excel AES-256、错误密码拒绝、独立解密后逐字回读中文复核和第二页页码、金额和账户标记、页边距，以及锁定和取消时保留旧文件。Windows 版本同一文档回归通过。Ubuntu 串口记录为 `artifacts/linux-native-acceptance-20261205/portable-wqy-20261206-serial.txt`。CI 纳入已通过的五项 Infrastructure 专项。

## Windows 本机 Worker 开发包

2026-12-06 本机 `CRSBackgroundService` 的事务升级已进入 `Committed`，维护 ID 为 `0b79775e9070455fbe88b8a103c7be00`。候选和安装后的 `release.json` SHA256 均为 `DE9950D89D03E1F91516C898E74DB3EE6CA89A2D4274F61D3E58F411FDA88EA7`。关键校验包括 235 项发行清单、原服务密钥摘要、1712 项停写快照，以及三个插件全部 `Started`。升级前后的十条计划字段一致，进程从 `32724` 切换到 `4988`。Windows 候选的完整离线业务回归通过。

首页最多返回十条，新运行记录进入后保留六条前次样本。随后用停写快照最近 16 条完成事件，以任务、结果和完成时间核对本机按北京时间分页的 IPC，16 条均唯一匹配。脱敏回执位于本地 `artifacts/linux-native-acceptance-20261205/portable-font-worker-maintenance-20261206.json` 和 `artifacts/linux-native-acceptance-20261205/portable-font-worker-history-readback-20261206.json`。
