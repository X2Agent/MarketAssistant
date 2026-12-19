# 架构：分层、装配、分析与资产

> **本文职责**：系统级架构——分层与依赖、运行时装配、多市场抽象、AI 分析链路、资产身份与持仓总览、横切约定。
> **不写**：交易执行与对冲（见 [`trading.md`](trading.md)）、UI 规范（见 [`design.md`](design.md)）、
> 表与本地文件登记（见 [`local-storage.md`](local-storage.md)）、统计口径（见 [`backtest-metrics.md`](backtest-metrics.md)）。
> **改代码时的就近约束**在各 `AGENTS.md`；本文只讲「为什么这样分层、谁装配谁」。

---

## 一、分层与依赖

```
Core（无依赖）
 ↑
 ├── Infrastructure → Core
 ├── Trading        → Core
 ├── DataProviders  → Core
 ├── Rag            → Core, Infrastructure
 ├── Agents         → Core, Trading, Infrastructure
 ├── App.Services   → Core, Infrastructure, Agents, Trading, DataProviders, Rag
 └── App            → Core, Agents, Trading, DataProviders, App.Services, Rag
```

依赖方向**单向向下**，由各 `.csproj` 的 `ProjectReference` 强制（已核对 `MarketAssistant.slnx` 中 9 个项目）。
`Tests` 引用全部项目。

| 项目 | 职责 | 不该做的事 |
|---|---|---|
| `Core` | `MarketType`、错误映射（`FriendlyException` / `ErrorMessageMapper`）、`LlmJsonExtractor`、代码归一（`CryptoSymbolConverter` / `StockSymbolConverter`）、`DateKeys` | 引用任何其它项目 |
| `Infrastructure` | 模型发现、Token 化与估算、结构化输出校验 | 碰业务规则 |
| `Trading` | 交易抽象（`IExchangeClient`、`IOrderUpdateStream`、四个可选能力接口 `IExchangeReadiness` / `IInstrumentRules` / `IFundingIncomeSource` / `IExchangeInstruments`、`IVenuePriceFeed`）、共享交易模型（`TradingStrategy`、`TradeRecord`、`RiskConfig`、`HedgeModels`、`TradingEnvironment`） | 引用 `DataProviders` / `Agents`；放具体交易所实现 |
| `DataProviders` | 外部 HTTP 客户端（币安 / CoinGecko / A 股 / OKX / Hyperliquid / Web3）、链 ID 归一（`ChainRegistry`）、资产身份（`CryptoAssetRef`）；客户端消费宿主注册的命名 HttpClient | 引用 `Agents` / `App.Services`；注册命名 HttpClient；做业务编排 |
| `Rag` | 文档解析、向量化、检索、重排与降级 | 碰 UI |
| `Agents` | 分析师基类与特性、工具抽象（`IBasicDataTools` 等）、分析模型、提示词加载、中间件、Token 记录 | 引用 `App.Services`；放具体工具实现 |
| `App.Services` | **业务编排层**：Agent 实现、Workflow、工具实现、交易运行时、业务服务、SQLite 持久化 | 引用 `App`；碰 Avalonia |
| `App` | Avalonia 宿主：视图、ViewModel、导航、通知、样式 | 放业务逻辑 |

**同命名空间约定**：所有项目共享 `RootNamespace = MarketAssistant`，新增文件的命名空间按目录结构拼接，
所以同一个 `MarketAssistant.*` 命名空间下可能同时有契约（`Agents` / `Trading`）与实现（`App.Services`）——按**项目**判断依赖边界，不要按命名空间。

---

## 二、运行时装配

三处 DI 入口，逐层叠加：

```csharp
// src/MarketAssistant.App/Program.cs
Program.ConfigureServices()
  → services.AddApplicationServices()        // App/Services/ServiceCollectionExtensions.cs
      → services.AddBusinessServices()       // App.Services/Services/ServiceCollectionExtensions.cs
      → services.AddRagServices()            // Rag/Extensions/ServiceCollectionExtensions.cs
      → services.AddAShareDataProviders() / AddWeb3DataProviders()  // DataProviders
```

