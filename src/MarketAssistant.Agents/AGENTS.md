# MarketAssistant.Agents — AGENTS.md

AI Agent 契约层：分析师基类与特性、工具接口与返回模型、分析模型、提示词加载、MAF 中间件与 Token 记录。依赖 `Core`、`Trading`、`Infrastructure`；具体分析师与工具实现在 `App.Services`，不在这里回填。

## 分析师扩展与筛选

- 新分析师继承 `AnalystAgentBase`，具体实现放 `src/MarketAssistant.App.Services/Agents/Analysts/`；用 `[RequiresTools(...)]` 声明所需工具接口，工厂按当前市场从 DI 解析。
- **拆分既有分析师的职责并新增分析师时必须标 `[RequiredAnalyst]`**：老用户设置里没有新角色的开关记录，不标会按缺省关闭而静默丢掉这块分析。`GetEnabledAnalysts` 与设置页都会强制启用必需分析师。
- `[SupportedMarkets]` 限定适用市场（未标注为全市场）；`[RequiresCexListing]` 标在依赖币安上市数据的分析师上——链上代币会跳过，这是“不适用”而不是失败，不进失败名单。新增依赖币安合约或订单簿数据的分析师必须评是否标注。
- **登记清单**（漏项多为静默降级，由 `tests/Analysis/AnalystRegistrationConsistencyTest.cs` 按 `AnalystTypeRegistry` 核对）：提示词 `config/prompts/{market}/{分析师名}.yaml`（`name` 等于类型名去掉 `Agent` 后缀）、`AnalystNames` 常量、`AnalystDisplayNameMapper` 中文名、`AnalystSignalParser.Parse` 的分支（不产出方向信号的加入测试豁免表）、`[SupportedMarkets]`、受支持市场里 `[RequiresTools]` 接口的 Keyed 注册。聊天卡片解析器在 App 工程登记；若接管了其他分析师的职责，还要同步改两者的提示词。
- **提示词只承诺工具能取到的数据**：没有可靠免费源的指标要写明“无数据源，标注数据不足，不得编造”。工具名写真实方法名去掉 `Async` 后的 PascalCase，不写 snake_case；工具增删改名时同步改提示词与 `skills` 资源。已知缺口（解锁日程、活跃地址、MVRV/NVT/SOPR、交易所净流入、巨鲸与机构持仓）不要写进提示词承诺。

## 工具与分析模型

- `Tools/Abstractions/` 的工具接口是**纯标记接口**，只作 `[RequiresTools]` 声明与 Keyed DI 的类型 key；业务方法定义在 `App.Services/Agents/Tools/` 的实现类上，经 `[Description]` + `GetFunctions()` 暴露；返回值模型放 `Tools/Models/` 对应市场子目录。
- 新增分析维度时在 `MarketAnalysis/Models/` 加结果类，包含结构化字段（非自由文本）并按 `ScoringStandards` 的 1–10 分标准设计，便于聚合评分。
- 结构化输出契约和中间件顺序见 [`docs/architecture.md`](../../docs/architecture.md) 4.7 与本文下节；`AnalystAgentFactory` 是唯一创建入口。

## 工具驱动 Agent 的结构化输出

`AnalystAgentBase.CreateInnerAgent` 为挂工具的分析师/协调分析师装配 `AIAgentToolDrivenOutput`（工具闸门 + 收尾结构化），新增分析师无需改动：

