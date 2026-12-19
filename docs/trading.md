# 交易：环境、场所、执行链与对冲

> **本文职责**：交易域的当前实现——交易环境、场所插件化、执行链与风控、只读套利雷达、对冲闭环、交易台页面骨架。
> **不写**：AI 分析链路（见 [`architecture.md`](architecture.md)）、设计令牌与组件（见 [`design.md`](design.md)）、
> 表与本地文件登记（见 [`local-storage.md`](local-storage.md)）、信号与雷达战绩的统计口径（见 [`backtest-metrics.md`](backtest-metrics.md)）。
> **状态**：代码与测试已交付，但**没有任何一条交易路径在真实交易所环境跑过**——见第十节。

---

## 一、范围与边界

- **只有虚拟币可以交易**。A 股没有交易能力，也没有资产数据来源：交易台（含资产总览）在 A 股下整条隐藏。
- **三个场所**：币安（现货 + 合约）、OKX（仅合约）、Hyperliquid（仅永续）。Bybit 已于 2026-12-02 移除（本机持续 403）。
- **套利雷达默认关闭、本身只读**：只有资金费类机会行有「对冲」入口（见第七节），CEX-DEX 价差与稳定币脱锚没有任何下单入口。
- **A 股、链上代币、DEX**：不参与交易、策略、风控与持仓核算，相关路径一律明确拒绝，不做降级（见 [`architecture.md`](architecture.md) 5.1）。
- **不做**：出入金与跨场所保证金划转、自动再平衡、DEX 应用内签名（见 [`archive/trading-venue-hyperliquid.md`](archive/trading-venue-hyperliquid.md) 的 DEX 提案）、A 股实盘。

---

## 二、交易环境（场所 × 模式）

### 2.1 二元组而非单一枚举

```csharp
public readonly record struct TradingEnvironment(TradingVenue Venue, TradingMode Mode)
```

| 枚举 | 取值（**会落盘，不得改名或改数值**） |
|---|---|
| `TradingVenue` | `Binance = 0`、`Okx = 1`、`Hyperliquid = 2` |
| `TradingMode` | `LiveSpot = 0`、`LiveFutures = 2`、`FuturesTestnet = 3`、`SpotDemo = 4` |

**为什么不把场所塞进 `TradingMode`**：那会变成"场所 × 模式"的隐性笛卡尔积，加第三个交易所就要再加几个枚举值，
且"现货与合约共用一套密钥"之类的配对逻辑会越来越扭曲。

**组合的合法性由使用方判定，不由类型强制**：`(Okx, LiveSpot)` 是"不支持的组合"而不是"不可能的值"——
它必须能表达出来，才能让 `TradingEnvironmentKeys.From` 明确抛错，而不是因为构造不出而静默落到某个默认分区。

派生属性：`IsTestnet`（测试网 / Demo，虚拟资金，不计入净值，启动与创建策略不需要实盘二次确认）、
`IsFutures`（合约，买卖方向需要结合持仓判断开平仓）。

### 2.2 环境键

`TradingEnvironmentKeys` 把每个环境映射成一个**落盘的分区键**（如 `crypto-binance-futures-testnet`），
用在交易表的 `environment` 列与凭证文件名上。**上线后不能改名**，否则旧记录失联。
`TradingEnvironmentKeys.IsSupported` 是"该组合是否受支持"的唯一判定：

| 场所 | 支持的组合 |
|---|---|
| 币安 | `LiveSpot` / `LiveFutures` / `FuturesTestnet` / `SpotDemo` 四种 |
| OKX | 仅 `LiveFutures` 与 `FuturesTestnet`（模拟盘走请求头，仍是合约模式） |
| Hyperliquid | 仅 `LiveFutures`（主网 = 实盘）与 `FuturesTestnet`（测试网 = 模拟） |

`TradingEnvironmentContractTest` 以金标测试锁定既有环境键字符串；新增键要补进金标。

### 2.3 凭证

凭证形状因场所而异，**不做统一抽象**，由「交易所接入」页按所选场所切换表单：

| 场所 | 凭证 | 存储 |
|---|---|---|
| 币安 | API Key + Secret | `trading-credentials.dat`（加密），按 `(Venue, Mode)` 分区。实盘现货与合约共享同一组 Key；现货 Demo 与合约 Testnet 分别申请、分别保存，不联动 |
| OKX | API Key + Secret + **Passphrase** | 同上 |
| Hyperliquid | 主账户地址 + **Agent 钱包私钥**（保存时联网核对一次） | 独立文件，经系统安全存储保护；私钥比 API Key 敏感（Agent 没有 IP 白名单） |

**没有功能开关**：Hyperliquid 与币安 / OKX 一样，模拟与实盘并列出现在场所下拉里，主网走同一条资金安全链。

### 2.4 默认环境

`TradingEnvironmentService` 只剩「**默认环境**」这一个职责：页面筛选的初值、新建策略的默认值、聊天侧工具省略环境时的取值。

> **任何资金安全判断都不得读取它**。它只表达"用户关注哪一个"，**不决定订单发往哪里**——每笔订单只去所属策略所在的环境。

---

## 三、三个轴：场所插件化

新增一家交易所**不改**雷达扫描器、候选池、`FundingCandidateFinder`、`ArbitrageCostModel`、`StrategyEngine`、
`MarketMonitor`、`TradeExecutor`、`RiskManager`、`EmergencyStopService`、`TradingRuntimes`、`HedgeGroupService`、
`HedgeMonitor`、`HedgePlanner`，也不改雷达与策略运行的 ViewModel。

```mermaid
flowchart LR
subgraph dataAxis [数据轴 雷达与护栏]
  src[IVenueDerivativesSource 每场所一个] --> agg[CryptoDerivativesAggregator]
  agg --> scan[ArbitrageRadarScanner]
  scan --> find[FundingCandidateFinder 不改]
  src --> guard[RiskManager 资金费护栏]
end
subgraph execAxis [执行轴 按环境并行]
  fac[IExchangeClientFactory 含 CreatePriceFeed] --> rts[TradingRuntimes]
  rts --> runtime[TradingVenueRuntime 每环境一张完整图]
end
subgraph hedgeAxis [对冲]
  radarRow[雷达行 对冲按钮] --> hedge[HedgeGroupService.OpenAsync]
  hedge --> runtime
  mon[HedgeMonitor] --> runtime
end
```

三个轴互相独立：一家交易所可以只实现数据轴（只读观察）。
**环境（场所 × 模式）才是执行与行情的单位**，场所是数据的单位——Hyperliquid 测试网是独立盘口、OKX 模拟盘的行情主机与实盘不同，
所以行情与执行按环境，公开数据（费率 / 持仓量）按场所。

### 3.1 数据轴：`IVenueDerivativesSource`

文件 `App.Services/Applications/Market/IVenueDerivativesSource.cs`，返回既有的 `VenueDerivativesQuote`
（它在 `Agents` 层，`DataProviders` 引用不到，所以接口放 App.Services）。

| 成员 | 含义 |
|---|---|
| `Venue` | 场所名，**必须取自 `DerivativesVenues` 常量**：它会随雷达机会战绩写进 `radar_opportunities`，改名会让旧记录无法评估 |
| `SourceName` | 雷达「数据来源」状态条里的展示名（如「Binance 合约」） |
| `SupportsBatchOpenInterest` | 能否一次取全市场持仓量；只有批量场所参与候选池构建 |
| `GetPerpetualAsync(baseAsset)` | 该币种的永续报价；常规命名下没有该合约返回 `null`（未上市，与失败可区分） |
| `GetOpenInterestByBaseSymbolAsync()` | 全市场持仓量名义值（USD），键为基础币种符号；仅批量场所调用 |
| `GetSettledFundingAsync(contract, start, end)` | 已结算资金费，雷达战绩评估与 7 天历史共用；**故障向外抛出，调用方不得当作「没有费率」** |

**谁遍历注册表（都不认识具体场所）**：

- `CryptoDerivativesAggregator` 注入 `IEnumerable<IVenueDerivativesSource>`，对每个来源并发查询并**逐场所隔离**（`NotListed` / `Failed` 带首行原因，取消照常上传）。
- `ArbitrageRadarScanner` 的数据来源条取注册表的 `SourceName`；现货价仍直接问币安（现货腿只有币安能执行，不抽象）。
- `ArbitrageUniverseBuilder`：候选池按**次大持仓量**排序（任意两个场所组合里最大的较小一侧），三个以上场所上市同一币种时薄的那家不再拉低排序。
- `FundingCandidateFinder`：取「最高 vs 最低年化」本来就是 N 个场所里毛差最大的一对，不需要改。
- `RiskManager` 的资金费护栏读**订单所属场所自己的**报价（`DerivativesVenues.Of(environment.Venue)`），「报价不可用则放行」的语义不变。

`DerivativesVenues.All` 是静态清单（拿不到 DI 的纯计算与战绩评估要用它判断"场所是否仍受支持"），
与已注册来源是否一致由 `ServiceRegistrationTest` 保证。`DerivativesVenues.Of(TradingVenue)` **刻意不写默认分支**——
新增交易场所漏登记时在第一次使用处抛错，不会落到别的场所的数据上。

### 3.2 行情轴：`IVenuePriceFeed`

文件 `Trading/Abstractions/IVenuePriceFeed.cs`。一个环境一个价格源，策略触发等需要「该场所价格」的组件只认这个接口：

