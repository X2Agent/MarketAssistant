# AGENTS.md

面向代码智能体的工作说明。本项目是跨平台 Avalonia 桌面应用（.NET 10 / C# 13），支持 A 股、虚拟币与预测市场（当前为 Polymarket 公共只读数据，支持 AI 决策分析与对话）。
各子项目拥有独立的 `AGENTS.md`，**就近原则生效**——改动前先看离改动最近的说明。

## 先看哪里

| 主题 | 权威文档 |
|---|---|
| 分层依赖、运行时装配、多市场抽象、AI 分析链路、资产与持仓、横切约定 | [`docs/architecture.md`](docs/architecture.md) |
| 交易环境、场所插件化、风控与资金安全、套利雷达、对冲闭环 | [`docs/trading.md`](docs/trading.md) |
| 视觉与组件规范、动效、公共页面骨架 | [`docs/design.md`](docs/design.md) |
| 信号回测与雷达战绩的统计口径 | [`docs/backtest-metrics.md`](docs/backtest-metrics.md) |
| 每张表与本地文件的登记（新表先登记） | [`docs/local-storage.md`](docs/local-storage.md) |
| 产品方向与里程碑 | [`docs/roadmap.md`](docs/roadmap.md) |

文档索引与维护约定见 [`docs/README.md`](docs/README.md)；面向用户的产品介绍见 [`README.md`](README.md)。

## 项目结构

```
src/MarketAssistant.App/             UI 宿主（Avalonia View / ViewModel / 样式）
src/MarketAssistant.App.Services/    业务编排、Agent/Workflow/Tool 实现、交易运行时、持久化
src/MarketAssistant.Agents/          Agent 契约、分析师基类与特性、中间件
src/MarketAssistant.Trading/         交易抽象与跨层共享模型
src/MarketAssistant.DataProviders/   外部数据客户端与资产身份
src/MarketAssistant.Rag/             文档解析、分块、嵌入、检索与重排
src/MarketAssistant.Infrastructure/  模型发现、Token 化等基础设施
src/MarketAssistant.Core/            零依赖类型与错误映射
tests/TestMarketAssistant.csproj     单元测试与架构守卫
```

完整依赖方向与各层“不该做的事”见 [`docs/architecture.md`](docs/architecture.md) 第一节，不在本文件重复维护。

## 开发与验证

- 需要 .NET SDK 10+；Avalonia 通过 NuGet 提供，无需额外工作负载。
- 日常命令：

```powershell
dotnet restore MarketAssistant.slnx
dotnet build MarketAssistant.slnx -c Debug
dotnet run --project src/MarketAssistant.App/MarketAssistant.App.csproj -c Debug
dotnet test tests/TestMarketAssistant.csproj -c Debug
```

- **验证策略（强制）**：`src/` 下任何 `.cs`、`.axaml`、`.csproj`、`config/` 改动后必须 `dotnet build MarketAssistant.slnx -c Debug`。
  用户明确要求或重大架构重构时跑全量测试；文档、注释、资产文件无需构建。测试不是每次改动的默认必需项。
- 格式化检查：`dotnet format --verify-no-changes`（自动修复用 `dotnet format`）。
- 发布与跨平台构建见 [`scripts/BUILD.md`](scripts/BUILD.md)。

## 通用代码风格（C# 13 / .NET 10）

- 所有项目共享 `RootNamespace = MarketAssistant`；新增文件的命名空间按目录结构拼接，而非项目名。
- 仅在函数级添加文档注释；只为晦涩逻辑写必要说明，不写冗余注释。
- 命名清晰完整，避免缩写；异步方法以 `Async` 结尾。公共 API 标注明确类型。
- 控制流优先早返回与卫语句，避免深层嵌套；不要吞异常，不要留 `TODO`。
- 保持现有 DI 与分层结构，细节见 [`docs/architecture.md`](docs/architecture.md) 第一、二节。

## 简化优先（强制）

目标：代码只做必要的事。

1. **防过度防御**：不为“理论上更稳”添加空值检查、重试、降级分支或并发锁。
   架构上有意的防御（资金安全链、紧急停止、风控拒单、分析师失败隔离、RAG 降级、告警/MCP/后台循环的逐项隔离、`Dispose`、`GlobalExceptionHandler` 等）**必须保留**，完整清单见 [`docs/architecture.md`](docs/architecture.md) 7.5。
   几乎不会发生的边界或并发问题，先说明触发场景、概率与不加的后果，经用户确认后再加。
