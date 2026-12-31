# 核心业务持续集成

[Core business checks](../../.github/workflows/core-business-checks.yml) 在 Windows 运行。每次拉取请求、合并队列、主分支推送、每周一 UTC 02:17 和手动触发都运行常规检查。构建成功后，任一组失败会使任务失败，后续独立组仍可反馈结果。合并保护需要仓库管理员在规则集中要求 `core-business` 成功。原有 WPF 界面、架构和发布验收继续保留。

## 本机复跑

在仓库根目录使用 PowerShell 7、.NET 10 SDK 和 Python 3。构建使用锁定依赖，校验阶段复用同一份 Release 输出。

```powershell
./tests/Verify-CoreBusiness.ps1
./tests/Verify-CoreBusiness.ps1 -Stage Extended
```

Python 不在路径时用 `-Python` 指定解释器。单独运行一个组前执行 `-Stage Build`。常规入口默认不跑 Extended。

| 组 | 拦截的回归 | 依据 |
|---|---|---|
| Build | 依赖锁漂移、编译错误、核心异常处理违规 | Domain、Application、Infrastructure、Verification、Wpf 五个测试项目 |
| Amounts | 费用重复、FIFO 顺序与分摊、折算、跨年余差、年度汇总及历史重放差异 | 独立 Python 重算 100 例、C# 对照、282 个冻结输出、32 个绩效快照、2,048 组固定种子守恒、Verification 合成套件 |
| Trust | 同源成交缺失或重复、未复核结果放行、抵免重复、导出和结转资格不一致 | 两份合成 IBKR XML 逐笔核对税务、账户和绩效，富途合成基金申赎、周末估值与费用，双账户损益互抵、接口替身、SQLCipher、WPF 金额展示 |
| Compatibility | 来源版本错配、旧记录冒用新规则、篡改后重放 | 共享来源事实、税务及绩效版本持久化、旧格式兼容、归档证据与事务回滚 |
| Quality | 新高复杂度方法、显式浮点金额、业务层反向引用、舍入断言失效 | Roslyn 检查及隔离变异实验 |
| Extended | 常规种子未覆盖的三年分批买卖和清仓 | 周期与手动任务额外 4 个种子，每个 2,048 组。常规加扩展共 10,240 组 |

## 如何处理失败

1. 先按失败组复跑。守恒检查给出种子、序号和本机临时目录的最小化合成复现资料。独立工作表只读对照答案，冻结输出检查历史行为，两者不能相互取代。
2. 质量检查使用 [核心基线](../../tests/fixtures/core-complexity.json) 和 [绩效基线](../../tests/fixtures/performance-complexity.json)。按方法统计语法分支和非空有效代码行。新增方法上限 15 个分支、50 行。已有超限方法按各维度的阈值与原预算较大者检查。首轮记录核心 35 项、绩效 15 项。优先拆分热点，不在 CI 自动生成基线。
3. 核心扫描覆盖 Domain、Application、券商读取和投资账户基础设施。绩效复杂度沿用既有扫描。显式浮点类型、字面量及常见转换使用语法检查，保留 XIRR 数值求解、曲线采样及 PDF 坐标用途。语法检查不替代编译、完整依赖门禁或金额对照。核心 .editorconfig 拒绝丢失异常堆栈及抛出过于笼统的异常。
4. [舍入变异实验](../../tests/Verify-RoundingMutation.ps1) 在临时目录先验证原版，再将分位舍入从 AwayFromZero 改为 ToEven。仅在原有 FIFO 半分成本断言识别错误时通过。编译失败、找不到变异位置或其他异常均视为失败。原仓库代码不改写。
5. 规则确需变化时按[合并模板](../../.github/pull_request_template.md)记录依据、兼容与回退策略。保留旧快照，不用当前输出反填独立答案。公开工作流不调用私有样本、真实账户或券商同步入口，不上传业务明细。

第五、六阶段的真实资料补证继续按[真实样本记录](REAL_SAMPLE_PROGRESS.md)和[绩效验收](PERFORMANCE_ACCEPTANCE.md)执行。CI 通过只说明自动化验证范围内通过。