| 成员 | 含义 |
|---|---|
| `Environment` | 所属环境（Hyperliquid 测试网、OKX 模拟盘各有自己的行情主机与价格） |
| `PriceKind` | 价格口径 `Last` / `Mid`，**差异显式写出、不强行对齐**。界面在策略列表标题下标明「触发条件按成交价 / 买卖盘中间价判断」（`StrategyConfigViewModel.PriceKindHint`） |
| `PriceUpdated(symbol, price)` | 应用内部符号（`BTCUSDT`）与价格；在推送线程上触发，处理方不得阻塞 |
| `ConnectionInterrupted` / `ConnectionRestored` | 风控的「行情连接中断」告警用；首次连接不触发 Restored |
| `SubscribeAsync(subscriberKey, symbols)` / `UnsubscribeAllAsync` | 每个订阅方整体替换自己的标的集合，实际订阅为并集，并集为空时断开；连接问题通过事件上报并内部自动重连，订阅本身不因连接失败而抛出 |

工厂同时产出该环境的客户端与行情流（`IExchangeClientFactory.CreatePriceFeed(mode)`），没有集中的「价格源注册表」。

| 场所 | 实现 | 口径 | 要点 |
|---|---|---|---|
| 币安 | `BinanceVenuePriceFeed`：包装全应用共用的 `BinanceWebSocketService` | `Last` | 订阅方 key 加环境前缀，各环境订阅集合互不覆盖，共用同一条连接；合约环境沿用现货最新价（既有行为，价差通常很小） |
| OKX | `OkxVenuePriceFeed`：公共 WebSocket `tickers` | `Last` | 实盘与模拟盘各连各的主机；空闲不超过 30 秒发字符串 `ping`；每个合约一条订阅，不存在的合约只拒绝那一个 |
| Hyperliquid | `HyperliquidVenuePriceFeed`：公开 WebSocket `fastAssetCtxs` | `Mid` | 全市场推送、订阅一次、本地按币过滤；首条全量快照，之后只推变化；消息是 base64 的裸 DEFLATE JSON。**不用已弃用的 `allMids`**（每条全量，带宽高一个数量级）。主网与测试网各自的主机 |

OKX 与 Hyperliquid 共用基类 `WebSocketPriceFeed`（生命周期闸门 + 指数退避重连 + 心跳 + 单次失败隔离）。
符号归一在各自 feed 里（OKX `{BASE}-USDT-SWAP`；Hyperliquid `BTCUSDT → BTC`，**不做 1000X ↔ kX 的单位换算**，
与下单适配器的白名单口径一致，对不上的币就收不到价格），不建中心注册表。

**为什么 Hyperliquid 的行情推送不放在适配器目录**：`Trading/Exchanges/Hyperliquid/` 有「只走 REST、不得使用 WebSocket 与 SDK 非白名单方法」的
资金安全护栏（`HyperliquidAdapterGuardTest`）。行情推送是只读公开数据、不带凭证、不使用 SDK，所以放在 `Trading/Exchanges/PriceFeeds/`，不触碰那条护栏。

### 3.3 执行轴：工厂与可选能力

`IExchangeClientFactory`（`Trading/Abstractions`）每个场所一个：

| 成员 | 含义 |
|---|---|
| `Venue` / `SupportedModes` | 本工厂负责的场所与它支持的模式；组合根汇总成「环境 → 客户端」字典。不要退回 `Enum.GetValues<TradingMode>().ToDictionary(...)`（那要求单个工厂支持每个枚举值） |
| `Create(mode)` | 构建该模式的交易所客户端（调用方持有生命周期） |
| `CreatePriceFeed(mode)` | 该环境的价格源，由工厂持有、随工厂释放 |
| `IsConfigured(mode)` | 该模式是否已配置凭证。各场所凭证位置不同，只有工厂知道去哪查 |
| `CreateOrderUpdateStream(mode)` | 订单推送流；没有推送能力返回 `null`（默认），靠周期对账兜底 |

**可选能力不进 `IExchangeClient`**，各自是窄接口，运行时用 `rawClient as IXxx` 探测；有就用、没有就按各自的「缺失语义」处理，使用方不关心是哪家交易所：

| 能力接口 | 作用 | 谁消费 | 场所没有它时 |
|---|---|---|---|
| `IExchangeReadiness` | `EnsureReadyAsync`：监控启动前校验账户配置（持仓模式、保证金划转等），不满足就抛带原因的异常 | `MarketMonitor` 启动 | 不做前置校验 |
| `IOrderUpdateStream` | 订单进入终态 / 部分成交时立即触发对账 | `MarketMonitor`（可选依赖） | 只靠周期轮询对账 |
| `IInstrumentRules` | `GetInstrumentRulesAsync`：步长、最小数量、最小名义（数量一律以基础币计，OKX 的「张」在客户端内折算） | 对冲预检（对齐两条腿数量） | **对冲预检拒绝这个场所**：没有规则就无法对齐两条腿 |
| `IFundingIncomeSource` | `GetFundingIncomeAsync`：账户在某合约上实际收付的资金费流水（自水位起连续的一段；**取不到抛异常，不返回空表**） | `HedgeGroupService` 资金费记账 | 这条腿的资金费不进对冲组净盈亏，预检在确认框里提示 |
| `IExchangeInstruments` | `GetTradableSymbolsAsync`：当前环境支持的 USDT 计价可交易对 | 策略创建页加载标的下拉 | 页面明确报“不支持查询可交易对”，不能创建策略；不允许退回手输绕过 |

`HealthTrackingExchangeClient` 包住每个环境的客户端做 API 健康度埋点（**一个环境一份健康度**，某个场所的网络故障不会让其他环境的风控误熔断）。
它必须转发 `SupportsTrailingStop`、`ClientOrderIdMaxLength` 与 `PlacementResponseOmitsCommission`——漏转发时调用方读到的是接口默认值（币安口径），
`HealthTrackingExchangeClientTest` 守这条。

### 3.4 三家能力矩阵

| 场所 | 数据轴 | 行情（口径） | 就绪校验 | 订单推送 | 合约规则 | 资金费流水 | 可交易对 |
|---|---|---|---|---|---|---|---|
| 币安 | `BinanceDerivativesSource`（无批量持仓量） | `BinanceVenuePriceFeed`（Last） | 合约客户端：单向持仓模式 | 仅现货环境（`BinanceUserDataStreamService`，按环境一个实例）；合约环境靠周期对账 | 现货与合约客户端 | 合约客户端（收入流水里的资金费） | 有 |
| OKX | `OkxDerivativesSource`（批量） | `OkxVenuePriceFeed`（Last） | 账户配置（`acctLv`、`posMode`、`ctIsoMode`） | 无 | 有（`instruments`，张 → 币折算） | 有（账单流水） | 有 |
| Hyperliquid | `HyperliquidDerivativesSource`（批量） | `HyperliquidVenuePriceFeed`（Mid） | 无（Agent 钱包凭证保存时一次校验） | 无 | 有 | 有（`userFunding`；`usdc` 字段的正负号语义尚未用真实账户核对） | 有 |

### 3.5 新增一家交易所：要改什么

**场所特有、各写一份**：

1. `IVenueDerivativesSource` 实现（费率 / 持仓量 / 已结算历史）。
2. `IExchangeClientFactory` 实现：产出 `IExchangeClient` 与 `IVenuePriceFeed`，声明 `SupportedModes` 与 `IsConfigured`，按需让客户端实现可选能力，并让工厂返回 `IOrderUpdateStream`。

**登记（无法避免，枚举与环境键会落盘成为历史数据的主键，改名会让旧记录失联）**：

3. `TradingVenue` 枚举追加一个值（**只追加，不改既有数值**）。
4. `DerivativesVenues`：id 常量、`All`、`Of(TradingVenue)` 三处。
5. `TradingEnvironmentKeys`：落盘的环境键与 `IsSupported` 矩阵，并把新键补进 `TradingEnvironmentContractTest` 金标。
6. `TradingEnvironmentService.GetDisplayName` / `GetDescription`：环境显示名与风险说明文案。
7. 凭证表单：在「交易所接入」页（`ApiKeyConfigViewModel` / `ApiKeyConfigView`）按需加一份，不做收口。
8. DI 注册（`App.Services/Services/ServiceCollectionExtensions.cs`）：`IVenueDerivativesSource` 与 `IExchangeClientFactory` 各一行，场所自己的公开数据客户端与凭证仓储随之注册；「环境 → 客户端」字典由所有工厂的 `SupportedModes` 自动汇总，不用改。

场所进入对冲可执行范围的条件：有已配置的环境、客户端实现 `IInstrumentRules`；资金费记账另需 `IFundingIncomeSource`（缺它不拒绝，只是净盈亏不含这条腿的资金费并在确认框提示）。

### 3.6 失败隔离

隔离只在边界做一次，实现自身不捕获：

| 层 | 隔离点 | 语义 |
|---|---|---|
| 数据轴 | 聚合器 `QueryVenueAsync` / `QueryOpenInterestAsync` 逐场所；雷达扫描器 `TryAsync` 逐来源 | 「未上市」与「失败」可区分；单个场所失败不影响其余；取消照常上传 |
| 行情轴 | 价格源内部自动重连，连接问题通过事件上报；订阅不因连接失败而抛出 | 中断与恢复可观测（风控告警），不让订阅方处理重连 |
| 执行轴 | 各环境运行时互相独立；`EmergencyStopService` 逐环境隔离 | 一个环境的异常挡不住其他环境停机与平仓 |
| 对冲 | `HedgeMonitor` 逐组隔离，资金费记账逐腿隔离；告警通道失败只记日志（状态已先落库） | **读取失败绝不当作「腿已不在」**；资金费查不到时水位不前进 |

---

## 四、运行时：按环境并行

