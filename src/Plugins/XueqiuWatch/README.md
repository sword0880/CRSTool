# 观点追踪

插件 ID：`crs.xueqiu-watch`。

本模块只跟踪用户明确添加的雪球作者公开动态，并以股票为中心展示原帖提及和作者观点。不扩展为全网新闻或多来源情报订阅。

## 数据采集

- Worker 通过 `XueqiuPostApi` 读取指定作者的公开动态时间线，并调用雪球原帖详情 API 核对正文。
- 新作者默认回补最近 30 天；已取得的分页结果先行保存，单页失败不会丢弃前面成功取得的动态。
- 原帖 URL 规范化为 `https://xueqiu.com/{authorId}/{postId}`，并校验作者 ID 与观察名单一致。
- HTTP 405 或 429 按服务端重试时间退避；HTTP 567 暂停 API 读取 6 小时。会话建立细节见 [雪球观点追踪设计](../../../docs/modules/XUEQIU_OPINION_TRACKING_DESIGN.md#4-网络与可靠性)。
- 任务详情分别记录动态与原帖结果、失败原因和动态失败页码。单独受限的接口独立退避。
- 任务网络沿用「任务中心」中的直连或 Mihomo 节点设置，手动执行与定时执行使用同一线路。

本模块不再包含 Google Alerts、Google RSS、Google 账号登录、浏览器自动化或独立 RSS 代理配置。公共 `CRS.Feed` 基础库仍可供其他模块复用，但雪球插件不依赖它。

## 页面使用

- 「标的跟踪」与「最近消息」在同一页面切换。标的跟踪可按市场、时间范围和作者查看，最近消息可按作者分组和作者筛选。
- 「最近消息」默认显示北京时间当天发布的帖子。日期可与作者、分组组合，点击「全部日期」浏览历史。
- 最近消息每页 20 条，默认显示已抓取的全文，缺少全文时显示已抓取的片段。单击可收起或展开，右键菜单可打开原帖或录入观点。
- 股票按 A 股、港股、美股分组；点击股票后，明细固定显示「原帖提及」。
- 左侧股票清单每次加载 200 只，股票显示设置每页显示 200 只。
- 股票标签按市场和代码匹配证券目录。清单优先显示目录简称和标准代码，例如「贵州茅台 600519.SH」。目录缺少该代码时使用原帖名称，正文和摘录保留作者用词。
- 当前 main 支持观点追踪桌面插件独立发行通道（`plugin-xueqiu-watch-v*`），包按目标 WPF 版本构建并校验共享程序集；下载后需重启 WPF 才激活。独立插件 Release 资产尚未确认发布。Worker 后台插件升级由管理员维护脚本单独执行。
- 右键点击原帖提及行，可打开原帖或查看已抓取的正文。双击内容也可打开原帖。
- 「最近消息」「原帖提及」和正文窗口的原帖入口均在 CRS 内置浏览器中打开。桌面端需安装 Microsoft Edge WebView2 Runtime。[运行时说明](https://learn.microsoft.com/zh-cn/microsoft-edge/webview2/concepts/distribution)
- 内置浏览器在雪球原帖文档开始加载时注入样式，隐藏匹配的网站导航栏和对应的占位元素，保留正文区域内的导航。
- 观点追踪的「全部作者」涵盖观察名单中跟踪中和已暂停的作者。移除作者后，已有资料仍保留。
- 作者可添加、暂停、恢复或移除；新增或恢复作者时可回补最近 30 天动态。
- 「雪球登录」可手动配置或清除本机 Cookie。出现 HTTP 405 时入口会显示提示，下一轮任务读取新的配置，并遵守上游退避时间。

## 数据与安全

Core 定义观点和采集协议；WPF 负责交互；Jobs 管理独立 SQLCipher 数据库 `opinions.db`。私人资料通过 Windows 管理员管道访问，保存时校验修订号并按请求标识去重。数据库升级保留作者、观点、已发现线索和正文历史，并清理旧版 Google/RSS 订阅表及作者 Feed 字段。

## 验证

使用 [Worker 开发打包脚本](../../../tests/Publish-BackgroundService.ps1) 生成候选包，再运行：

- `CRS.Tests.Background --xueqiu-private-data <候选包目录>`
- `CRS.Tests.Background --xueqiu-timeline`
- `CRS.Tests.Background --xueqiu-backfill`
- `CRS.Tests.Background --xueqiu-original-page-fixture`

桌面加载使用 `CRS.Tests.PluginHost --load-probe`。