- **JsonObject 服务商两段式**：工具回合不带 `response_format`（与 `tools` 同时发送会压制工具调用），Schema 仍写入提示词；最终回复缺可解析 JSON 时，用一次无工具、带 `response_format` 的收尾调用补结构化，结果经 `LlmJsonExtractor.TryExtractJson` 校验后追加为同作者 Assistant 消息。
- **工具闸门**：本轮自身工具调用必须按 CallId 匹配到后续无异常的工具结果；正常查无数据也算成功；只有协调器标记的修复请求可以复用入参中的成功往返。空正文直接失败；JsonObject 的首轮和收尾都检查 JSON 字段并可反序列化。JsonSchema / Text 模式同样检查工具结果与空正文，不做收尾调用。
- **收尾调用失败不吞**：统一抛出，分析师走失败隔离降级，协调分析师走修复重试后硬失败。收尾调用用量并入 `AgentResponse.Usage`，不塞进消息内容。
- **流式路径**：由 MAF 将批量结果回放为流式更新，不要自写 `runStreamingFunc`；追加的收尾消息必须带独立 `MessageId`，上一条缺省时由装饰器补齐，否则收尾 JSON 会被并入上一条文本。

## 结构化信号（回测与绩效的数据基础）

`AnalystSignalParser` 从分析师消息的 JSON 提取 `AnalystSignalSnapshot`，由 `CoordinatorExecutor` 写入 `MarketAnalysisReport.AnalystSignals`：

- **只提取、不推断**：缺失维度保持 `null`，不得用默认值填充。置信度越界夹取到 0–100；`Horizon` 是 `Duration?`，必须保持可空（枚举 0 值即 `ShortTerm`，非空会把省略字段误读为短期）。
- `MarketAnalysisReport.MarketType` 由工作流从 `MarketContext.CurrentMarket` 注入；历史报告为 `null` 按“未知”处理，不得从 `asset_code` 反推。
- 事件性质映射：`MajorPositive→StrongBuy`、`Positive→Buy`、`Negative→Reduce`、`MajorNegative→StrongSell`。
- 解析失败返回 `null`，绝不能阻断报告生成；失败标记消息、协调分析师与不产出方向字段的分析师（`CryptoMetricsAnalyst`、`OnChainAnalyst`）不产出信号。嵌套子对象可能缺失，读取一律用 `?.`。

## Token 与上下文压缩

- 会话压缩由 `Middleware/ConversationCompressionMiddleware.cs` 中的 `ConversationCompactionProviderFactory`（`AIContextProvider` 而非中间件，文件名为历史命名）负责：上下文超过 128K 时摘要旧消息组，保留最近 8 组。
- **熔断只按单次运行判定**（`TokenTrackingMiddleware.MaxTokensPerRun = 200_000`，仅对带会话的运行生效，属于运行结束后的事后检查，拦不住进行中的工具循环）。在途上限靠 `FunctionInvokingChatClient.MaximumIterationsPerRequest`：聊天与交易 Agent 为 20，分析师保持 MAF 默认 40，收紧会截断正常分析。会话累计值只做统计，**不得用于熔断**（长对话会随轮数二次增长提前越界）。
- **用量记录唯一入口**：必须在 `using var scope = recorder.BeginScope(runId)` 内记录；`AsyncLocal` 保证并发 run 隔离。记录点必须放在 `session == null` 早返回之前，否则协调分析师/交易信号等显式无会话调用会静默丢数据；作用域退出后不再记录。
- 归属键是 `innerAgent.Name`（等于分析师 YAML 的 ASCII `Name`）；新增分析师要保证 YAML `Name` 与工作流归属字典键一致，否则记为“未知”。
- `AnalysisTokenUsage` 是持久化模型：新增计算属性必须 `[JsonIgnore]`；历史报告反序列化时 `Usage` 可能为 `null`，读取方要容忍；展示格式化统一走 `TokenUsageFormatter`。

## 修改检查点

- 升级 `Microsoft.Agents.AI`：必须跑 `tests/MarketAnalysisWorkflowMafContractTest.cs`，并复核 `ToolDrivenOutput`、聚合降级、会话压缩相关测试；框架内部行为依赖不要扩散到本层之外。
- 改分析师注册/提示词/工具：跑 `AnalystRegistrationConsistencyTest`、`StructuredOutputTest` 与对应 Token/会话行为测试；新增提示词按 YAML 热加载约定放在 `src/MarketAssistant.App/config/prompts/`。
- 构建与测试命令统一见根 [`AGENTS.md`](../../AGENTS.md)。