- **`App` 层**注册视图、ViewModel、导航、对话框、通知、`TradeConfirmationService` 等 UI 侧服务。
- **`App.Services` 层**（`AddBusinessServices`）注册业务服务、Agent 工厂、交易运行时、市场模块、持久化服务、日志；RAG 的宿主级依赖（`VectorStore`、`IEmbeddingFactory`、`IImageCaptionClientFactory`、`IRagDocumentCatalog`）以及数据源的命名 HttpClient 也在这里注册。命名 HttpClient 的基址、超时与弹性策略集中在 `Services/BusinessServiceCollectionExtensions.HttpClients.cs`。
- **`Rag` 层**（`AddRagServices`）只注册 RAG 自身的转换、分块、嵌入、检索与重排服务，不注册向量库或上层业务依赖。
- **`DataProviders` 层**的 `AddAShareDataProviders()` / `AddWeb3DataProviders()` 只注册客户端单例；它们通过已注册的命名 HttpClient 发请求，不自己配置 HttpClient。

**Keyed Services 是市场抽象的实现手段**（见第三节）：注册时用 `AddKeyedSingleton<T>(MarketType.Xxx)`，
解析处用 `[FromKeyedServices(MarketType.Crypto)]` 或 `GetRequiredKeyedService<T>(market)`。

**应用启动时的显式解析**：`HedgeMonitor` 这类后台循环是惰性单例，必须在 `App.axaml.cs` 启动时解析一次才会开始运行。

---

## 三、多市场抽象

```csharp
public enum MarketType { AShare, Crypto, Prediction }
```

- `MarketContext`（单例）管理当前活跃市场；切换市场时导航重建（`MainWindowViewModel.RebuildNavigationItems`）。
- 同一接口的市场特定实现用 **Keyed Services** 注册与解析。典型 keyed 接口：
  `IKLineService`、`IOrderBookService`、`ITechnicalIndicatorService`、`IMarketSnapshotService`、`IAssetInfoService`、
  `IRealtimeQuoteService`、`ITickTradeService`、各市场的 `IBasicDataTools` / `INewsDataTools` / `IOnChainTools` 工具集等。
  完整清单可由 `AddKeyedSingleton<` / `AddKeyedTransient<` 在 `src` 下检索得到。
- 市场模块按实际能力注册：A 股、Crypto 通过各自的 `IMarketModule` 注册其页面消费的行情与工具 keyed 接口；Prediction 只注册它实际支持的 `IPredictionDataTools`、`IMarketCapability` 声明与 `PolymarketClient`，不进入交易、选股、财务或 K 线页面。**不支持的接口不注册，也不为它批量添加 Noop**；旧行情市场已有的空实现只用于页面依赖的既有区块，不得扩展成通用做法。
- Prediction 的只读数据只来自 `PolymarketClient`（Gamma 事件/市场、CLOB 盘口、Data API v2 概率历史与结算；通过 Core 的 `IPredictionMarketSource` 暴露），页面与工具共用来源无关的 `Prediction*` 模型，不带多来源枚举或网关。`SupportsAIAnalysis` 为是、交易能力为否；AI 分析走 `PredictionAnalysisService` 单次编排（见 4.8），导航层的市场分支只决定入口与页面组装，不把市场判断散落到业务服务里。

**市场差异不是用 `if (market == ...)` 分散在业务层**，而是落在 keyed 实现里。业务服务拿到的是已按市场解析好的接口实例。

导航层是唯一的市场分支点：交易台仅在虚拟币市场显示，A 股与预测市场没有该入口
（见 [`trading.md`](trading.md) 8.1）；Prediction 使用独立的预测市场页。

---

## 四、AI 分析链路

### 4.1 工作流拓扑