2. **入口单次校验**：外部数据（用户输入、LLM Tool 参数、HTTP/WS 响应、文件、JSON）只在边界校验一次并转成强类型；内部靠类型系统与可空注解流转。
   禁止在 DI 构造函数或内部方法重复做空值、空白、`Normalize`/`Trim` 校验。
3. **拒绝提前抽象**：只用一次的逻辑就近内联；不建只转发调用的 helper/wrapper/factory。
   同一模式出现 3 次及以上且语义一致才提取共享组件；不为单一实现新增接口，除非需要 Keyed 市场变体或测试替身。
4. **控制复杂度**：非必要不用 `try/catch`，异常自然向上传播，只在统一落点处理（Tool → `ToolExecutor.ExecuteAsync`；ViewModel 加载 → `ViewModelBase.LoadAsync`；命令 → `SafeExecuteAsync`；后台循环 → 循环体一处 `catch`；业务服务不捕获）。
   禁止“只记日志后原样 `throw`”，禁止“吞异常后返回空集合 / `false` / `null`”；「空」与「失败」必须可区分。

## 避免重复造轮子

- 新增基础能力前先检索项目内现有抽象、服务和已引入的 NuGet 依赖，优先复用。
- HTTP、缓存、配置、消息分发、技术指标、文档解析等优先用成熟开源库或项目统一组件；不在业务层手写 retry、timeout、限流、缓存、配置加载，也不重复实现 `MA`/`EMA`/`MACD`/`BOLL`/`KDJ` 等公式。
- 引入新三方库时选择社区成熟、维护活跃、与技术栈兼容的方案，并说明替换理由与迁移风险。

## 安全与配置

- API 密钥（交易所、AI 模型等）通过应用内设置界面输入并保存在用户本地目录，**禁止提交到仓库**；不要提交 `.env`、`appsettings.*.json`、用户偏好文件。
- 各类凭证文件的存储位置、保护方式与保留期见 [`docs/local-storage.md`](docs/local-storage.md) 第三节；交易凭证按 `(场所, 模式)` 分区的规则见 [`docs/trading.md`](docs/trading.md) 2.3。
- DI 注册入口见 [`docs/architecture.md`](docs/architecture.md) 第二节：`Program.ConfigureServices()` → `AddApplicationServices()` → `AddBusinessServices()`，子模块各自提供扩展方法。

## 数据存储原则（强制）

本地只存**平台自己的数据**与**聚合数据**；交易所与链上的原始事实用时现取，不当真相落库。

1. **只存三类**：用户的配置与意图；平台自己产生的决策、产出与审计记录；聚合与派生数据（统计、评估结果、定期采样）。
2. **外部事实不落库**：交易所持仓、余额、订单明细、K 线、资金费，链上余额、授权、代币价格等一律现取，需要时在内存缓存（`IMemoryCache`），不建本地副本表。
3. **例外要登记**：只有同时满足 (a) 取不回来或为下单幂等与审计所必需；(b) 落库的外部字段只当回填缓存、与外部不一致时以外部为准——才允许落库，并在 [`docs/local-storage.md`](docs/local-storage.md) 写明理由。
4. **新表先登记**：新增表或本地文件前，先在 [`docs/local-storage.md`](docs/local-storage.md) 登记归类、能否重建、保留期与负责服务；不设保留期的要写明原因。

## 多市场架构

- `MarketType` 当前为 `AShare`、`Crypto`、`Prediction`；同一接口的市场实现用 .NET **Keyed Services** 按 `MarketType` 注册与解析，`MarketContext` 管理当前活跃市场。
- 市场模块只注册实际支持的接口与能力声明，不支持的接口不注册、不建 Noop；市场差异落在 keyed 实现中，不在业务层堆叠 `if (market == ...)`。
- 完整约束与 Prediction 的只读边界见 [`docs/architecture.md`](docs/architecture.md) 第三节；预测市场 AI 分析走专用 `PredictionAnalysisService`（不进入多分析师投资工作流），只读数据工具不提供钱包或交易能力。

## PR 与提交规范

- 提交信息格式：`[模块] 变更概要`，例如 `[Agents] 新增情绪分析工具接口`。
- 所有代码改动需确保构建通过；不要提交密钥或令牌。
- 新增基础设施或脚手架时，在相应 `AGENTS.md` 或 `README.md` 补充说明；同步更新受影响的权威文档，不把过期内容留成长期状态。