### 4.1 `TradingRuntimes` 与 `TradingVenueRuntime`

`TradingRuntimes`（具体类、单例，不建接口——只有一个实现，测试靠 `virtual` 成员替换）按「环境」持有 `TradingVenueRuntime`：

- 每个环境一张**完整的对象图**，首次使用时创建、之后常驻：客户端（含健康度埋点）、`TradingDataService`、策略 / 组合 / 绩效服务、`RiskManager`、
  `TradeExecutor`、订单同步与持仓对账、条件单服务、强平与风险告警评估、AI 信号执行器、`StrategyEngine`、`MarketMonitor`、限价单超时撤单，
  以及三个可选能力（没有就是 `null`）。构造时绑定固定环境，彼此只引用本环境的实例，**不存在「运行中切换环境」这类状态**。
- 各环境的订单、策略、持仓、成交记录与风控限额按环境分区存储，互不串数据；币安实盘合约与 OKX 模拟合约可以同时运行。
- `SupportedEnvironments` 来自各工厂的 `SupportedModes`；`ConfiguredEnvironments` 来自 `IsConfigured` 且**每次访问时现查**——
  用户保存或清除凭证后无需重建运行时（创建过程不访问网络也不读凭证，凭证在每次调用时才读）。
- 停机标记（`TradingHaltState`）、告警与分析报告缓存是全局的，由各运行时共享。

### 4.2 随之变化的资金安全链

| 项 | 现在的做法 |
|---|---|
| 批准框的环境 | `TradeExecutor` 的确认请求携带**订单所属环境**（`TradeConfirmationRequest`），批准框与「虚拟资金 / 实盘」标识取自它，不读默认环境；`TradingRuntimes.ConfirmationRequested` 统一转发，**没有订阅者一律拒绝**（fail-closed） |
| 联动门 | `AlertEvent.Scope`（环境键，空 = 标的级）并入 `DedupeKey` 与联动门键；`IAlertGate.IsGated(market, symbol, scope)` = 标的级门或该环境的门。所以一个环境的强平告警恢复不会放开另一个环境的门 |
| 实盘二次确认 | 挂在「在实盘环境启动策略（启用 / 恢复运行）」与「在实盘环境创建策略」上，详见 4.3；「确认期间环境被切换」的守卫随运行时固定而**在结构上不存在** |
| 紧急停止 / 全部平仓 | `EmergencyStopService` 遍历全部已配置环境的运行时，**逐环境隔离失败**；停机标记始终登记，由风控拒单兜底；只有「监控未能完整停止」会中止；确认框列出受影响的环境清单 |
| 监控启动 | `MarketMonitor` 不按具体客户端类型分支：账户前置校验走 `IExchangeReadiness`，订单推送走可选的 `IOrderUpdateStream`，价格走本环境的 `IVenuePriceFeed` |

### 4.3 策略启停与引擎

**没有「自动交易」总开关**：用户的动作是「让某条策略运行」，每个环境的引擎（`MarketMonitor`）跟着策略走，不另设一个与之脱节的闸门。
曾经的总开关会让「策略显示运行中、实际没人执行」成为常态（启用策略后还要再去状态条开一次开关），所以拿掉。

| 动作 | 引擎 | 实盘确认 |
|---|---|---|
| 启用一条策略（含 AI 策略） | 引擎没在运行就先启动，**启动成功后才把策略标为运行中**；紧急停止期间 `StartAsync` 静默拒绝，视图模型据 `IsRunning` 判断并报错，策略保持暂停 | 引擎要启动、且即将运行的策略里有会下真单的（非影子模式）才确认——引擎一启动，该环境所有运行中的策略一起开始执行，所以重启前遗留的运行中策略也计入；引擎已在运行则不再确认 |
| 创建策略 | 创建即启动：先确保引擎运行，再落库 | 「在实盘环境创建策略」一次确认；同一次确认覆盖随之拉起的引擎，不重复弹框 |
| 暂停 / 删除策略 | 本环境库里**没有任何运行中的策略**时停止引擎（读库而不是读页面列表：列表只是加载时的快照，AI 执行器会在后台随时新建运行中的追踪止损伴随策略） | 安全方向，零确认 |
| 应用重启 | **不自动恢复**：策略保持「运行中」，引擎是关的，策略区顶部出现提示条「恢复运行 / 全部暂停」；恢复运行 = 启动引擎（实盘确认），全部暂停 = 把它们逐条置为暂停 | 同启用 |
| 紧急停止 | `EmergencyStopService` 暂停全部运行中的策略并停止各环境引擎；解除后策略保持暂停，由用户逐条重新启用 | — |

- **测试网 / Demo 不确认**：虚拟资金，与 `IsTestnet` 的既有语义一致。
- **启动失败不改状态**：先启动引擎再改策略状态；接入校验（`IExchangeReadiness`）抛出的异常原样展示，策略仍是暂停。
- **不选「重启后把运行中的策略重置为暂停」**：引擎下次启动时的条件单对账会把「策略不是运行中」的本应用条件单当孤儿撤掉，
  重置会让用户一次重启就丢掉持仓在交易所的止损 / 止盈保护；保持运行中、只是不执行，条件单继续留在交易所。
- **引擎不会自行停止**：策略被系统自动完结 / 暂停（止损触发后完结、定投止损暂停等）后，若库里已没有运行中的策略，引擎会继续空转——
  不再订阅任何行情，仍做订单推送与 5 分钟一次的持仓对账——直到用户下一次暂停、删除或紧急停止。

---

## 五、执行链与风控

### 5.1 链路

```
StrategyEngine / AISignalStrategyExecutor
  → TradeExecutor.ExecuteOrderAsync
      → RiskManager.ValidateOrderAsync（风控）
      → 人工确认（实盘 / 受门控时）
      → symbol 锁 + 客户端快照
      → IExchangeClient 下单（含重试）
      → trade_records 落库与成交回写
      → 持仓 / 每日统计 / 告警
```

**交易 Agent 只读，写操作不暴露给模型**：`TradingAgent` 只持有账户余额 / 持仓 / 订单状态、策略查询与行情指标工具，
不含下单、撤单、改策略状态、建护栏。下单只经 `AISignalStrategyExecutor` 解析 JSON 决策后走 `TradeExecutor`
（置信度门控、仓位上限、方向校验、风控），否则模型一次工具调用就能绕过这些校验。
回归测试：`TradingAgentFactoryTest.TradingAgentTools_ShouldBeReadOnly`。

### 5.2 风控分层

| 层 | 内容 |
|---|---|
| 账户级 | 单笔名义、总仓位占比、名义敞口、保证金 |
| 单策略 | `ValidateOrderAsync` 的 `strategyId` 参数，与账户级**取更严者** |
| 连续亏损熔断 | `daily_stats.consecutive_losses`（只计已实现盈亏） |
| 日亏损熔断 | `daily_stats` 的当日已实现盈亏 / 权益，阈值 `MaxDailyLossPercent` |
| 回撤熔断 | 近 30 天 `account_snapshots` 净值峰值 |
| 合约名义总敞口 | Σ\|持仓名义\| / 权益（现货仓位占比无法反映杠杆风险） |
| API 错误率熔断 | `ApiHealthMonitor` 在**每个环境**的 `HealthTrackingExchangeClient` 统一埋点，5 分钟滑窗 |
| 同时持仓标的数 | `MaxConcurrentPositions`（相关性风险的落地代理） |
| 资金费护栏 | `FundingRateGuardMinutes` / `FundingRateTolerancePercent`：临结算且费率对本方向不利时推迟开仓。读**订单所属场所**的报价 |
| 对冲腿独占 | 本环境同一合约上有未平的对冲腿时，非对冲订单一律拒单（见 7.5） |
| 实盘准入 | `LivePromotionGate`（`RequireLivePromotion`）；自动策略 ID 查无对应策略时按未通过处理 |

**风控软约束的 fail-open 边界（有意决策）**：同时持仓标的数上限与资金费护栏属「额外收紧」的择时 / 相关性约束，
其辅助查询（交易所持仓列表、资金费率）失败时记日志后**跳过该项校验**——软约束不应因数据源抖动挡掉全部开仓。
这是对「禁止吞异常返回空集合」的白名单豁免。**资金安全链保持 fail-closed**：杠杆设置失败、现货卖单余额校验、
合约开平仓判定、实盘准入闸门失败一律拒单；对冲腿的风控取不到账户信息同样拒单（`ValidateHedgeLegAsync` 把异常变成明确拒绝，
异常若逃出风控，开仓流程会跳过回滚，已成交的第一腿就成了没人管的孤腿）。

**退出单不触发逐单确认**：`RequireConfirmation` 只约束开仓。退出单（止损、对冲平仓与回滚、紧急平仓）以 `isExitOrder` 进风控，
不会得到「需人工确认」——对冲的两条腿并发平仓时逐单确认会同时弹出两个确认框，其中一条超时或被拒就留下单腿敞口；
止损等待人工点击期间行情还在动。**条件单也不经 `ValidateOrderAsync`，但停机与对冲腿独占两道硬闸门不放过它**
（`RiskManager.ValidateConditionOrderAsync`，`PlaceConditionOrderAsync` / `PlaceSpotProtectiveOcoAsync` 挂单前调用）：
紧急停止之后不能再挂新条件单；对冲腿所在的合约上不能再挂不受对冲服务管理的 reduceOnly 条件单。已经挂在交易所上的条件单不受影响。

### 5.3 资金正确性约定（每条对应一个曾经会静默亏钱的缺陷）