`MarketAnalysisWorkflow` 是一条 MAF（Microsoft Agent Framework）工作流：

```
[Dispatcher] → [并发分析师团队] → [Aggregator] → [Coordinator]
                     ↓ Fan-Out              ↓ Fan-In
```

- **Fan-Out**：`AddFanOutEdge(dispatcher, analystAgents)`，各分析师并行。
- **Fan-In**：所有分析师 → Aggregator，框架收集全部消息一次性传入。
- **降级**：`AnalysisAggregatorExecutor` 在聚合失败时降级（属架构上有意的防御）。

### 4.2 分析师

| 常量（`AnalystNames`） | 市场 |
|---|---|
| `FundamentalAnalyst` | A 股 + Crypto |
| `FinancialAnalyst` | A 股 |
| `TechnicalAnalyst` | A 股 + Crypto |
| `MarketSentimentAnalyst` | A 股 + Crypto |
| `NewsEventAnalyst` | A 股 + Crypto |
| `CryptoMetricsAnalyst` | 仅虚拟币 |
| `OnChainAnalyst` | 仅虚拟币（必选） |
| `PredictionAnalyst` | 仅预测市场（必选，只读工具 + 搜索，专用分析服务调用，不进入本工作流） |
| `PredictionScanAnalyst` | 仅预测市场（必选，只读工具 + 搜索，事件级批量扫描，不进入本工作流） |
| `CoordinatorAnalyst` | 协调者，汇总出评级 / 置信度 / 目标价 |

**特性驱动的筛选**（`GetEnabledAnalysts`）：

| 特性 | 作用 |
|---|---|
| `[SupportedMarkets]` | 未标注视为全市场支持；标注后只在指定市场运行 |
| `[RequiresTools]` | 声明的工具集合全部可用才运行 |
| `[RequiresCexListing]` | 需要币安已上市；链上代币会**跳过**这些分析师（不运行，不是失败） |
| `[RequiredAnalyst]` | 必选（如 `OnChainAnalyst`），用户不可关闭 |

用户可在设置页按角色启用 / 关闭分析师（必选除外），并按角色指定模型（分级调度：常规分析师用轻量模型、协调者用强模型）。

### 4.3 结构化输出与信号

- 分析师输出结构化 JSON，由 `AnalystSignalParser` 解析为 `AnalystSignalSnapshot`（评级 / 操作 / 置信度 / 周期 / 目标价区间 / 止损价）。
  **缺失维度保持 NULL，不做推断填充**。
- 模型回复不总是纯 JSON（常见「说明文字 + JSON」或被 markdown 代码块包裹），边界处由 `LlmJsonExtractor` 统一提取一次。
- 产物在汇聚点**规整一次**（`AnalystArtifactStore`），协调阶段只传摘要，全文按需读取。
- 产物落盘 `analyst-artifacts/{runId}/{analyst}.md`，**保留 30 天**，启动时按 Run 目录整个删除。

报告记录角色实际解析的模型、耗时，以及内置工具返回或失败的计数与结束时间。只有调用点明确提供的来源才显示名称；不持久化工具载荷。调用结束时间不是行情发布时间，不能证明数据新鲜度；旧报告缺失运行记录时保持未知。

### 4.4 分析师产物渲染

按市场渲染 Adaptive Card，经 `AdaptiveCardConverter` 的解析器链转成卡片，统一由 `AdaptiveCardView` 渲染
（聊天气泡与分析报告页共用同一套，没有第二套原生卡片）。样式与接入规则见 [`design.md`](design.md) 7.7。

### 4.5 运行证据

资产详情发起 AI 分析后直接进入分析页，运行哪些分析师由设置页启用的角色决定（标了 `[RequiredAnalyst]` 的必选角色始终启用）。

报告保留实际模型、耗时、显式记录的数据工具调用及失败分析师。工具调用结束时间不是行情发布时间；来源未记录时继续显示未知，不据此宣称数据新鲜度。Markdown 导出与报告页使用同一运行证据和失败名单。

