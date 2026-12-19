# 交易场所插件化（数据 / 行情 / 执行三个轴）

> **已实施，存档备查**
> 本文是当时的设计稿与决策记录，含已过时的状态描述（如「待确认」「未改代码」「功能开关」）。
> **当前实现以 [`trading.md`](../trading.md) 为准。**
> 本文只用于追溯「为什么这样设计」，不要据此改代码，也不再更新。

---

## 一、为什么做

最初的问题：雷达与策略运行只认得写死的三家交易所，要在 BTC 的币安 × OKX、ETH 的币安 × Hyperliquid 之间选最优并对冲，每加一家交易所就得改雷达扫描、风控、监控与执行。对照源码时发现的耦合点：

| 位置 | 旧状态 |
|---|---|
| 跨场所汇总与雷达 | `CryptoDerivativesAggregator` 直接收三个客户端，`GetAsync` 写死三次查询，已结算资金费是 `switch (venue)`；雷达的数据来源名与候选池的持仓量表同样写死场所 |
| 实时价格 | `MarketMonitor` 只接币安现货 WebSocket：OKX / Hyperliquid 环境的策略拿币安价格触发 |
| 运行时 | 一个「当前交易环境」单例决定订单发往哪里；`MarketMonitor` 启动时按具体客户端类型分支；切换环境要停监控 |
| 风控与告警 | 资金费护栏对所有场所的订单都查币安溢价指数；批准框的环境取「当前环境」而不是订单所属环境；联动门的键没有场所维度 |

目标（验收标准）：**新增一家交易所不改** 雷达扫描器、候选池、`FundingCandidateFinder`、`ArbitrageCostModel`、`StrategyEngine`、`MarketMonitor`、`TradeExecutor`、`RiskManager`、`TradingRuntimes`（除注册外）、`HedgeGroupService`、`HedgeMonitor`、雷达与策略运行的 ViewModel。仍要登记的只有第八节清单里的几处（枚举值、落盘环境键、显示名、凭证表单、DI 注册）。

---

## 二、总览

```mermaid
flowchart LR
subgraph dataAxis [数据轴 雷达与护栏]
  src[IVenueDerivativesSource 每场所一个] --> agg[CryptoDerivativesAggregator]
  agg --> scan[ArbitrageRadarScanner]
  scan --> find[FundingCandidateFinder 不改]
  src --> guard[RiskManager 资金费护栏]
end
subgraph execAxis [执行轴 按环境并行]
  fac[IExchangeClientFactory 含 CreatePriceFeed] --> rts[TradingRuntimes 具体类]
  rts --> runtime[TradingVenueRuntime 每环境一张完整图]
end
subgraph hedgeAxis [对冲]
  radarRow[雷达行 对冲按钮] --> hedge[HedgeGroupService.OpenAsync]
  future[将来的策略引擎] -.-> hedge
  hedge --> runtime
  mon[HedgeMonitor] --> runtime
end
```

三个轴互相独立：一家交易所可以只实现数据轴（只读观察，如已下线前的 Bybit），也可以三个轴都实现。**环境（场所 × 模式）才是执行与行情的单位**，场所是数据的单位——Hyperliquid 测试网是独立盘口，OKX 模拟盘的行情主机与实盘不同，所以行情与执行都按环境，数据（公开费率 / 持仓量）按场所。

---

## 三、数据轴：`IVenueDerivativesSource`

文件：`MarketAssistant.App.Services/Applications/Market/IVenueDerivativesSource.cs`，返回现有的 `VenueDerivativesQuote`（它在 `Agents` 层，`DataProviders` 引用不到，所以接口放 App.Services，没有另建场所无关的快照类型）。

| 成员 | 含义 |
|---|---|
| `Venue` | 场所名，**必须取自 `DerivativesVenues` 常量**：它会随雷达机会战绩写进 `radar_opportunities`，改名会让旧记录无法评估 |
| `SourceName` | 雷达「数据来源」状态条里的展示名（如「Binance 合约」） |
| `SupportsBatchOpenInterest` | 能否一次取全市场持仓量；只有批量场所参与候选池构建（币安没有批量接口，OKX 与 Hyperliquid 有） |
| `GetPerpetualAsync(baseAsset)` | 该币种的永续报价；常规命名下没有该合约返回 `null`（未上市，与失败可区分） |
| `GetOpenInterestByBaseSymbolAsync()` | 全市场持仓量名义值（USD），键为基础币种符号；仅批量场所调用 |
| `GetSettledFundingAsync(contract, start, end)` | 已结算资金费，雷达战绩评估与 7 天历史共用；故障向外抛出，调用方不得当作「没有费率」 |