- **AI 决策方向必须驱动下单方向**：`AISignalStrategyExecutor.ExecuteDecisionAsync` 用 `decision.IsBuy ? Buy : Sell` 决定 `entrySide`，
  不得退回固定 `strategy.Side`（那会让 AI 的 SELL 决策只进日志）。现货 SELL 走 `requireClose: true`，无持仓时由 `TradeExecutor` 拒绝，不能变成凭空做空。
  方向驱动后，**硬性边界与影子退出的持仓方向必须从本地账本解析**（`ResolveIsLongPositionAsync` / `RecordShadowExitAsync` 按方向分列结算），
  不得再用 `strategy.Side`——合约下 AI 反向开空后 Side 已不代表持仓方向。
- **护栏不得被二次覆盖**：以下单前该策略自身是否有未平仓持仓区分首次建仓与加仓，有则保留原止损止盈价、并把数量对齐到该策略全部未平余量。
  用新价重算会静默抬高 / 压低已有仓位的止损。
- **订单类型必须是显式映射**：`ToExchangeOrderType` 的 switch 不可退回 `type.ToString().ToUpperInvariant()`
  （会产出 `STOPMARKET`，交易所拒单后只在日志留一条 warning，表现为"策略看起来有止损、实际没有"）。回归测试：`ExchangeOrderTypeMappingTest`。
- **下单幂等由「回查收敛」保证，不依赖交易所去重**：普通下单 `clientOrderId` 每次调用随机生成并在提交前作为本地记录主键落库；
  结果不确定时只用 `GetOrderByClientOrderIdAsync` 查单，不重发 POST；未决意图阻止同标的再次提交。
  **不要改成按业务键确定性派生**：交易所只对未完结订单按幂等 ID 去重，同键合法重复下单（手动二连、网格震荡再触发）会被误判成重复。
  条件单的 `MC` 前缀 ID 除外——策略 + 腿与订单 1:1 映射，确定性 ID 正是对账所依赖的。
- **杠杆设置失败即拒开仓**：`SetLeverageAsync` 失败仍下单会以交易所默认（常 20x）成交，而 UI 显示 10x。平仓（reduceOnly）不受此限。
- **持仓真相在交易所**：`PositionReconciliationService` 在监控启动与每 5 分钟以交易所持仓校准本地 `positions` 账本；
  现货卖出校验在 `RiskManager` 里取「本地 FIFO 与交易所余额的**更严者**」，不得只信本地账本。
  对账修正必须先取该标的的 `TradeExecutor.GetExecutionGate`（两阶段：批量对比找漂移 → 锁内用最新数据复核再写），
  不加锁会在"读到旧快照 → 交易落库 → 覆盖回旧值"的竞态下清掉新成交。对账写入属受控例外，见 [`local-storage.md`](local-storage.md)。
- **交易所侧保护优先**：退出型策略（含 AI 策略首次成交后的固定护栏）挂 reduceOnly 条件单；双腿用 `MC` + 策略 ID + `S`/`T` 区分，
  任一腿成交即撤另一条腿（OCO）。`HasLiveOrder` 为 true 时客户端评估跳过，防止双触发。
- **`clOrdId` 长度按场所自适应**：`IExchangeClient.ClientOrderIdMaxLength`（币安 36 / OKX 32）。
  `BuildConditionOrderClientOrderId(strategyId, leg, maxLength)` 超限时改用 `ShortStrategyToken`（SHA-256 前 8 字节的 16 位 hex）。
  短标识不可逆，`ParseClientOrderId` 按「正向计算候选策略的短标识」匹配，**匹配不到时必须返回 token 本身而不是 null**——
  孤儿单清理正依赖这个语义（策略已删除 → 不在候选里 → 返回 token → 不在 protectiveIds → 撤单）。
- **异常形状是资金安全契约**：`TradeExecutor` 靠异常形状判定订单是否落地——**无内层异常的 `FriendlyException` = 明确被拒**（记 REJECTED）；
  其余异常 = 状态未知，先按客户订单 ID 回查，回查失败则冻结该交易对等人工作业。
  OKX 的业务拒绝抛 `OkxApiException`（继承 `FriendlyException` 且不带内层异常），服务端故障（5xx / 408）抛 `HttpRequestException`（必须回查）。
  OKX 的结果未知码 `50004`（超时，文档明说不代表成败）、`50013`（系统繁忙）、`50026`（系统错误）同样按 `HttpRequestException` 处理，不能记为被拒；`50011` 限频才是明确被拒。
  post_only 订单在 OKX 会被受理后立即撤销（`state=canceled` + `cancelSource=31`），适配器回读识别后抛 `PostOnlyWouldTakeException`（上游回落为市价单）。
- **手续费补查失败不影响落账**：币安（现货与合约共用同一个适配器基类）的下单回执不含手续费资产（`PlacementResponseOmitsCommission`），成交后要再查一次单。补查失败（接口抖动、成交明细延迟）时按下单回执入账、手续费缺失并记警告，
  不抛出——否则已成交的订单落不了账，意图记录停在 `ExchangeOrderId=0`，该交易对会被「有待核对的下单请求」冻结。取消仍照常传播。
- **签名请求不自动重发**：下单不是幂等的（重发可能重复下单），所以 `"Okx"`（公共行情，GET，可重试）与
  `"OkxTrading"`（签名请求，`Retry.DisableForUnsafeHttpMethods()`）是两个 HttpClient。
- **数量单位换算只在客户端边界做**：OKX 的 `sz` / `pos` / `accFillSz` / `lotSz` 都按**张**计（一张 = `ctVal × ctMult` 个币）。
  出站币数 → 张数（向下取整到 `lotSz`，宁可少下不可超量），入站张数 → 币数。合约规格来自公共 `instruments`，**内存缓存 1 小时**，不落库。
  折算后不足一个步长、开仓低于合约 `minSz`、或没有该合约：本地明确拒绝，不发 `sz=0` 的单；**减仓单只要求一个步长**（减少敞口的动作不被最小量挡住）。
  限价与条件单触发价按 `tickSz` 取整。`instType=SWAP` 的批量接口也返回币本位 `-USD-SWAP` / `-USDC-SWAP`，适配器与数据层只认 `-USDT-SWAP`（`DerivativeContractNames.IsOkxLinearSwap`），
  否则币本位盘口会把同一币种的持仓量虚增、币本位持仓会被当成 USDT 持仓。
- **时间与表结构**：交易表的 `created_at` / `completed_at` / `opened_at` / `last_triggered_at` 一律以 UTC 写入（`ToString("O")`），读取时用 `RoundtripKind` 还原，界面展示再转本地时间；读成本地时间会让超时撤单、签名评估间隔、定投间隔等全部偏一个时区。`RiskConfig` 是 JSON 持久化，新增字段直接加属性（无迁移）；新增交易表或列走 `TradingSchemaInitializer` 并补迁移测试。

### 5.4 紧急停止与全部平仓

- **紧急停止（kill switch）是总闸**：`EmergencyStopService` 有两条独立路径——「停止策略并撤单」与「停止并全部平仓」。
  停机标记持久化在 `trading_control`（全局，不随环境分键），由 `RiskManager` 拒单 + `MarketMonitor` 拒绝启动双重强制执行；
  解除停机**不自动恢复策略**（由用户逐个启用）。两条路径都遍历全部已配置环境，逐环境隔离失败。
- **紧急停止可以重复执行**：已处于停机状态时再点一次不会重复登记停机与告警，但会重新核对——再次暂停仍在运行的策略、停止监控、
  逐环境撤销本应用（`MA` 前缀）的未成交订单（逐单隔离失败，手动在交易所挂的单不动）。「全部平仓」在停机状态下依然可用：
  停机后再追加的平仓不应被自己的总闸挡住。未成交的限价单会在停机时一并撤掉，否则它日后成交会把仓位重新做出来。
- **紧急平仓绕过风控与确认，但不绕过安全机制**：仍走 `TradeExecutor` 的客户端快照、symbol 锁、合约开平仓判定、网络重试、成交记录与持仓回写。
- **合约强平距离是一等风险指标**：`LiquidationRiskEvaluator` 周期评估 `|标记价-强平价|/标记价`，Critical 级登记联动门（阻止该标的自动加仓），
  距离恢复后必须用**固定标题**调用 `RaiseAlertClearedAsync` 释放。
- **执行质量**：策略限价单超时由 `PendingOrderTimeoutService` 撤单告警（手动单不处理）；市价单成交后计算滑点，超阈值告警；
  部分成交即告警（"触发≠完成"）；超过 `LimitOrderTimeoutSeconds` 仍未成交的余量由 `OrderStateSyncService.CancelRemainingIfExpiredAsync` 撤掉并告警实际成交量。
- 界面上的位置、危险色按钮与确认框规则见 [`design.md`](design.md) 7.10 与 [`src/MarketAssistant.App/AGENTS.md`](../src/MarketAssistant.App/AGENTS.md)。

### 5.5 策略类型

| 类型 | 说明 |
|---|---|
| 智能策略（AI 信号） | `AISignalStrategyExecutor` 解析模型 JSON 决策后走 `TradeExecutor`；影子模式只记模拟成交，不下真单，免确认 |
| 定投（DCA） | 按间隔定投，均价止盈止损 |
| 区间网格 | 逐批卖出与停止清仓，库存按策略归属（见 `positions` 的 FIFO 批次） |

策略对象带 `Environment`（由读取它的仓储按 `environment` 列填充），各环境的运行时只读写自己的分区。

---

## 六、只读套利雷达

### 6.1 三类机会