### 4.6 AI 选股 / 选币

`InvestmentSelectionWorkflow` 三态互斥：输入态 → 运行态 → 结果态。三种模式：需求驱动 / 新闻驱动 / 快速策略。
三步进度对应工作流真实阶段，不是定时器假进度。离开页面或切换市场会取消在途运行，结果不跨页保留。

### 4.6 失败隔离

分析师失败**不影响其余分析师**（`AIAgentFailureIsolation`）；聚合失败降级；单份报告 JSON 损坏只记 Warning 并跳过。
这些是架构上有意的防御，不算过度防御。

### 4.7 Agent 运行时约束

以下是 AI 链路里容易被“顺手简化”破坏、且不会在编译或普通测试中显性失败的约定：

- **工具归属**：同一分析维度只由一个分析师持有对应工具；新增分析师先查 `[RequiresTools]` 是否与其他分析师重复。链上工具只归 `OnChainAnalystAgent`。
- **中间件顺序**：`AnalystAgentFactory.CreateAnalyst` 是唯一创建入口，顺序固定为
  `ChatClientAgent → ToolDrivenOutput（仅挂工具时）→ TokenTracking → FailureIsolation（最外层）`。
  失败隔离必须最外层，才能把 Token 熔断等内层异常转成失败标记消息；不要在工厂外再包一层中间件。
- **汇聚点只规整一次**：`AnalysisAggregatorExecutor` 是分析师文本进入下游的唯一边界——失败标记原样保留，其余消息统一提取首个结果 JSON；报告、信号解析、导出都消费这一份，不在各消费方重复清洗。
- **输出预算**：分析链路不设置 `ChatOptions.MaxOutputTokens`，也不在生成后硬截断正文；预算由输入侧钳制与模型选择控制。空正文必须带模型、`FinishReason`、Token 用量抛 `FriendlyException`，不能伪装成成功或通用异常。
- **单次调用**：每日简报等无工具调用场景只发一次请求，不自动重试，失败不落盘；传输层 SDK 的限流重试不属于应用层重试链。
- **缓存指纹**：模型映射、启用的分析师角色、挂载到分析师的 MCP 服务器/白名单变化，必须同步进入 `AnalysisCacheService.GetConfigFingerprint()`；漏改会静默命中旧模型或旧工具的缓存。
- **外部内容围栏**：分析上下文、检索结果、MCP 搜索、长期记忆等外部内容经 `ExternalDataFence` 以“数据而非指令”注入；记忆以 User 角色注入。MCP 跨服务器同名工具只保留先出现者，MCP 失败不阻断分析，也不计入内置工具的必调闸门。
- **Token 作用域**：用量记录必须覆盖 `session == null` 的早返回路径；开始作用域的入口是 `ITokenUsageRecorder.BeginScope(runId)`；熔断按单次运行判定，会话累计不得用于熔断。

### 4.8 预测市场 AI 决策分析