**谁遍历注册表（都不认识具体场所）**：

- `CryptoDerivativesAggregator` 注入 `IEnumerable<IVenueDerivativesSource>`：`GetAsync` 对每个来源并发查询并**逐场所隔离**（`NotListed` / `Failed` 带首行原因，取消照常上传）；`GetSettledFundingAsync` 按 `venue` 找来源；`GetVenueOpenInterestAsync` 遍历批量场所，失败只让该场所不参与建池。
- `ArbitrageRadarScanner` 的数据来源条取注册表的 `SourceName`；现货价仍直接问币安（现货腿只有币安能执行，不抽象）。
- `ArbitrageUniverseBuilder`：候选池按**次大持仓量**排序（任意两个场所组合里最大的较小一侧）。三个以上场所上市同一币种时，薄的那家不再拉低排序；两场所时结果与旧口径一致。
- `FundingCandidateFinder` **没有改**：它取「最高 vs 最低年化」本来就是 N 个场所里毛差最大的一对，各腿成本口径相同（`ArbitrageRadarSetting.PerpTakerFeeBps` 是全局单值），净值排序等于毛差排序；「枚举全部腿对取前 3」没有更优，还会让告警键与战绩样本翻倍。
- `RiskManager` 的资金费护栏读**订单所属场所自己的**报价（`DerivativesVenues.Of(environment.Venue)` 找来源），入参是场所无关的 `VenueDerivativesQuote`；「报价不可用则放行」的既有语义不变。
- `VenueDerivativesQuote` 增 `NextFundingTime`（护栏要用）；写死「Binance、OKX、Hyperliquid」的 `[Description]` 改成通用表述（它们会进 LLM 工具结果）。

`DerivativesVenues.All` 仍是静态清单（拿不到 DI 的纯计算与战绩评估要用它判断「场所是否仍受支持」，Bybit 的历史记录据此记 `NoData`）。**它与已注册来源是否一致由 `ServiceRegistrationTest` 保证**，漏加会在测试里失败而不是静默。`DerivativesVenues.Of(TradingVenue)` 刻意没有默认分支，新增交易场所漏登记时在第一次使用处抛错，不会落到别的场所的数据上。

已知取舍（不改）：候选池仍由有批量持仓量表的场所求交，仅「币安 + 单个批量场所」共同上市的小币，需要进自选或主流币清单才会被扫描；要覆盖得给币安逐币查持仓量（几百次请求），另议。

---

## 四、行情轴：`IVenuePriceFeed`

文件：`MarketAssistant.Trading/Abstractions/IVenuePriceFeed.cs`。一个环境一个价格源，策略触发等需要「该场所价格」的组件只认这个接口：

| 成员 | 含义 |
|---|---|
| `Environment` | 所属环境（Hyperliquid 测试网、OKX 模拟盘各有自己的行情主机与价格） |
| `PriceKind` | 价格口径 `Last` / `Mark` / `Mid`，差异显式写出、不强行对齐。界面在策略列表标题下标明「触发条件按成交价 / 买卖盘中间价判断」（`StrategyConfigViewModel.PriceKindHint`，口径经 `MarketMonitor.PriceKind` 取自本环境的价格源） |
| `PriceUpdated(symbol, price)` | 应用内部符号（`BTCUSDT`）与价格；在推送线程上触发，处理方不得阻塞 |
| `ConnectionInterrupted` / `ConnectionRestored` | 风控的「行情连接中断」告警用；首次连接不触发 Restored |
| `SubscribeAsync(subscriberKey, symbols)` / `UnsubscribeAllAsync` | 每个订阅方整体替换自己的标的集合，实际订阅为并集，并集为空时断开；连接问题通过事件上报并内部自动重连，订阅本身不因连接失败而抛出 |

一个场所的工厂同时产出该环境的客户端与行情流：`IExchangeClientFactory.CreatePriceFeed(TradingMode)`，不新增工厂体系，也没有集中的「价格源注册表」。