| 机会 | 判定 | 可执行性 |
|---|---|---|
| 跨所资金费率差 | 任意两个永续场所的资金费年化差，扣双边成本后仍为正 | ✓ 两条腿各有已配置环境时可对冲 |
| 期现基差 | 币安现货 + 任一永续 | ✓ 需币安现货环境 |
| CEX-DEX 价差 | 中心化与链上池的净价差 | ✗ 只观察：链上腿不做应用内签名，且不是原子套利 |
| 稳定币脱锚 | 稳定币价格偏离锚定 | ✗ 只观察 |

**默认关闭**。关闭且没有历史结果时只展示说明。

### 6.2 成本模型与结论档位

`ArbitrageCostModel` 统一计算保本天数与扣费后净 bps，**估算项标「粗估」**，不用「收益」「稳赚」措辞。
结论档位（值得做 / 可观察 / 不建议）直接标在机会行上，依据在同行的折叠区里——它本来就和雷达共用同一份扫描结果，
独立成页只是多一个入口（原先的「套利分析」页已并入此处）。

几条与「这个数字能不能拿来做决定」有关的口径（公式与理由见 [`backtest-metrics.md`](backtest-metrics.md) §7.5，本文不重复）：

- **bps 的分母是产生收益那条腿的名义本金**，期现与跨所的名义本金占投入本金的比例不同；机会行另给「按投入本金约 $X 计：30 天净盈亏、年化」，
  列表先按结论档位、再按这个**投入本金回报**排序，不按单腿名义的净值排。
- **跨所结构计入入场价差**：做空侧标记价低于做多侧时，建仓就有账面亏损，按一次性成本计入扣费后年化；价差有利时只写事实、不计入收益。
- **跨所持续性按净利差判断**（收取侧近 7 天累计 − 支付侧累计），两侧历史缺一不可；期现只看收取侧。
- **CEX-DEX 的提币费只在「CEX 买入、提币上链」方向计入**；反向（DEX 买入、充值到 CEX）不收提币费，但充值转账的 gas 不在估算内，风险里写明。

### 6.3 雷达机会战绩

满足告警条件的**资金费类**机会记入 `radar_opportunities`，7 天后用已结算资金费核对预期。
统计口径（毛收益为正率、覆盖成本率、兑现率中位数、样本下限）见 [`backtest-metrics.md`](backtest-metrics.md) §七，**本文不重复**。

页面分「已评估 / 待评估」两张卡：已评估按窗口结束新到旧，待评估最先到期在前并带到期进度条。
**不使用「命中」一词**（与信号战绩的净收益口径不可比）。读取失败走失败浮层（不是空态）；单条评估失败只给 Warning 条。

### 6.4 估算与告警

三段：机会 / 战绩 / 估算与告警。该段**即时保存、没有保存按钮**：费率估算与告警两张卡常开，
计划本金与永续杠杆是低频假设，折叠在费率卡的「高级假设」里（实际对冲下单的杠杆取风控配置，不取这里）；
候选池上限是纯性能旋钮，不提供设置，扫描固定取 `ArbitrageUniverseBuilder.DefaultMaxCandidates`（60）。
每组的说明写在 `caption` 里，字段级提示用 `ToolTip`。设置改动只影响本页的估算与告警，**不会下单**，下一次扫描生效。

---

## 七、对冲闭环

### 7.1 定位

**对冲组是「用户确认的一键操作 + 一组持仓」，不是规则引擎驱动的策略**。规则引擎自动开两条腿会把「单腿暴露」这个最大风险交给没人盯着的循环。

### 7.2 模型

```csharp
public enum HedgeKind { FundingSpread, SpotPerpCarry }

public enum HedgeState { OpeningFirstLeg, OpeningSecondLeg, Open, Closing, Closed, RollingBack, Failed, Orphaned }
```

- **组不带环境，腿带环境**：一个组的两条腿落在两个 `TradingEnvironment`。既有交易表按单一 `environment` 列分区，组表单独建（`hedge_groups` / `hedge_legs`）。
- **没有持久化的 `Preflight` 状态**：预检在落库之前整段完成，未通过或用户取消就**没有组、没有订单、没有记录**；
  第一笔订单发出之前才以 `OpeningFirstLeg` 落库，所以崩溃只会留下「已确认、已落库」的组。
- **组状态由各腿状态收敛得出**（`ConvergeAsync`）：全部持有 → 持有中；只剩部分腿、或没有持有但还有「订单状态未知」的腿 → 孤腿；
  没有任何持有且两腿都成交过 → 结算；开仓没完成且已无敞口 → 开仓失败。
- **字段**：组带 `BaseAsset`、`NotionalUsd`（每条腿的目标名义）、`StateNote`（最近一次失败 / 回滚 / 孤腿的原因，界面与告警直接展示）、
  `RadarRecordKey` 与 `RadarNetAnnualizedPercent`（确认时雷达行的净年化，复盘并排对照用）、`NetPnlUsd`、`NetAnnualizedPercent`；
  腿带 `TargetQuantity`、`FilledQuantity`、`AveragePrice`、`ClosePrice`、`Fee`、`RealizedPnl`、`FundingCollectedUsd`、`FundingSettledThrough`、`Status`。
- **资金费只存聚合**：`FundingCollectedUsd` 是该腿累计净额（收为正、付为负），`FundingSettledThrough` 是已计入的最后一个结算时间（拉取水位）。
  逐笔流水是交易所事实，不落库。
- **订单标识**：腿的订单经各环境的 `TradeExecutor` 发出，`strategy_id = hedge:{组 ID}`（`HedgeOrderTag`），
  **没有给 `trade_records` 加 `hedge_group_id` 列**。

### 7.3 预检（只读、不下单）

`HedgeGroupService.Preflight.cs`，**先便宜后昂贵**，任何一步失败都返回原因、没有订单也不落库：

1. 停机（`TradingHaltState`）→ 拒绝。
2. 两条腿**不得落在同一个环境**（同一合约的多空会净额抵消）；**必须同为实盘或同为测试环境**（测试环境的仓位不对冲实盘风险）。
3. 两个环境都已配置，且各自的运行时提供 `IInstrumentRules`。
4. **实时重估**：只保留两条腿所在场所，用 `CryptoDerivativesAggregator` 现取行情，重跑雷达同一套 `FundingCandidateFinder` 与 `ArbitrageCostModel`；
   组合已不成立（资金费方向变了、场所没有该合约、取不到行情）或扣费后年化不为正都拒绝。参考价取各腿标记价，期现的现货价取币安 24h 行情。
   **跨所组合的重估同样计入入场价差**（用此刻两腿的标记价），不利的价差已扣在扣费后年化里，确认框里把价差数字写明——有利的价差只列事实，不计入收益。
5. **数量对齐**（`HedgeQuantityAligner`，纯计算）：两条腿的数量**完全相同**，取各场所下单步长的**最小公倍数**的整数倍，**向下取整**——
   宁可少开，不超出用户确认的名义本金；同时满足各场所最小下单量与最小名义，任一条规则拦住就拒绝并写明是哪个场所的哪条规则。
   **目标数量按两条腿参考价的均值折算；最小名义逐腿用该腿自己的参考价检查**（两所标记价不同，用同一个价格会把差一点点的一腿判错）。
   数量一律以基础币计，场所自己的「张」「合约面值」在各自客户端内折算。
6. **逐腿**：合约腿所在环境的该合约**必须当前空仓**（单向持仓下，反向会被执行器当成「平仓」悄悄减掉原有仓位，同向则合并后无法独立管理）；
   **该合约（现货为该交易对）不得有未成交订单**——挂着的限价单日后成交会混进对冲腿（合约），或锁住现货余额让平仓卖不出完整数量，
   而仓位检查看不到它；
   场所没有 `IFundingIncomeSource` 时给出提示；`RiskManager.ValidateHedgeLegAsync`（对冲名义上限、保证金、回撤与日亏损熔断）；
   标的存在触发中的紧急告警时在确认框提示。
7. **腿序**：先开持仓量较小的一腿（失败多发生在零敞口阶段）；期现套利的现货腿没有持仓量，**永续腿先开**；持仓量缺失时空头腿先开。
8. **批准**：独立的 `HedgeConfirmationService` + `HedgeApprovalWindow`（不复用 `TradeConfirmationService`，批准内容与对话框都不同）。
   展示两条腿、**雷达扫描时的净年化与实时重估的净年化并排**、最坏单腿损失估计与提示事项；窗口置顶，
   **60 秒无操作、Esc、关闭、拿不到窗口一律视为拒绝**并弹通知，同一时刻最多一个批准框（开仓串行）。

### 7.4 开仓与回滚

`HedgeGroupService.Execution.cs`：

- **订单类型是市价单**：开仓、回滚、削减、平仓都经 `TradeExecutor.ExecuteOrderAsync` 发市价单（平仓与回滚带 `requireClose`，即 reduceOnly 语义），
  **没有「最大滑点保护」**。确认框里的「最坏单腿损失」给出手续费 + 滑点估计并注明极端行情可能更大。
- 第一腿被拒 → `Failed`，无敞口；第一腿订单状态未知 → 直接 `Orphaned`，**不重试**（请求可能已落地）。
- **第一腿部分成交**：第二腿按第一腿实际到手的数量重新对齐（`AlignDown`）；不足最小下单量则回滚第一腿。
  **第二腿部分成交**：开成后把第一腿多出的部分用 reduceOnly 平掉（`TrimExcessAsync`），失败只在状态说明里提醒两腿数量不一致，不改变组状态。
  削减量按下单步长向下取整，**不足最小下单量的差额不削减也不告警**（交易所下不了这么小的单，只会白白被拒、还在备注里误报失败）。
  现货买入的手续费常以基础币扣除，实际到手数量已扣掉它，否则平仓会卖出比持有更多的币——这个差额正是上面那种零头。