- `PredictionAnalysisService` 用 `IAnalystAgentFactory` 创建 `PredictionAnalystAgent`（持有的工具只有 `IPredictionDataTools` 只读查询与 `GroundingSearchTools` 搜索），通过 `MarketSnapshotContextProvider` 注入事件/市场/outcome 标识与规则，调用后按 `PredictionAnalysisResult` 结构化解析校验并返回。
- 同一服务的 `ScanEventAsync` 用 `PredictionScanAnalystAgent` 做事件级批量扫描：一次运行评估事件下全部候选市场，按 `PredictionEventScanResult` 返回逐市场边际与事件级自洽性结论，页面按边际绝对值降序展示。
- 角色级模型分配对预测分析同样生效：`PredictionAnalysisService` 按 `PredictionAnalystAgent` / `PredictionScanAnalystAgent` 读取 `AnalystModelAssignment` 创建运行时，指定模型不可用时告警并回退默认模型；设置页角色列表按草稿市场即时刷新，预测市场下只显示这两个必需角色。
- `PredictionRiskAssessor` 是纯规则预检（结算来源、规则文本、截止时间、价差、流动性、结算争议），不调用模型，随市场与结算状态变化即时重算。
- 不进入 `MarketAnalysisWorkflow`（其 `CoordinatorResult`、归档与回测口径面向资产评级/目标价）；`MarketAnalysisWorkflow` 在 Prediction 市场显式拒绝。页面上的分析与扫描结果随事件、市场或 outcome 切换即清空；每次分析成功的结论另由 `PredictionRecordService` 记入 `prediction_decisions`，页面加载时对到期的待核对记录现取结算结果核对，并按 [`backtest-metrics.md`](backtest-metrics.md) 第八节汇总战绩。
- 列表与取数口径：
  - `PolymarketClient.SearchEventsAsync` 在 `includeClosed=false` 时本地过滤 `closed` 事件与全部子市场 `closed` 的事件（关键词搜索的 `events_status=active` 不保证排除 closed），过滤发生在 `limit` 截断之前；候选市场列表同样排除 `Closed` 市场。
  - 事件分类走平台 tag 体系：Gamma 没有独立的 category/subcategory 树接口，顶层分类使用平台固定的顶层标签 ID（Sports/Politics/Election/Crypto/Finance/Culture/Tech/Geopolitics），标签的当前 label/slug 由 `/tags/{id}` 拉取（`/tags?is_carousel=true` 只是首页轮播主题，不是分类列表；`/tags/{id}/related-tags/tags` 是松散关联标签而非子分类树）。事件查询按 `tag_slug`（`/events`）或 `events_tag`（`/public-search`）过滤，并在本地按事件 `tags` 校验；无分类时列表退化为全部事件。
- 预测市场不展示也不注入“风险承受能力 / 投资期限”：设置页在预测市场下隐藏投资偏好，`LayeredMemoryContextProvider` 的 L0 身份不写入这两项；预测分析与对话不把投资偏好当作研究依据，`InvestmentPreference` 仅 A 股/虚拟币使用。
- 预测市场页另提供 `ChatSidebarView` 入口，复用 `MarketChatSession` 中既有 `IPredictionDataTools` 工具与 `<prediction_market_protocol>` 提示词；页面把当前事件/市场/outcome 标识与报价摘要经 `SetPredictionViewContext` 注入 `<prediction_view_context>`，追问不必复述标识。只读边界不变，不提供下注、钱包或交易。

---

## 五、资产身份与持仓总览

### 5.1 资产身份 `CryptoAssetRef`

```csharp
public readonly record struct CryptoAssetRef(CryptoAssetKind Kind, string Key, string? Chain, string? Address)
```

- **`Parse` 是唯一解析点**：含 `:` 按 `{chain}:{address}` 校验链名与地址并规范化（EVM 地址转小写，Solana 保持大小写）；
  否则按币安交易对归一（`BTC` / `BTC-USDT` / `BTC/USDT` → `BTCUSDT`）。输入非法抛 `FriendlyException`。
- **链上代币（`ChainToken`）只放行 8 条主流链**：`ethereum` / `bsc` / `polygon` / `arbitrum` / `optimism` / `avalanche` / `base` / `solana`。
  DexScreener 的长尾链不进入资产身份。
- **规范键**：币安现货是 `BTCUSDT`，链上代币是 `{链}:{地址}`，市场仍是 `Crypto`。
- 自选、价格告警、K 线、行情、资产页、AI 分析全链路按规范键走；**`BTCUSDT` 的既有自选 / 告警 / 策略零迁移**。

**链上代币明确拒绝的能力**（fail-closed，不做降级）：交易、策略、风控、持仓核算、盘口、逐笔、指标类告警。

### 5.2 持仓总览（读侧）

`Applications/Portfolio` 把两类来源读成统一估值的 `PortfolioSnapshot`：