| 场所 | 实现 | 口径 | 要点 |
|---|---|---|---|
| 币安 | `BinanceVenuePriceFeed`：包装全应用共用的 `BinanceWebSocketService` | `Last` | 订阅方 key 加环境前缀，各环境订阅集合互不覆盖，共用同一条连接；合约环境沿用现货最新价（既有行为，价差通常很小） |
| OKX | `OkxVenuePriceFeed`：公共 WebSocket `tickers` | `Last` | 实盘 `wss://ws.okx.com/ws/v5/public`、模拟盘 `wss://wspap.okx.com/ws/v5/public`，各连各的；空闲不超过 30 秒发字符串 `ping`；每个合约一条订阅，不存在的合约只拒绝那一个 |
| Hyperliquid | `HyperliquidVenuePriceFeed`：公开 WebSocket `fastAssetCtxs` | `Mid` | 全市场推送、订阅一次、本地按币过滤；首条全量快照，之后只推变化；消息是 base64 的裸 DEFLATE JSON。**不用已被官方标为弃用的 `allMids`**（每条全量，带宽高一个数量级）。主网与测试网各自的主机 |

三个 WebSocket 实现中，OKX 与 Hyperliquid 共用基类 `WebSocketPriceFeed`（生命周期闸门 + 指数退避重连 + 心跳 + 单次失败隔离，蓝本是 `BinanceWebSocketService`）。符号归一在各自的 feed 里（OKX `{BASE}-USDT-SWAP`；Hyperliquid `BTCUSDT → BTC`，**不做 1000X ↔ kX 的单位换算**，与下单适配器的白名单口径一致，对不上的币就收不到价格），不建中心注册表。

**为什么 Hyperliquid 的推送不放进适配器目录**：`Trading/Exchanges/Hyperliquid/` 有「只走 REST、不得使用 WebSocket 与 SDK 的非白名单方法」的资金安全护栏（`HyperliquidAdapterGuardTest`）。行情推送是只读公开数据，不带凭证、不使用 SDK，放在 `Trading/Exchanges/PriceFeeds/`，不触碰那条护栏。

---

## 五、执行轴：按环境并行的运行时

### 5.1 工厂与可选能力

`IExchangeClientFactory`（`MarketAssistant.Trading/Abstractions`）每个场所一个：

| 成员 | 含义 |
|---|---|
| `Venue` / `SupportedModes` | 本工厂负责的场所与它支持的模式；组合根汇总成「环境 → 客户端」字典，不要退回 `Enum.GetValues<TradingMode>().ToDictionary(...)`（那要求单个工厂支持每个枚举值） |
| `Create(mode)` | 构建该模式的交易所客户端（调用方持有生命周期） |
| `CreatePriceFeed(mode)` | 该环境的价格源，由工厂持有、随工厂释放 |
| `IsConfigured(mode)` | 该模式是否已配置凭证。各场所凭证位置不同（币安与 OKX 共用 API Key 存储，Hyperliquid 是单独的 Agent 钱包），只有工厂知道去哪查 |
| `CreateOrderUpdateStream(mode)` | 订单推送流；没有推送能力返回 `null`（默认），靠周期对账兜底 |

**可选能力**不进 `IExchangeClient`，各自是窄接口，运行时用 `rawClient as IXxx` 探测；有就用、没有就按各自的「缺失语义」处理，使用方不关心是哪家交易所：

| 能力接口 | 作用 | 谁消费 | 场所没有它时 |
|---|---|---|---|
| `IExchangeReadiness` | `EnsureReadyAsync`：监控启动前校验账户配置（持仓模式、保证金划转等），不满足就抛带原因的异常 | `MarketMonitor.StartAsync` | 不做前置校验 |
| `IOrderUpdateStream` | 订单进入终态 / 部分成交时立即触发对账（`OrderChanged`、`StartAsync` / `StopAsync`） | `MarketMonitor`（可选依赖） | 只靠周期轮询对账 |
| `IInstrumentRules` | `GetInstrumentRulesAsync`：步长、最小数量、最小名义（数量一律以基础币计，OKX 的「张」在客户端内折算） | 对冲预检（对齐两条腿数量） | 对冲预检拒绝这个场所：没有规则就无法对齐两条腿 |
| `IFundingIncomeSource` | `GetFundingIncomeAsync`：账户在某合约上实际收付的资金费流水（自水位起**连续的一段**；取不到抛异常，不返回空表） | `HedgeGroupService` 的资金费记账 | 这条腿的资金费不进对冲组净盈亏，预检在确认框里给出提示 |