- **回滚**：第二腿被拒（`RollingBack`）→ 以 reduceOnly 市价平掉第一腿，用 Polly 管线（不手写循环）：只重试暂时性失败，
  **共尝试 3 次**（首次 + 2 次重试，间隔 2 秒）；被风控 / 用户 / 交易所明确拒绝与订单状态未知都不重试。
  平成功 → `Failed`，只亏手续费与滑点；平不掉 → `Orphaned`。第二腿订单状态未知 → 直接 `Orphaned`。
- 对冲腿的开仓单转给 `ValidateHedgeLegAsync`：停机 / API 健康 / 最小金额 / 保证金 / 熔断照常检查，
  **单笔、总仓位、名义敞口与单笔资金费护栏不适用**；告警联动门的「逐单强制人工确认」对对冲腿豁免（整组已在批准框里批准）。
  回滚、削减与平仓单是退出单，**同样不会被逐单确认挡住**（见 5.2）；第二腿的风控取不到账户信息时按拒绝处理，走回滚而不是抛出。
- **孤腿告警**：`Critical` + `RequireConfirmation`，作用域是**仍有敞口那条腿所在的环境**；组结束后释放告警与联动门。
  告警上报失败只记日志——状态已先落库，不能因为通知发不出去让状态机半途中断。
- **持久化顺序**：腿先于组落库（腿是事实，组状态是对它们的归纳）。开仓与平仓各有一把串行闸门（`_openGate`、`_closeGate`），
  两次点击或两个机会同时开仓不会读到同一份容量快照；开仓在等待人工批准期间持有开仓闸，平仓与孤腿处理用另一把。

### 7.5 对冲腿独占（H9）

`RiskManager.ValidateOrderAsync` 在对冲腿闸门之后增一道检查——本环境同一合约上有未平的对冲腿时，**非对冲订单一律风控拒单**
（含手动单与策略出场），理由写明是哪一组、什么状态，并指引到「对冲组」里平仓。

原因：单向持仓下，反向单会被 `TradeExecutor` 当成 reduce-only 平仓、悄悄减掉对冲腿；同向单会与对冲腿合并，
之后对冲平仓会留下残仓；现货的卖出同样会卖掉对冲腿的币。

放行的有：对冲自己的订单（带 `hedge:` 标识，含平仓与回滚）、「全部平仓」（专用通道，不经风控）、别的合约、别的环境；
组平掉后合约立即放开。**代价**：对冲存续期间该合约上策略自己的出场（含止损）也会被拒。
合约环境里组预检要求开仓前该合约没有持仓，所以通常没有策略仓位可出；现货环境若有存量持仓，要等对冲组平仓后才能卖。
条件单（策略出场用的 reduceOnly 止损 / 止盈、现货 OCO）不经 `ValidateOrderAsync`，但挂单前走 `ValidateConditionOrderAsync`，
同样受停机与本条独占约束；**已经挂在交易所上的条件单不受影响**（挂出后由交易所按触发价执行）。

### 7.6 持有监控与资金费记账

`HedgeMonitor` 与 `MarketMonitor` 同级、互不依赖（对冲组不要求任何环境有运行中的策略），启动后 30 秒起每 1 分钟一轮。
DI 单例是惰性创建的，必须在应用启动时显式解析一次才会开始（`App.axaml.cs`）。每轮：

1. `RecoverInterruptedAsync`：收敛进程中断留下的中间态。
2. 对每个 `Open` / `Orphaned` 的组 `MaintainAsync`（逐组隔离，与平仓共用平仓闸，拿不到闸就跳过这一轮、沿用上一轮读数）：
   读各条「记为持有」的腿在交易所的实际状态——合约腿看**同向持仓**，现货腿看基础币余额是否不少于腿的成交量
   （**余额按币种合计，同币种的其他持仓会掩盖卖出，这是现货腿存在性判断的固有限制**）；**读取失败向上抛出，绝不当作「腿已不在」**。
   腿已不在交易所（被强平、手动平仓，或紧急停止 / 全部平仓已把它平掉）→ 记为已平仓，平仓价按行情价估算并在状态说明里注明净盈亏仅供参考，
   做最后一次资金费核对，再按各腿状态收敛：另一条腿还在 → `Orphaned` + Critical。
3. 资金费记账（见下）。
4. **净敞口**（两腿持仓量之差折成的名义）、**逐腿浮动盈亏**、**距强平价最近的距离**、**当前资金费毛年化**组成内存里的快照
   （`HedgeGroupSnapshot`，不落库，界面据 `SnapshotsChanged` 原地刷新）。
5. **建议退出**：每 10 分钟比较一次当前资金费毛年化与 0——**转负（或利差消失）才提示**，告警级别 Warning，
   **只提示、不动仓位**；回到正值后解除合并状态，条件再出现时可立即重新告警。取不到行情时既不告警也不解除。
6. **强平距离**不另起告警：各环境已有 `LiquidationRiskEvaluator`，对冲腿本来就在它的评估范围内；`HedgeMonitor` 只在「该环境的监控器没在运行」时代为触发，
   并在对冲腿消失后再评估一次，让评估器解除它登记过的联动门。
7. **净敞口失衡告警**：净敞口超过**单腿名义本金的 10%**（`ImbalanceThresholdPercent` 常量）发一条 Warning「对冲净敞口失衡」，
   每组每次失衡只发一条（回落到阈值内才解除并允许再次告警），**只提醒、不自动动作**；只对 `Open` 的组评估。
   两腿数量由开仓时的步长对齐保证相等，正常运行净敞口恒为 0；一条腿被手工减仓或被部分强平后才会出现差额。

**资金费记账**：由能力接口 `IFundingIncomeSource.GetFundingIncomeAsync(合约, 起点)` 提供——币安合约：账户收益流水里的资金费；
OKX：账单流水（近 6 天走 `bills`、更早走 `bills-archive`）；Hyperliquid：`userFunding`。水位语义：起点含水位本身、
只取**严格晚于水位**的流水，在同一个仓储写里累加净额并推进水位（`AddFundingAsync`），重复拉取不会重复计入；
逐腿隔离（一个场所查不到不能让另一个场所也停下），查不到时水位不动；腿平掉后再做最后一次核对，失败只在状态说明里提示
「净盈亏可能漏记最近一期」，不回滚、不挡结算。没有这项能力的场所这条腿的资金费不进净盈亏，预检在确认框里提示。

**为什么不等到复盘时再算**：交易所的资金费流水只保留有限的历史窗口，持有时间长的组会有一部分流水过期后取不回来，
所以累计值必须在拉取当下累加落库。

### 7.7 平仓与结算

- **退出只有两种入口**：① **手动**：对冲组行上的「平仓」（孤腿是「平掉剩余腿」，确认框标题为「平掉孤腿」），先弹危险确认框，
  确认后 `CloseAsync(组 ID, "用户手动平仓")`；② **紧急处理**：紧急停止与「全部平仓」遍历全部已配置环境，对冲腿是这些环境里的持仓，
  所以会被一并平掉——对冲服务**没有单独的组级紧急路径**，`HedgeMonitor` 下一轮发现腿已不在交易所，按「交易所侧已平仓」记为已平仓并收敛。
- **规则建议只有一条**：资金费翻转（当前毛年化 ≤ 0）。「利差收敛到退出阈值以下」「费率翻转持续 N 个结算周期」「超过最长持有天数」**都没有实现**；
  「净敞口失衡超限」做成了独立的 Warning 告警（见 7.6 第 7 条），不并入退出建议。
- **平仓**：两条腿并发发 reduceOnly **市价单**，各自带 Polly 重试，互不拖累——一条平不掉不能让另一条也不平。
  被拒时先核对这条腿是否还在交易所：已被强平或手动平掉的腿无需也无法再平，按参考价估算并在状态说明里注明。
  全部平掉 → 结算；只平掉一条 → `Orphaned` + Critical；已知持仓的腿都平掉但还有订单状态未知的腿 → 同样 `Orphaned`，需人工核对。
- **部分平仓**：一笔平仓单只成交一部分时，这条腿**保持持有、持仓量扣减为剩余**，已实现盈亏与手续费累加（后一笔不覆盖前一笔），
  再点一次平仓只平剩下的数量。两条腿都还留着 → 回到 `Open`；只剩一条 → `Orphaned`。
  **现货零头**：现货买入的手续费以基础币扣除，持仓不是下单步长的整数倍，交易所只能按步长卖出；卖出后剩余不足一个下单步长的零头
  （`IInstrumentRules.QuantityStep`）视为已平完，腿记为 `Closed`，并在状态说明里写明「账户里留下 X 个币，请自行处理」。合约腿数量恒为步长的整数倍，没有零头概念。
- **参考价**：风控估值与「腿已消失」时的估算平仓价取币安现货最新价；只在 OKX / Hyperliquid 上市的币币安现货没有交易对
  （`BinanceInvalidSymbolException`，不是故障），改取各腿开仓均价——不能让平仓或对账在拿参考价这一步崩掉。
- **结算**：净盈亏 = Σ 两腿（已实现盈亏 − 手续费 + 资金费净额）；净年化 = 净盈亏 ÷ 成交腿中较大的名义本金，按持有天数年化，
  **持有不足 1 小时留空**（年化没有意义）。结算后释放该组登记的告警与联动门，并发一条 Info「对冲已平仓」。
- **孤腿的两个出口**：`Orphaned → Closing`（用户点「平掉剩余腿」）；或 `Orphaned → Closed / Failed`
  （用户已在交易所处理完、点「已手动处理」，`ResolveOrphanAsync` 核对交易所已无持仓后收尾，订单状态未知的腿记为没有成交）。