| 来源 | 取法 |
|---|---|
| 各交易所只读账户 | 每个已配置实盘凭证的「场所 × 模式」一条来源，经 `IExchangeClient.GetAccountInfoAsync` 读余额；凭证是否存在由各场所工厂的 `IsConfigured` 判定（币安 / OKX 查 API Key 存储，Hyperliquid 查自己的 Agent 钱包），所以配好凭证的 Hyperliquid 主网账户与币安 / OKX 一样自动纳入 |
| 监控地址 | `watch_addresses` 只存地址；余额与价格每次现取（EVM 七链 / Solana / BTC / TRON，经公共 RPC） |

**资产只来自这些可核验的来源，没有手工录入**。这是**读侧**模型：它不是执行侧的 `PositionInfo`，
也不得被交易 / 风控 / 策略路径引用。

**页面不重算任何数字**：总额 / 美元合计 / 占比取自快照的展示方法。**汇率缺失时总额显示「—」并给出美元合计，不用假定汇率折算**。
未估值资产单列并写明原因，不用猜测的价格补。

**没有后台风险体检**：持仓集中度 / 稳定币脱锚 / EVM 危险授权 / 币安 API Key 权限的周期体检已整体移除
（现有页面与套利雷达已覆盖，价值低于维护成本）。脱锚判定仍只由套利雷达使用，不要加回体检。

**链上自报文本是不可信输入**：代币名称、符号、链接经 `UntrustedText.Sanitize` 在入口清洗一次，下游不再重复处理。

---

## 六、其它业务能力

| 能力 | 位置 | 要点 |
|---|---|---|
| 统一告警中心 | `Applications/AlertCenter` | 三类告警（价格 / 风险 / AI 信号）唯一出口；同类 5 分钟合并，休市 / 免打扰 / 关闭通知按抑制策略处理，Critical 穿透免打扰；历史 / 未读 / 已读 / 弹窗按当前市场隔离，非当前市场的非 Critical 告警只落库不触达，Critical 跨市场穿透；`TradingImpact=RequireConfirmation` 时登记联动门，**条件解除必须用固定标题 `RaiseAlertClearedAsync` 释放**；通道逐项隔离异常 |
| 价格告警 | `Applications/PriceAlert` | 价格类随行情 tick 评估；指标类每 5 分钟由 `IndicatorAlertEvaluator` 评估（复用统一指标组件，不得重写公式）；批量规则每个符号独立运行时副本；指标样本不足时该符号本轮跳过，不伪装成「条件未满足」 |
| 每日简报 | `Applications/Briefing` | 纯手动触发，当天缓存命中即复用；Token 用量落库；当天按市场缓存 |
| 快讯 / 新闻 | `Applications/Telegrams`、`Applications/News` | 后台循环，单次失败隔离 |
| 战绩验证 | `Applications/TrackRecord` | 口径见 [`backtest-metrics.md`](backtest-metrics.md) |
| RAG | `MarketAssistant.Rag` | 文档摄取 → 分块 → 向量化 → 检索 → 重排；图像嵌入失败禁止降级为哈希/零向量，改走 Caption 文本召回（见 [`Rag/AGENTS.md`](../src/MarketAssistant.Rag/AGENTS.md)） |
| MCP | `Services/Mcp` | stdio / SSE / StreamableHttp；可按分析师挂载（默认只服务对话）；外部内容经 `ExternalDataFence` 围栏 |
| 记忆 | `UserMemoryService` 等 | SQLite 持久化 + 抽取 + 分层注入上下文，已构成完整链路（产品化属路线图方向 C） |

---

## 七、横切约定

### 7.1 错误只有一个落点

业务层不写 `try/catch`，异常自然向上传播；根 [`AGENTS.md`](../AGENTS.md) 给出通用原则，这里列各入口的统一落点：