### 5.2 `TradingRuntimes` 与 `TradingVenueRuntime`

`TradingRuntimes`（具体类、单例，不建接口——只有一个实现，测试靠 `virtual` 成员替换）按「环境」持有 `TradingVenueRuntime`：

- 每个环境一张**完整的对象图**，首次使用时创建、之后常驻：客户端（含 API 健康度埋点）、`TradingDataService`、策略 / 组合 / 绩效服务、`RiskManager`、`TradeExecutor`、订单同步与持仓对账、条件单服务、强平与风险告警评估、AI 信号执行器、`StrategyEngine`、`MarketMonitor`、限价单超时撤单，以及 `OrderUpdates` / `InstrumentRules` / `FundingIncome` 三个可选能力（没有就是 `null`）。构造时就绑定固定环境，彼此只引用本环境的实例，**不存在「运行中切换环境」这类状态**。
- 各环境的订单、策略、持仓、成交记录与风控限额按环境分区存储（环境键见 `TradingEnvironmentKeys`），互不串数据；币安实盘合约与 OKX 模拟合约可以同时运行。
- `SupportedEnvironments` 来自各工厂的 `SupportedModes`；`ConfiguredEnvironments` 来自各工厂的 `IsConfigured`，**每次访问时现查**，所以用户保存或清除凭证后无需重建运行时（创建过程不访问网络也不读凭证，凭证在每次调用时才读，创建不会触碰系统钥匙串）。
- 停机标记（`TradingHaltState`）、告警与分析报告缓存是全局的，由各运行时共享。
- `TradingEnvironmentService` 降级为「**默认环境**」持有者：页面筛选、新建策略的默认值、聊天侧工具省略环境时的取值。**任何资金安全判断都不得读取它**——它只表达「用户关注哪一个」，不决定订单发往哪里。

### 5.3 资金安全链上随之变化的几处

| 项 | 现在的做法 |
|---|---|
| 批准框的环境 | `TradeExecutor` 的确认请求携带订单所属环境（`TradeConfirmationRequest`），批准框与「虚拟资金 / 实盘」标识取自它，不读默认环境；`TradingRuntimes.ConfirmationRequested` 统一转发，没有订阅者一律拒绝（fail-closed） |
| 联动门 | `AlertEvent` 增 `Scope`（环境键，空 = 标的级），并入 `DedupeKey` 与联动门键；`IAlertGate.IsGated(market, symbol, scope)` = 标的级门或该环境的门。场所级告警（强平、风险）填本环境，所以一个环境的强平告警恢复不会放开另一个环境的门 |
| 实盘二次确认 | 从「切换环境」挪到「启动该环境的交易监控」与「在实盘环境创建策略」；「确认期间环境被切换」的守卫随运行时固定而在结构上不会发生，已移除 |
| 紧急停止 / 全部平仓 | `EmergencyStopService` 遍历全部已配置环境的运行时，**逐环境隔离失败**（一个环境的数据库或交易所异常挡不住其他环境停机）；停机标记始终登记，由风控拒单兜底；只有「监控未能完整停止」会中止；确认框列出受影响的环境清单 |
| 监控启动 | `MarketMonitor` 不再按具体客户端类型分支：账户前置校验走 `IExchangeReadiness`，订单推送走可选的 `IOrderUpdateStream`，价格走本环境的 `IVenuePriceFeed` |
| 默认环境变化 | 不影响任何运行时：各环境的监控与在途订单照常运行；`IMarketMonitorProvider` 及它打破的循环依赖随之消失 |

---

## 六、对冲轴

对冲组服务不认识任何一家交易所，只通过运行时与能力接口工作：