### 7.8 复盘

复盘放在**「对冲组」分段自己的「已结束」列表**里（已平仓与开仓失败的组，最近 30 个，最近在前），
每张卡片显示持有天数、净盈亏、净年化，并把组上的 `RadarRecordKey` 与确认时的雷达净年化并排成「雷达预期 vs 本组实际」；
开仓失败的卡片显示状态说明里的原因与损失。

**「成交记录」分段不按组汇总**：它仍按成交逐笔列出（对冲腿的订单带 `hedge:` 标识、与别的订单混在一起）。
对冲腿的订单明细仍以各环境的 `trade_records` 为准，资金费逐笔明细不落库。
`StrategyPerformanceService` 不改：对冲组的盈亏单独统计，不混入单腿策略的胜率与盈亏比（单条腿的盈亏没有独立意义）。

### 7.9 可执行范围

| 雷达机会类型 | 是否可执行 | 条件 |
|---|---|---|
| 跨所费率差（任意两个永续场所） | ✓ | 两条腿所在场所各有同为实盘或同为测试的已配置环境；合约是常规命名 |
| 期现基差（币安现货 + 任一永续） | ✓ | 同上，且币安现货环境已配置 |
| 千倍合约（币安 `1000PEPEUSDT` 对 Hyperliquid `kPEPE`） | ✗ 仅观察 | 各场所合约单位不同，应用不做单位换算；BTC、ETH 不受影响 |
| CEX-DEX 价差 | ✗ 仅观察 | 链上腿不做应用内签名，且不是原子套利 |
| 一条腿实盘、另一条测试环境 | ✗ 拒绝 | 测试环境的仓位不对冲实盘风险 |

雷达行按 `HedgePlanner.Assess` 判定可执行性：有同为实盘的已配置环境 → 「对冲」按钮；有同为测试环境的 → 「测试环境对冲」按钮
（两者都有则两个按钮，**环境在行内选，不在确认框里改**）；一个都没有 → 「仅观察」并写明原因。
理论最优对不可执行时，扫描器按已配置场所过滤（`IHedgeScopeProvider` 提供的 `HedgeScope`）再取一次最优对，
作为紧跟其后的「可执行替代」行——它**不产生新的告警与雷达战绩记录**，复盘时显示「没有雷达预期」。
`HedgeScope` 的实盘 / 测试环境判据是「**是否存在已配置的实盘合约环境**」：有就按实盘算；没有（只配了测试环境，或只多配了一个实盘现货）才按测试环境算。
不能用「全部环境都是测试」判断——只多配一个实盘现货就会让合约范围落空。

新增场所不改这套规则：场所在 `DerivativesVenues.Of` 登记并有已配置的环境，就自动进入可执行范围。

---

## 八、交易台页面骨架

交易台是唯一有仪表盘性质的模块。**逐页视觉细节不在此文**（见 [`design.md`](design.md) 与
[`src/MarketAssistant.App/AGENTS.md`](../src/MarketAssistant.App/AGENTS.md)）；这里只写结构性约束。

### 8.1 页签栏

三个页签：**资产总览 · 套利雷达 · 策略运行**，固定不过滤。交易台仅在虚拟币市场可达——A 股没有交易能力也没有资产数据来源，侧栏不显示该入口；停留在交易台时切换市场自动回退首页。

页签栏**固定在顶部**，右侧是「监控地址」「交易所接入」入口与**默认环境**标签（实盘 `danger`、测试网 `warning`）。
其下是所有页签共用的**孤腿横幅**（有孤腿才占位）。外边距（`PagePadding`）只由 `TradingDeskPageView` 提供，页签内不再自带。

### 8.2 交易所接入（二级页面）

交易场所、模式与 API 密钥**不属于任何页签**，是页签栏右侧入口打开的二级页面（路由 `ExchangeConnection`）。

理由：它们不属于任何一个页签——每个配了密钥的环境各自并行运行，这里只选「默认环境」；埋进「策略运行」页末的折叠卡会让
"环境是什么、去哪改"这两个问题分处两屏。A 股下页签栏整条隐藏，也就没有这个入口。

监控地址同构：添加与删除在页签栏右侧「监控地址」入口打开的二级页面（路由 `WatchAddresses`），资产总览只展示来源状态；
A 股下改由资产总览页首进入。从任一二级页面返回时，交易台只刷新已有的资产总览，不覆盖已切换的页签与分段。

### 8.3 策略运行页

**没有整页 `ScrollViewer`**：环境筛选条与固定状态条、分段条都固定，五个分段各自滚动。

```
┌──────────────────────────────────────────────────────────────────────────────┐
│ 页签栏 + 右侧交易所接入、默认环境标签                             [固定]      │
├──────────────────────────────────────────────────────────────────────────────┤
│ 横幅：孤腿（有孤腿才占位，所有页签共用，「去处理」切到对冲组分段）  [固定]    │
│ 环境筛选条：[Binance 实盘合约 · 默认] [OKX 模拟合约] …  |  资金性质标签 [固定]│
│ 横幅：加载失败 / 紧急停止 / 数据陈旧（有事才占位，跟随所选环境）    [固定]      │
│ 状态条：资金 / 风控占用 / 次数与敞口  |  运行状态 + 紧急停止 + 全部平仓 [固定] │
├──────────────────────────────────────────────────────────────────────────────┤
│ 分段条：[策略] [持仓与挂单] [成交记录] [对冲组] [风控]  余额详情 刷新          │
├──────────────────────────────────────────────────────────────────────────────┤
│ 分段内容（五选一）                                                [各自滚动] │
│   策略        策略列表（卡头标触发价口径）+ AI 影子战绩（折叠）+ 新建策略      │
│   持仓与挂单  合约强平风险（有风险才显）+ 当前持仓  |  未完成订单              │
│   成交记录    筛选 + 绩效摘要 / 订单记录表（DataGrid，自己滚动）/ 脚注         │
│   对冲组      持有中的组（含孤腿）/ 已结束 · 复盘；跨两个环境，不随筛选条变    │
│   风控        所选环境标签 + 五组常开卡片（含实盘准入）/ 保存栏钉底            │
└──────────────────────────────────────────────────────────────────────────────┘
```

**结构性约束**：

- **顺序即优先级**：状态（现在怎么样，固定）→ 策略（在跑什么）→ 持仓与挂单（承担什么风险）→ 成交记录（结果如何）
  → 对冲组（跨两个环境的对冲仓位与复盘）→ 风控（限额怎么设）。后五者是同一页的五个分段，互不挤占。
- **状态条固定在分段之上**：运行状态（只读标签，启停在策略分段里按条进行，见 4.3）、紧急停止、全部平仓与总资产 / 今日盈亏 / 风控限额占用在每个分段里都一眼可达——
  紧急动作不能随内容滚出视口。三条横幅有事才占位，同样固定在条上方。
- **状态条与分段视图一般都不自带 `ScrollViewer`**：滚动责任在交易台的分段容器——策略、持仓与挂单、对冲组各包一层，
  成交记录由表格自己滚动；**风控分段是例外**（保存栏要钉在分段底部，表单自己滚动）。
- **环境筛选条**：每个配了密钥的环境各有自己的策略、持仓、成交与风控，彼此并行、互不影响，所以页内没有「当前环境」这个全局状态，
  只有「所选环境」。默认环境排第一（胶囊文字带「· 默认」）并默认选中；再次点击已选中的胶囊等同刷新；
  每次进入会按已配置的环境对齐一次胶囊。**某个环境的分组第一次被选中时才创建它的 ViewModel**，其余环境不产生任何加载。
- **孤腿横幅在页签栏之下、所有页签共用**：对冲组跨两个环境，不属于筛选条选中的任何环境，也不属于任何一个页签；
  孤腿又带着真实敞口，不能要求用户先点进策略运行页签才看得见。
- **对冲组分段**始终列出全部环境的对冲组，不随筛选条切换；整个交易台只有一个 `HedgeGroupsViewModel`。
  操作只有「平仓」与孤腿专用的「已手动处理」；**没有「新建对冲组」按钮**——开仓入口只在雷达的资金费类机会行上。
- **策略列表标明触发价口径**：卡头 `caption`「触发条件按成交价 / 买卖盘中间价判断」（`PriceKindHint`，取自所选环境的价格源口径）。
- **重启恢复提示条**：列表顶部的警告条，只在「有标记为运行中的策略、但本环境引擎没在运行」时出现（`PendingResumeCount`，
  应用重启后的常态），带「恢复运行」「全部暂停」两个按钮，规则见 4.3。每条策略的启动 / 暂停就是它自己的运行开关，页内没有总开关。
- **风控是独立分段**，与策略分段共用同一个 `StrategyConfigViewModel`，只是另一个视图。五组常开卡片：仓位与下单 / 亏损与频率熔断 /
  执行质量 / 合约专用（标题旁注"现货模式下不生效"）/ 实盘准入；卡片内的字段按宽度自动换列（窄窗两列、宽窗三列，表单不限宽）。**保存栏钉在分段底部**；
  表单与保存栏**只在加载成功后显示**——加载中与失败时限额未知，保存会把默认值覆盖掉用户原有的限额。
- **成交记录是虚拟化 `DataGrid`**：表格自己滚动、不套 `ScrollViewer`。七列：时间 / 交易对 / 方向·类型 / 状态 / 成交·请求 /
  已实现盈亏 / 手续费·滑点。**已实现盈亏排在手续费之前**（窄窗出现横向滚动条时被挤出屏外的应是次要的成本列）。