| 入口 | 落点 |
|---|---|
| LLM Tool 方法 | `ToolExecutor.ExecuteAsync` |
| ViewModel 加载 | `ViewModelBase.LoadAsync` |
| ViewModel 命令 | `SafeExecuteAsync` |
| 后台循环 | 循环体一处 `catch` |
| 业务服务 | 不捕获，直接向上传播 |

**禁止**「只记日志后原样 throw」，**禁止**「吞异常后返回空集合 / `false` / `null`」。

### 7.2 「空」与「失败」必须可区分

这是全项目强制约定：返回空集合表示「确实没有」，失败必须抛出或返回明确的失败态。
界面上对应 `StateOverlayView` 的空态与失败态（文案与图标不同，见 [`design.md`](design.md) 7.9）。
数据源侧的实现细节见各 `DataProviders` 客户端的注释（如 GeckoTerminal 的 404 → 空列表、429 → 异常）。

### 7.3 外部事实现取，不落库

交易所与链上的原始事实（持仓、余额、订单明细、K 线、资金费、链上余额、授权、代币价格、汇率）**用时现取**，
需要时在内存里缓存（`IMemoryCache`），**不建本地副本表**。允许落库的受控例外逐项登记在 [`local-storage.md`](local-storage.md) 第四节；
新增表或本地文件，先在该文登记再写代码。

### 7.4 入口单次校验

外部数据（用户输入、LLM Tool 参数、HTTP / WS 响应、文件、JSON）只在边界校验一次并转成强类型，
内部靠类型系统与可空注解流转（`Nullable` 已启用，`TreatWarningsAsErrors=true`）。
不在 DI 构造函数或内部方法重复做空值 / 空白 / `Trim` 校验。

### 7.5 简化优先

- 不为「理论上更稳」添加防御代码。架构上有意的防御（资金安全链、紧急停止、风控拒单、分析师失败隔离、
  告警 / MCP / 批量接口的逐项隔离、后台循环的单次失败隔离、RAG 降级、`Dispose`、`GlobalExceptionHandler`）**必须保留**。
- 仅使用一次的逻辑就近内联；同一模式出现 3 次及以上且语义一致才提取共享组件。
- 不为单一实现新增接口，除非需要 keyed 市场变体或测试替身。

### 7.6 后台循环

统一用 `BackgroundLoop` 的骨架（循环体一处 catch、单次失败隔离）。现有循环：`MarketMonitor`、`HedgeMonitor`、
限价单超时撤单、指标告警评估、快讯 / 新闻更新、每日简报等。
`HedgeMonitor` 这类惰性单例必须在应用启动时显式解析一次。

### 7.7 安全与配置

- API 密钥通过应用内设置界面输入，持久化在用户本地目录（加密），**禁止提交到仓库**。
- 不提交 `.env`、`appsettings.*.json`、用户偏好文件。
- 各类凭证与配置文件的存储位置、保护方式和保留期见 [`local-storage.md`](local-storage.md) 第三节；
  交易凭证按 `(场所, 模式)` 分区的规则见 [`trading.md`](trading.md) 2.3。

---

## 八、测试与构建

构建、测试命令与改动后的验证要求统一见根 [`AGENTS.md`](../AGENTS.md)；发布命令见 [`scripts/BUILD.md`](../scripts/BUILD.md)。

架构守卫测试（`tests/Architecture/`）：

| 测试 | 守什么 |
|---|---|
| `TemplateStyleOverrideGuardTest` | `DataTemplate` / `ControlTemplate` 里被类样式盖掉的本地字重 / 颜色（见 [`design.md`](design.md) 3.2） |
| `FileSizeGuardTest` | 单文件行数上限，防止巨型类 |
| `HyperliquidAdapterGuardTest` | 适配器只调用白名单 SDK 方法、不用 WebSocket（见 [`trading.md`](trading.md) 3.2） |
| `ProjectReference` 方向 | 由构建本身强制 |

`tools/verify-resource-keys.ps1`（XAML + C# 字符串键）与 `tools/contrast-audit.ps1`（语义标签对比度）在样式改动后运行。