- `HedgePlanner`（纯计算）：把雷达机会翻译成对冲计划，判定两条腿能不能落在**已配置的环境**里（**两条腿必须同为实盘或同为测试环境**）；场所名映射靠 `DerivativesVenues.Of`，新增场所在那里登记即可。千倍合约（币安 `1000PEPEUSDT` 对 Hyperliquid `kPEPE`）各场所合约单位不同，应用不做换算，标「仅观察」；CEX-DEX 永远只观察。它同时是 `IHedgeScopeProvider`，让雷达扫描器在理论最优对不可执行时，从可执行的场所里再算一个最优对（只用于展示与对冲入口，不进告警与雷达战绩）。
- `HedgeGroupService.OpenAsync(HedgePlan)`：入参是「标的、结构、两条腿各自的环境与合约、名义本金」，**不含任何 UI 类型**；批准走自己的确认事件（`HedgeGroupService.ConfirmationRequested` → `HedgeConfirmationService` → `HedgeApprovalWindow`），没有订阅者即拒绝。将来策略引擎可作为第二个调用方直接调用同一入口，受同一批准门、联动门与风控约束；**本期不做自动开仓与自动平仓**。
- `HedgeMonitor`：每分钟对账、累加资金费、提示退出与净敞口失衡，与 `MarketMonitor` 同级、不要求任何环境开着自动交易。
- 腿的订单经各环境自己的 `TradeExecutor` 发出，订单标识 `strategy_id = hedge:{组 ID}`，所以风控、幂等下单、成交记录与持仓对账都沿用现有链路；对冲专用的只有组级预检、`RiskManager.ValidateHedgeLegAsync`、单笔资金费护栏的放行，以及「对冲腿独占」闸门（本环境同一合约上有未平的对冲腿时，非对冲订单一律被风控拒绝，防止手动单或策略出场悄悄改动对冲腿；对冲自己的订单与「全部平仓」不受影响）。

生命周期、状态机、预检与回滚的细节见 [`arbitrage-hedge-loop.md`](arbitrage-hedge-loop.md)。

---

## 七、现有三家场所的能力矩阵

| 场所 | 数据轴 | 行情（口径） | 就绪校验 | 订单推送 | 合约规则 | 资金费流水 |
|---|---|---|---|---|---|---|
| 币安 | `BinanceDerivativesSource`（无批量持仓量） | `BinanceVenuePriceFeed`（Last） | 合约客户端：单向持仓模式 | 仅现货环境（`BinanceUserDataStreamService`，按环境一个实例）；合约环境靠周期对账 | 现货与合约客户端 | 合约客户端（收入流水里的资金费） |
| OKX | `OkxDerivativesSource`（批量） | `OkxVenuePriceFeed`（Last） | 账户配置（`acctLv`、`posMode`、`ctIsoMode`） | 无 | 有（`instruments`，张 → 币折算） | 有（账单流水） |
| Hyperliquid | `HyperliquidDerivativesSource`（批量） | `HyperliquidVenuePriceFeed`（Mid） | 无（Agent 钱包凭证保存时一次校验） | 无 | 有 | 有（`userFunding`，`FuturesApi.Account.GetFundingHistoryAsync`，已登记进适配器护栏白名单；`usdc` 字段的正负号语义尚未用真实账户核对） |

---

## 八、新增一家交易所：要改什么

**场所特有、各写一份**：

1. `IVenueDerivativesSource` 实现（费率 / 持仓量 / 已结算历史）。
2. `IExchangeClientFactory` 实现：产出 `IExchangeClient` 与 `IVenuePriceFeed`，声明 `SupportedModes` 与 `IsConfigured`，按需让客户端实现可选能力（`IExchangeReadiness`、`IInstrumentRules`、`IFundingIncomeSource`）并让工厂返回 `IOrderUpdateStream`。

**登记（无法避免，枚举与环境键会落盘成为历史数据的主键，改名会让旧记录失联）**：

3. `TradingVenue` 枚举追加一个值（只追加，不改既有数值）。
4. `DerivativesVenues`：id 常量、`All`、`Of(TradingVenue)` 三处（`ServiceRegistrationTest` 校验 `All` 与注册表一致）。
5. `TradingEnvironmentKeys`：落盘的环境键与 `IsSupported` 矩阵（`TradingEnvironmentContractTest` 金标测试锁定既有键，新增键补进金标）。
6. `TradingEnvironmentService.GetDisplayName` / `GetDescription`：环境显示名与风险说明文案。
7. 凭证表单：凭证形状各异（币安 Key + Secret，OKX 再加 Passphrase，Hyperliquid 是地址 + Agent 私钥），在「交易所连接」页（`ApiKeyConfigViewModel` / `ApiKeyConfigView`）加一份，不做收口。
8. DI 注册（`App.Services/Services/ServiceCollectionExtensions.cs`）：`IVenueDerivativesSource` 与 `IExchangeClientFactory` 各一行；场所自己的公开数据客户端与凭证仓储随之注册（如 `OkxClient`、`HyperliquidClient`、`IHyperliquidCredentialStore`），「环境 → 客户端」字典由所有工厂的 `SupportedModes` 自动汇总，不用改。