- **没有值的字段按「有没有」隐藏**：市价单没有委托价、未成交没有均价、现货没有强平价——不显示 `0.00`。

---

## 九、场所语义差异速查

| 维度 | 币安 | OKX | Hyperliquid |
|---|---|---|---|
| 只做什么 | 现货 + 合约，四种模式 | 仅合约（无现货 OCO，所以不做现货） | 仅永续（主网 / 测试网） |
| 客户端订单 ID | `clientOrderId` ≤ 36 | `clOrdId` ≤ 32，字符集受限 | 16 字节，放不下 `MC` + 策略 ID 方案，改用 cloid 映射表 |
| 条件单 | `STOP_MARKET` / `TAKE_PROFIT_MARKET` 自带 `stopPrice` | 独立 `order-algo` 接口族（`slTriggerPx` / `tpTriggerPx`，触发价与委托价分离） | 触发单语义待实测 |
| 数量单位 | 币 | **张**（一张 = `ctVal × ctMult` 个币），适配器边界折算 | 币，但有 1000X ↔ kX 命名差异 |
| 强平价 | `liquidationPrice` | `liqPx`，净持仓下**可能为空** | 可能缺失 |
| 追踪止损 | 支持 | **不支持**（`move_stop` 语义不同），能力闸门返回 `false` | 有闸门 |
| 错误表达 | HTTP 4xx + `code` 负值 | **HTTP 200 + `code` 非 "0"**，写请求还要看 `data[0].sCode` | 待实测 |
| 模拟盘 | `demo-api` / `demo-fapi` 独立域名 | **同一域名 + `x-simulated-trading: 1` 请求头**（漏掉就是真钱下单） | 独立测试网主机 |
| 时间戳 | — | 与服务器差 > 30 秒报 `50102`，每 30 分钟校准 | — |
| 价格口径 | 成交价 `Last` | 成交价 `Last` | **买卖盘中间价 `Mid`** |
| 资金费流水 | 收益流水 | 账单流水（`bills` / `bills-archive`，要翻页） | `userFunding`（含账户全部币种，单页 ≤ 500 条，适配器翻页取完并按结算时间去重） |
| 成交明细与订单状态 | 下单回执不含手续费资产，成交后要补查 | 下单响应只有 `ordId`，状态与成交量要回查 | `userFills` 可能略滞后：缺明细时均价取下单回执的成交均价，手续费未知记 0 |

---

## 十、未验证项与已知局限

### 10.1 未经真实环境验证（当前唯一阻塞「已验证」的项）

> **2026-12-13 验收状态更新：** 本次开发环境未配置任何 OKX Demo、Hyperliquid Testnet 或 Binance Demo/Testnet
> 凭证，因此没有执行真实签名请求，也没有产生“验收通过”结论。OKX / Hyperliquid 可直接运行下文所列既有冒烟；
> Binance 的最小 Spot Demo / Futures Testnet 冒烟入口见 `BinanceDemoLiveSmokeTest`，实际覆盖以该测试的注释和断言为准。
> 无凭证运行该测试的两个数据行均为跳过（0 通过、0 失败、2 跳过），未发起签名或下单请求。
> 同日对 `https://demo-api.binance.com/api/v3/time` 与 `https://demo-fapi.binance.com/fapi/v1/time`
> 的只读公共接口检查均返回 HTTP 451；当前网络/地区存在额外访问阻塞，即使补齐凭证也需先由使用者在合规可访问的网络环境复测。
> 截至本次检查，**仍没有任何一条交易路径通过真实交易所环境验收**。币安、OKX、Hyperliquid 的相关流程主要由假服务器 / 假场所测试覆盖。
> 实机验证至少需要：OKX 模拟盘 Key、币安现货 Demo 与合约测试网独立 Key、Hyperliquid 命名 Agent 钱包。

| 场所 | 待实测 |
|---|---|
| 币安现货 Demo / 合约测试网 | 先运行 `BinanceDemoLiveSmokeTest` 的鉴权、余额、交易规则与最小订单生命周期；条件单、重启对账、资金费流水仍需单独实测。两套凭证必须分别申请和保存，不得复用 |
| OKX 模拟盘 | `OkxDemoLiveSmokeTest` 冒烟未执行；账单 `type=8` 的资金费符号与到账时点按文档推断，未与真实账单核对；以下几处按官方文档 / 第三方库行为推断，**没有模拟盘实测**：`reduceOnly` 发 JSON 布尔（文档类型是 Boolean，官方 SDK 发字符串，两者应都被接受）、逐仓资金费账单里 `balChg` 为 0 时回退读 `posBalChg`、post_only 被撤的 `cancelSource=31`、结果未知码只收录 `50004` / `50013` / `50026` |
| Hyperliquid 测试网 / 主网 | 止损 / 止盈触发单的价格语义与触发方向尤其待实测；`userFunding` 的 `usdc` 字段正负号语义未核对；`userFills` 相对订单状态的同步延迟没有实测（回执均价兜底按「可能滞后」设计）；Agent `validUntil` 的字段语义按 SDK 注释推断 |

**核对前这些场所的资金费数字只能当参考。** 组净盈亏含资金费的公式已实现，但与交易所账单一致**未核对**。

### 10.2 未实现的功能

| 项 | 现状 |
|---|---|
| 对冲自动退出（H8） | **未放行**：只出「建议退出」Warning 告警，平仓永远由用户确认 |
| 基差漂移提示 | 未实现（期现组的基差相对开仓时偏离阈值） |
| 资金费翻转「持续 N 个结算周期」 | 未实现，只判断当前毛年化是否 ≤ 0 |
| 「利差收敛到退出阈值以下」「超过最长持有天数」 | 未实现 |
| 主网额外保护 | 未做：保守风险档案、前 N 笔强制人工确认、`userRateLimit` 监控 |

### 10.3 已知局限（触发场景 / 后果）

- **两笔对冲都占币安腿**：同时开多笔且共用同一场所保证金时必然发生；后果是第二笔在组级预检因保证金不足被拒（安全失败）。不加分配逻辑。
- **千倍币**：币安 `1000PEPEUSDT` 对 Hyperliquid `kPEPE` 不做单位换算，对冲入口标「仅观察」；BTC、ETH 不受影响。
- **最优对容量不足**：不自动退到次优对，仍由结论档位标「不建议」。
- **候选池覆盖**：候选池由有批量持仓量表的场所求交，仅「币安 + 单个批量场所」共同上市的小币，需要进自选或主流币清单才会被扫描。
- **价格口径差异**：币安 / OKX 用成交价，Hyperliquid 用中间价，不强行对齐（界面标明）。
- **现货腿存在性判断**：余额按币种合计，同币种的其他持仓会掩盖卖出。
- **对冲腿独占的代价**：对冲存续期间，该合约上策略自己的出场（含止损）也会被拒。
- **positions 账本**：不能由 `trade_records` 精确重建；已平批次没有清理，体量随成交笔数线性增长。详见 [`local-storage.md`](local-storage.md) 第六节。

### 10.4 关键回归测试

| 测试 | 证明什么 |
|---|---|
| `TradingRuntimesTest` | 每环境一个运行时且互不共享、两个环境同时下单只到各自的交易所与账本、确认请求携带订单环境、无订阅者拒绝、联动门按环境、API 失败只熔断自己的环境、全局停机拒绝所有环境 |
| `TradingEnvironmentContractTest`、`HyperliquidAdapterGuardTest` | 环境键金标不变；适配器只调用登记过的 SDK 方法 |
| `ExchangeOrderTypeMappingTest` | 订单类型是显式映射，不靠字符串派生 |
| `ServiceRegistrationTest` | `DerivativesVenues.All` 与已注册来源一致；每个支持的环境都有自己的价格源 |
| `HedgeGroupServiceOpenTest` / `CloseTest` / `MaintenanceTest`、`HedgeMonitorTest`、`HedgeApprovalTest`、`HedgePlannerTest`、`HedgeQuantityAlignerTest`、`HedgeLegExclusivityTest` | 开仓 / 回滚 / 平仓 / 维护 / 监控 / 批准 fail-closed / 数量对齐 / 对冲腿独占；开启逐单确认时回滚与平仓不被挡、预检拒绝有未成交订单、部分平仓与现货零头、币安没有上市的币 |
| `ConditionOrderGateTest`、`RiskManagerHedgeTest`、`EmergencyStopContractTest` | 条件单 / OCO 受停机与对冲腿独占约束、退出单不触发逐单确认、对冲腿风控取不到账户信息时拒绝而不抛出、紧急停止可重复执行并撤销本应用挂单 |
| `OkxAdapterTest`、`OkxOrderSafetyTest`、`OkxClientTest` | OKX 下单安全：价格步长取整、开仓最小量与减仓豁免、结果未知码形状、post_only 撤销映射、只认 USDT 线性合约、`reduceOnly` 布尔 |
| `FundingIncomeSourceTest`、`HyperliquidOrderPlacementTest`、`HyperliquidCredentialStoreTest`、`HyperliquidClientTest` | 资金费流水统一形状；Hyperliquid 翻页取完与边界去重、科学计数法；成交明细滞后时的回执均价兜底；已到期的 Agent 拒绝保存 |
| `TradeExecutorResilienceTest` | 回查收敛、紧急平仓真实路径，以及成交后补查手续费失败仍按回执落账 |
| `OkxVenuePriceFeedTest`、`HyperliquidVenuePriceFeedTest` | 价格源的订阅、解析、心跳、重连与环境主机 |
| `HealthTrackingExchangeClientTest` | 包装层转发了能力属性，没有退回接口默认值 |