**不改**：`CryptoDerivativesAggregator`、`ArbitrageRadarScanner`、`ArbitrageUniverseBuilder`、`FundingCandidateFinder`、`ArbitrageCostModel`、`StrategyEngine`、`MarketMonitor`、`TradeExecutor`、`RiskManager`、`EmergencyStopService`、`TradingRuntimes`、`HedgeGroupService`、`HedgeMonitor`、`HedgePlanner`、雷达与策略运行的 ViewModel。

场所进入对冲可执行范围的条件：有已配置的环境、客户端实现 `IInstrumentRules`；资金费记账还需要 `IFundingIncomeSource`（缺它不拒绝，只是净盈亏不含这条腿的资金费并在确认框里提示）。

---

## 九、失败隔离约定

隔离只在边界做一次，实现自身不捕获：

| 层 | 隔离点 | 语义 |
|---|---|---|
| 数据轴 | 聚合器 `QueryVenueAsync`（逐场所）、`QueryOpenInterestAsync`（逐批量场所）；雷达扫描器 `TryAsync`（逐来源，记入 `RadarSnapshot.Sources`） | 「未上市」与「失败」可区分；单个场所失败不影响其余；取消照常上传 |
| 行情轴 | 价格源内部自动重连，连接问题通过事件上报；订阅不因连接失败而抛出 | 中断与恢复可观测（风控告警），不让订阅方处理重连 |
| 执行轴 | 各环境运行时互相独立；`EmergencyStopService` 逐环境隔离 | 一个环境的异常挡不住其他环境停机与平仓 |
| 对冲 | `HedgeMonitor` 逐组隔离，资金费记账逐腿隔离；告警通道失败只记日志（状态已先落库） | 一个组或一条腿读不到交易所，不能让其余组 / 腿停止对账；读取失败绝不当作「腿已不在」，资金费查不到时水位不前进 |

---

## 十一、测试

| 测试 | 证明什么 |
|---|---|
| `ArbitrageRadarScannerTest`（`RegisteredFourthVenue_IsComparedWithoutScannerChanges`、`FourthVenueUnreachable_IsIsolated…`） | 注册第 4 个假场所后，扫描结果自动包含它；它不可达时被隔离并以自己的 `SourceName` 标注 |
| `ArbitrageUniverseBuilderTest`、`CryptoDerivativesAggregatorTest`、`FundingCandidateFinderTest` | 候选池次大持仓量、聚合器遍历注册表、选优口径不变 |
| `ServiceRegistrationTest`（`VenueDerivativesSources_ShouldMatchSupportedVenueList`、`EveryTradingVenue_ShouldMapToARegisteredVenueSource`、`EverySupportedTradingEnvironment_ShouldHaveItsOwnPriceFeed`） | `DerivativesVenues.All` 与已注册来源一致；每个 `TradingVenue` 都映射到已注册来源；每个支持的环境都由所属工厂造出属于自己的价格源 |
| `StrategyConfigViewModelTest.PriceKindHint_…` | 策略列表标明的价格口径随环境的价格源而变（成交价 / 买卖盘中间价） |
| `TradingRuntimesTest` | 每环境一个运行时且互不共享、环境来自已注册工厂与凭证检查、两个环境同时下单只到各自的交易所与账本、确认请求携带订单所属环境、无订阅者拒绝、联动门按环境、API 失败只熔断自己的环境、全局停机拒绝所有环境的订单 |
| `OkxVenuePriceFeedTest`、`HyperliquidVenuePriceFeedTest` | 价格源的订阅、解析、心跳、重连与环境主机 |
| `HedgeRig`（`tests/Trading`）| 假场所 + 假衍生品来源 + 真实仓储的对冲测试夹具，开仓 / 回滚 / 平仓 / 维护 / 监控的测试都建在它上面 |
| `TradingEnvironmentContractTest`、`HyperliquidAdapterGuardTest` | 环境键金标不变；适配器只调用登记过的 SDK 方法 |
