# 链上资产身份与持仓总览（Phase 2 专项设计）

> **已实施，存档备查**
> 本文是当时的设计稿与决策记录，含已过时的状态描述（如「待确认」「未改代码」「功能开关」）。
> **当前实现以 [`architecture.md`](../architecture.md) 为准。**
> 本文只用于追溯「为什么这样设计」，不要据此改代码，也不再更新。

---

## 一、目标与不做

**目标**：没有币安账户、只有链上资产的用户，也能完整使用本应用的“看盘—提醒—总览”闭环。资产总览只读取**可核验的来源**（交易所账户、链上地址），不接受手工录入（2026-11-30 已移除）。

| 做 | 不做（v1 明确排除） |
|----|--------------------|
| 链上代币（`ChainToken`）的搜索、自选、K 线、行情、价格告警、资产页、**AI 分析（分析师适配 + 新增链上工具，第九节）** | 链上代币的 AI 选币 / 交易 / 策略 / 风控 / 持仓核算——一律**拒绝**，不做降级 |
| 持仓总览：交易所只读、监控地址两类来源，统一估值 | 链上代币的盘口、逐笔、指标类告警（K 线限流下不可行） |
| | DexScreener 八条主流链之外的长尾链；监控地址的“全量代币发现”（无可靠免费源，见 2.4） |
| | 后台风险体检（集中度、稳定币脱锚、危险授权、币安 API Key 提现权限）：实施后整体移除，当前实现不包含 |
| | M4b 的模拟盘账本与组合收益跟踪（依赖 M4a，本项不吸收） |
| | 手工录入的持仓（含 A 股持仓）与成本价 / 浮动盈亏：资产只来自交易所账户与链上地址（2026-11-30 已移除） |

**不触碰**：`TradeExecutor` / 风控 / 批准 / 紧急停止的实现、`MarketType` 与 Keyed Service 结构、`IExchangeClient` 契约、`TradingMode` 与凭证存储。唯一允许接近这些代码的改动是 `ToBinanceFormat` 的 fail-closed（见 3.2）——它让这些路径在遇到链上代币时**报错而不是静默拼出一个错误交易对**。

---

## 二、实测结论（2026-11-29）

实现以此为准，不凭文档想象。

### 2.1 DexScreener（无需 Key，文档限速 300 次/分）

| 接口 | 实测结论 |
|------|----------|
| `latest/dex/search?q=` | 返回最多 30 个交易对，跨链混排、**不按流动性排序**，含长尾链和同名山寨；`q` 可以是符号、名称或合约地址 |
| `tokens/v1/{chain}/{a,b,c}` | 每个代币返回**一个**交易对，但**不一定是流动性最大的**：USDC 返回了流动性 57 万美元的 USDC/USDT 池，而最大的 Curve 池有 1.34 亿美元。≤30 个地址；31 个**静默返回 `[]`**；未知链或未知代币也返回 `[]`（HTTP 200） |
| `token-pairs/v1/{chain}/{addr}` | 返回该代币的交易对（上限 30），**含该代币作为计价币的池**（PEPE：24 个作为 base、6 个作为 quote）。Curve 类池的 `pairAddress` 是 `池-代币-代币` 的复合串 |
| `latest/dex/pairs/{chain}/{pair,pair,…}` | 按交易对地址批量取最新价，返回 `pairs` 数组（两个地址的批量请求实测返回两条）；`priceUsd` 是 **base 代币**的美元价；Curve 复合地址可直接使用 |

结论：**价格必须来自显式选定的池，不能信 `tokens/v1` 的“主池”**；选池只认 `baseToken.address == 目标代币`（否则 `priceUsd` 是另一枚代币的价格）；空结果只能当“无数据”，不能当失败。

### 2.2 GeckoTerminal OHLCV（K 线，无需 Key）

- `…/networks/{network}/pools/{pool}/ohlcv/{day|hour|minute}?aggregate=&limit≤1000&currency=usd&token=`，请求头 `Accept: application/json;version=20230302`。
- 响应 `data.attributes.ohlcv_list = [[秒级时间戳,o,h,l,c,v],…]`，**最新在前**；数值可能是科学计数法（`3.36e-06`）；`currency=usd` 时成交量是美元。`token` 参数可传代币地址，保证价格是目标代币而不是池里另一侧。
- 支持周期：day×1、hour×{1,4,12}、minute×{1,5,15}。**没有周线、月线**。
- 网络名与 DexScreener 不同（`ethereum→eth`、`polygon→polygon_pos`、`avalanche→avax`，其余同名；已对照其网络列表核实）。池地址传 Curve 复合 `pairAddress` 的第一段即可（实测 USDC 的 Curve 池返回日 K）。
- **限速远低于文档标称的 30 次/分**：空闲后只能连发约 3–4 次，持续速率约 **7–8 次/分钟**（4 秒间隔 12 次成功 7 次；3 秒间隔成功 5 次；2 秒间隔成功 4 次）；超限返回 429，`Retry-After: 0` 无参考价值。相同 URL 经 CDN 缓存 60 秒。

### 2.3 汇率与价格源

- 汇率：`open.er-api.com/v6/latest/USD` 可用，按日更新。
- DefiLlama `coins.llama.fi/prices/current/{chain:address}` 可用（含 `confidence`、`decimals`），但**本设计不用于估值**，理由见 6.4。

### 2.4 监控地址的余额来源

| 链 | 来源 | 结论 |
|----|------|------|
| EVM 七链（ethereum / bsc / polygon / arbitrum / optimism / avalanche / base） | publicnode 的 JSON-RPC，`eth_getBalance` + `eth_call(balanceOf / decimals)` 的批量请求 | 七条链都实测可用，一次三合一批量请求约 300–500 ms；BSC 的 USDC 是 18 位小数，其余多为 6 位——**必须逐个读 `decimals()`**，不能假设 |
| EVM 代币发现 | Blockscout / Routescan | **没有单一可靠免费源**：Blockscout 以太坊主网实例两次超时或 500，BSC 与 Avalanche 无官方实例；Routescan 返回大量垃圾空投币（单个“价值”高达 29.67 万美元的假币） |
| Solana | 公共 RPC `getBalance`、`getTokenAccountsByOwner`（jsonParsed） | 可用，能发现全部 SPL 代币 |
| BTC | blockstream.info（另有 blockchain.info、blockcypher 可备用） | 可用；mempool.space 在开发机超时 |
| TRON | publicnode 的 TRON JSON-RPC（`https://tron-rpc.publicnode.com/jsonrpc`，EVM 兼容，路径必须带 `/jsonrpc`，根路径 POST 返回 405），复用 EVM 的批量 `eth_getBalance` + `eth_call` | 可用（2026-12-04 实测）：TRX 与 USDT 余额和 TronGrid 完全一致；6 路并行批量请求全部 200（1–2 秒）；未激活账户返回 0 而不是报错；USDT、USDC 合约的 symbol 与 6 位 decimals 已在该接口上核对。**对不存在的合约返回错误而不是 `0x`**（"Smart contract is not exist."），所以只查固定且确认存在的合约。不用 TronGrid：2026-11-23 起无 Key 按 Credits 限流（100/秒，一次账户查询 255），实测 4 路并行有 3 路 429，而监控地址读取并发是 4；要稳就得新写客户端和限流器 |

### 2.5 GoPlus（危险授权，已移除）

该能力已随风险体检移除，以下实测仅留作记录。

`GET api/v2/token_approval_security/{chainId}?addresses=<小写地址>`（实测 `api/v1/token_approval_security` 返回 404，只有 v2 可用）：代币级字段有 `approved_list / balance / is_open_source / malicious_address / malicious_behavior / token_address / token_symbol`；授权级字段有 `approved_amount`（`"Unlimited"` 或数值）、`approved_contract`、`approved_time` 与 `address_info`（含 `is_open_source / malicious_behavior / doubt_list / trust_list / is_contract`）。地址必须小写；限速较严，结果要缓存。活跃地址一次返回 29 个代币的授权。

---

## 三、资产身份 `CryptoAssetRef`

### 3.1 语法与不变量

| 种类 | 规范键 | 说明 |
|------|--------|------|
| `CexSpot` | `BTCUSDT` | 现状不变；任何旧写法经 `ToBinanceFormat` 归一 |
| `ChainToken` | `{chain}:{address}` | `chain` 取 `ChainRegistry.Normalize` 的规范名，限八条主流链；EVM 地址转**小写**（`0x`+40 位十六进制）；Solana mint **保持原大小写**（base58，32–44 位，大小写敏感） |

- 与 DefiLlama coins 键同形（方案约定）；GeckoTerminal 网络名在 `ChainRegistry` 旁加一张小映射表，不到处写 `switch`。
- `DisplayCode`：EVM 显示 `0x6982…1933`，Solana 显示 `EPjF…Dt1v`（前 4–6 位 + 后 4 位）。
- `FileSafeKey`：`{链}_{地址前 6 位}-{后 4 位}`（如 `ethereum_0x6982-1933`），不含冒号，供报告导出的建议文件名使用（冒号不能出现在 Windows 文件名里，第九节放行 AI 分析后这是真实调用方）。
- 位置：`src/MarketAssistant.DataProviders/Web3/CryptoAssetRef.cs`，与 `ChainRegistry` 同目录——`Core` 无法依赖 `ChainRegistry`，所以不放 `Core`。

### 3.2 解析入口与 fail-closed 兜底

- `CryptoAssetRef.Parse(string)` 是**唯一解析点**：含 `:` 走 ChainToken 规则并校验链名与地址格式，否则走 `ToBinanceFormat`；非法输入抛 `FriendlyException`。下游继续以规范键字符串流转（现有签名全是 `string code`），只在点名放行的入口处 `Parse` 与分叉。
- `CryptoAssetRef.IsChainToken(string)`：纯字符串判断（含 `:`），供过滤使用。
- **`CryptoSymbolConverter.ToBinanceFormat` 对含 `:` 的输入抛 `FriendlyException`**。今天这类输入会被静默拼成 `ETHEREUM:0X…USDT` 发给币安。有了这道兜底，凡是没点名放行的路径默认拒绝，不需要逐个改。

---

## 四、入口清单

`ToBinanceFormat` 共 **34 处调用点，分布在 20 个文件**：15 处属于放行入口（9 个文件），19 处属于拒绝路径（11 个文件）。再加上“遍历自选 / 规则集合的消费者”，才是完整的影响面。

### 4.1 放行入口（显式分叉，点名处理）

| # | 入口 | 现状 | ChainToken 处理 |
|---|------|------|-----------------|
| 1 | `FavoriteCodeNormalizer` | Crypto 一律大写并走 `ToBinanceFormat` | 走 `CryptoAssetRef.Parse(...).Key`，**不转大写** |
| 2 | `FavoriteService` | 初始化迁移**每次启动**执行 `UPPER(code)`、按大写去重并对加密行重新 `Normalize`；`IsFavorite/Remove` 的 SQL 为 `UPPER(code) = @code` | 迁移排除含 `:` 的行（否则 Solana mint 每次启动被改成大写而失效，EVM 行被拼上 `USDT`）；SQL 改为 `UPPER(code) = UPPER(@code)` |
| 3 | `CryptoAssetInfoService`（搜索 / 详情 / 批量，4 处） | 只认币安交易对 | 搜索：币安结果之后追加至多 8 条链上结果；详情与批量：含 `:` 的代码走 `ChainTokenMarketService`，按链分块，且**逐项隔离** |
| 4 | `CryptoKLineService` | `ToBinanceFormat` 后请求币安 | 分叉到 `ChainTokenMarketService.GetKLineAsync`；复用现有 `CalculatePriceChanges` |
| 5 | `CryptoMarketSnapshotService` | 币安 24h 统计 | 分叉；`MarketSnapshot` 末尾追加可选字段 `ExtraMetrics`（默认空，A 股与币安不受影响），资产页“行情数据”卡据此显示流动性 / 24h 成交额 / FDV / 池龄 / 主池 DEX |
| 6 | `CryptoRealtimeQuoteService` | 同步调用 `ToBinanceFormat`，混入链上代币会让资产页 `OnNavigatedTo` 同步抛错、导航失败 | 订阅列表按种类拆分：CEX 走 WebSocket，ChainToken 走服务内一个 15 秒轮询（有订阅者才跑，订阅清空即停），仍通过同一个 `PriceUpdated` 事件回推 |
| 7 | `PriceAlertService`（3 处）+ `AlertRuleSymbolResolver` | WebSocket 回调、订阅刷新、自选范围展开都把加密规则与自选当作币安交易对 | 见 5.6 |
| 8 | `AssetPageViewModel` 与展示层 | `CanTrade`、盘口、逐笔、代码显示都按币安假设 | 见 5.7 |
| 9 | `CryptoBasicTools`（分析师基础工具） | `GetAssetInfo` 走币安 24h 统计，`GetProjectInfo` 走 CoinGecko 符号映射 | 分叉到 DEX 主池与按合约查 CoinGecko（第九节） |
| 10 | `SignalFlattener`、`TrackRecordService` | 把报告的资产符号转成币安交易对 | 改用 `CryptoAssetRef.Parse(...).Key`，链上代币信号照常落库并评估（第九节） |

### 4.2 遍历型消费者（不调用转换器，但会把链上代码带进币安路径）

| 消费者 | 风险 | 处理 |
|--------|------|------|
| `AlertRuleSymbolResolver.ResolveWatchlistSymbolsAsync(Crypto)` | 它是套利雷达（`ArbitrageRadarScanner:55`）与“自选范围”告警规则共用的自选展开点；一旦自选里有链上代币，`ToBinanceFormat` 会在雷达**每次扫描**和**每个行情 tick**抛错 | **一处过滤**：返回的自选只含 CEX 代码。雷达与自选范围规则因此同时安全 |
| `FavoritesPageViewModel` 实时订阅 | 把全部自选代码交给 `IRealtimeQuoteService` | 由 #6 的服务内拆分解决，页面不改 |
| `DailyBriefingService.GetFavoritesWithLatestDataAsync` | 经 `IAssetInfoService` 批量取价 | 由 #3 的批量分叉解决；简报对链上代币只含价格与涨跌 |
| `PriceAlertService.RefreshCryptoSubscriptionSafeAsync` | 把全部加密规则的代码转成币安订阅 | 订阅前过滤 ChainToken 规则（见 5.6） |

### 4.3 拒绝路径（默认被兜底拦住，补测试）

交易 / 策略 / 风控 / 持仓：`TradeExecutor`、`TradingStrategyService`、`StrategyConfigViewModel`（2 处）、`CryptoTradingExecutionTools`、`CryptoPortfolioService`（3 处，输入是交易所余额的币种而非用户输入，不受影响）。
衍生品与交易所数据工具：`CryptoMetricsTools`（4 处，订单簿 / 逐笔 / 按交易所成交分布）、`CryptoSentimentTools`（3 处，资金费率 / 持仓量 / 多空比）、`CryptoDerivativesAggregator`。这些工具保持 fail-closed——对应的两位分析师在分析链上代币时**不运行**（第九节），工具永远不会被链上代码调用到。
套利雷达：`ArbitrageRadarScanner` 的转换输入来自 4.2 已过滤的自选，不会收到链上代码。
盘口与逐笔：`CryptoOrderBookService`、`CryptoTickTradeService`——资产页对 ChainToken 不请求这两项（见 5.7）。

测试断言的是**入口方法**报错（而不只是转换器报错），清单见第八节。

### 4.4 一并修正的展示问题

1. **`PriceFormatter`**：价格 <1 时一律 6 位小数，PEPE（0.000003413）显示成 `0.000003`，更小的代币显示成 `0.000000`；`AssetInfo.PriceValue` 又从这个字符串反解，排序与比较都会丢精度。改为价格 <0.001 时取 4 位有效数字，≥0.001 的输出不变。这会让币安上价格低于 0.001 的币种显示也变准确，属必要修正，由测试锁定。
2. **K 线图表精度**：`kline_chart.html` 的 `detectPricePrecision` 靠 JS 数值转字符串推断小数位，价格低于 1e-6 时字符串是科学计数法，会误判成 5 位。顺手把指数写法解析进去（几行）。
3. **代码显示**：`AssetCardView`、自选表“代码”列、首页搜索列表、告警页搜索列表这四处显示 `Code`；`AssetInfo`/`AssetItem`/`FavoriteAsset` 加计算属性 `DisplayCode`，这四处改绑，身份仍用 `Code`。AI 分析页头部、报告页与报告历史同理显示 `名称 · DisplayCode`。
4. `AlertEvent.NormalizeSymbol` 会转大写：Solana 地址大写后不可还原，EVM 键大写后 `0X` 前缀也无法再解析。改为**含 `:` 的规范键保持原样**（交易所代码照旧大写）；去重键、告警闸门与落库都走这同一个函数，所以链上代币告警的 `Symbol` 就是可回跳的规范键，告警历史的“AI 归因”入口保持可用。展示用 `SymbolText` 经 `DisplayCode` 缩写，标题使用展示名（`名称(0x6982…1933)`）。

---

## 五、DEX 全链路设计

### 5.1 数据源分工

搜索、选池、行情：DexScreener。K 线：GeckoTerminal。合约安全审计（链上分析师工具，已有）：GoPlus。不引入新的第三方库。

### 5.2 池固定（pin）

资产身份是**代币**（`chain:address`），行情与 K 线来自**一个选定的池**。

1. 选池：`token-pairs/v1/{chain}/{addr}` → 只保留 `baseToken.address == addr` 的交易对 → 取流动性最大者。搜索结果里已有同样的交易对时直接复用，不额外请求。Curve 复合 `pairAddress` 原样用于 DexScreener 批量取价，向 GeckoTerminal 请求 K 线时取第一段。
2. 缓存：选定的池放进 `IMemoryCache`，30 分钟；过期后重新选，流动性塌陷的池会被自然换掉。“查无可用池”（请求成功但没有 base 取向的交易对）同样缓存 30 分钟，垃圾币不会每次刷新都重新请求；网络失败不缓存。池只在内存里，不落库（落库就要加列）。
3. 全部是 `base` 取向的池都不存在（代币只作计价币出现）：该代币在 v1 不可用，提示“无可用交易对”。

### 5.3 `ChainTokenMarketService`

位置 `Applications/ChainTokens/`（单例，一个类，不拆接口）。`DataProviders` 侧新增 `GeckoTerminalClient`，并给 `DexScreenerClient` 补一个按交易对地址批量取价的方法（选池沿用已有的 `GetTokenPairsAsync`）。

| 方法 | 行为 |
|------|------|
| `SearchAsync(query)` | 符号 / 名称查询：只保留八条主流链、流动性 ≥ 2 万美元且 24h 成交额 ≥ 5000 美元的 base 取向交易对，按 `(chain, base 地址)` 分组取流动性最大者，按流动性降序，取前 8。**粘贴合约地址不过滤**——用户明确要这枚币，只显示流动性让他自己判断 |
| `GetQuotesAsync(keys)` | 先 `Resolve` 池，再按链用 `latest/dex/pairs` 分块（≤30）批量取价；结果缓存 10 秒，实时轮询与价格告警共用同一份，避免重复请求 |
| `GetKLineAsync(key, type, count)` | 见 5.4 |

### 5.4 K 线：限流、缓存、周期

- `GeckoTerminalClient` 使用命名 `HttpClient` + resilience pipeline，限流器用 .NET 内置 `TokenBucketRateLimiter`（容量 3、每 8 秒补 1 个、排队上限 2），挂在 `HttpRateLimiterStrategyOptions` 上，沿用 `ConfigureBinanceRateLimiter` 的做法，不手写限流框架。排队超限或 429 → `FriendlyException`（“链上 K 线接口限流，请稍后再试”）。
- 缓存：日线及以上 5 分钟，分钟线 60 秒（与对方 CDN 缓存一致）。资产页只在打开与切换周期时取一次，不轮询 K 线。
- 周期映射：`Daily → day×1`，`Minute5 → minute×5`，`Minute15 → minute×15`；`Weekly / Monthly` 由日线聚合（周一起算的自然周、自然月；开=首根、高=最大、低=最小、收=末根、量=求和），最多取 1000 根日线，约 142 周 / 33 个月。
- 整理：反转为时间升序；科学计数法按 `InvariantCulture` 解析为 `decimal`；`Amount` 与 `Volume` 都用美元成交额。
- 池不被 GeckoTerminal 收录（404）→ 返回空列表，图表显示“暂无 K 线”；限流与网络错误→抛错。“空”与“失败”必须可区分。

### 5.5 搜索与加自选

首页搜索在币安结果之后追加链上结果，名称形如 `PEPE · Ethereum`，代码显示 `DisplayCode`。`FavoriteAsset` 照常保存规范键。粘贴合约地址（`0x…` 或 base58）直接走链上搜索。

### 5.6 价格告警

- 价格类条件（涨破 / 跌破 / 涨幅超 / 跌幅超）放行；**指标类条件（量比、MACD、RSI、KDJ、布林、均线）对 ChainToken 在创建规则的入口（`PriceAlertService.AddRuleAsync`，唯一调用方是告警页）一次性拒绝**，抛 `FriendlyException`——它们需要 K 线，GeckoTerminal 的限速撑不住。
- `OnCryptoPriceUpdated` 与订阅刷新在进入币安路径前过滤 ChainToken 规则。订阅刷新里的转换一旦抛错，会让同一次订阅里所有交易所规则的实时推送一起失败，所以这里的过滤有专门的回归测试。
- 新增 `PollChainTokenPricesAsync`：30 秒 `PeriodicTimer`，沿用 `PollASharePricesAsync` 的写法，数据来自 `GetQuotesAsync`，进入既有规则评估与告警中心。**取价失败只丢弃本轮并记录，下个周期重试，不终止轮询**；没有链上规则时不请求。它与实时行情服务共用 10 秒报价缓存，不额外增加请求压力。
- 告警标题与内容里的价格对链上代币按量级取位（`PriceFormatter`），否则 0.000004 会被写成 `0.00`；交易所与 A 股的告警文本保持两位小数不变。
- 自选范围规则只展开 CEX 自选（`AlertRuleSymbolResolver` 已过滤），不对链上自选批量生成规则：链上代币要告警，须建单标的规则。

### 5.7 资产页

对 ChainToken：
- 显示：名称与链标识、价格、K 线、“行情数据”卡（5.3 的 `ExtraMetrics`）。
- 隐藏：盘口与逐笔区块（`SupportsOrderBook` 之外再加 ChainToken 判断）、**快捷交易**按钮。
- **AI 研判**按钮保留，走第九节的链上代币分析；其余按钮（加自选、设置告警）照常。

---

## 六、持仓核心

### 6.1 两类来源，一个读侧模型

只做**读侧**：持仓行 `PortfolioHolding`（来源、市场、资产键、名称、数量、美元价格、美元市值；没有价格时带未估值原因）与快照 `PortfolioSnapshot`（持仓列表、每个来源的状态、汇率、美元合计、折算成基准币种的总额）。它**不是**执行侧的 `PositionInfo`（后者带多空、标记价、紧急平仓语义，禁止复用到展示）。

与路线图对齐：行里带 `MarketType` 与资产键，不含任何币安字段；M4a-2 的模拟盘账本将来只需新增一种来源，M4b 的组合收益跟踪消费同一快照。**本项不吸收 M4b。**

| 来源 | 数据 | 说明 |
|------|------|------|
| 交易所只读 | 复用 `CryptoPortfolioService.GetAccountBalanceSummaryAsync(useCache: true)`，其 `AssetBalance.ValueUSDT` 已是估值 | 不改契约、不调用任何下单或持仓接口。**只在实盘模式（`LiveSpot` / `LiveFutures`）且凭证已配置时参与**；`FuturesTestnet` / `SpotDemo` 是虚拟资金，不计入净值，并在来源状态里写明原因。总览只统计**当前交易模式**对应的账户，要看另一个账户请切换模式——不并行读取两个账户 |
| 监控地址 | EVM 七链 + Solana + BTC + TRON，只读 | 见 6.3 |

没有第三类来源：不接受手工录入持仓（原设计里的“手工持仓”已于 2026-11-30 移除）。

### 6.2 存储

在统一的 `market.db` 里新增一张表（新存储类继承 `SqliteServiceBase`，沿用各服务自带 `CREATE TABLE IF NOT EXISTS` 的约定）：

- `watch_addresses(id, chain, address, label, created_at)`

既有表不改列。本地数据不加密：地址不是密钥。早期开发构建曾建过 `manual_holdings` 表，现已不再读写；该功能从未发布，开发机上残留的空表已手工删除（当前登记见 [`local-storage.md`](../local-storage.md)）。

### 6.3 监控地址

- 新增 `EvmRpcClient`、`SolanaRpcClient`、`BitcoinAddressClient`（DataProviders，各一个薄类）。EVM 七链统一用 publicnode，一次批量请求取原生币余额 + 代币 `balanceOf` + `decimals`。TRON（2026-12-04 增补）复用 `EvmRpcClient`：端点是 publicnode 的 EVM 兼容接口，请求里的地址用 `WalletAddress.RpcAddress`（0x 十六进制），原生币 TRX 按 6 位小数换算。
- **覆盖范围（待你确认 D2）**：EVM 为原生币 + USDT / USDC 等主流稳定币（每条链几个固定地址的小表）+ **你已加入自选的链上代币**；Solana 与 BTC 为全量；TRON 只读 TRX 与 USDT / USDC 的可用余额（不含质押中的 TRX）。EVM 上任意代币不做发现（见 2.4），页面上用一行提示说明“要在某地址下看到某代币，请先把它加入自选”。
- 地址校验只在录入时做一次：EVM（`0x`+40 位十六进制）、Solana（base58 32–44 位）、BTC（常见三种地址格式的正则）、TRON（34 位 Base58Check：`0x41` 前缀 + 双 SHA-256 校验位，保持大小写；别名 `trx`）。TRON 与 BTC 一样不进 `ChainRegistry`，只用于监控地址。
- 隐私提示：查询公共 RPC 会让服务商看到“IP—地址”的对应关系；v1 接受，在文档与页面各留一句话。

### 6.4 估值与汇率

| 资产 | 价格来源 |
|------|----------|
| CEX 币种、各链原生币（ETH / BNB / POL / AVAX / SOL / BTC / TRX） | 币安现货行情（`XXXUSDT`） |
| 链上代币 | `ChainTokenMarketService.GetQuotesAsync`（DexScreener 选定主池）；**主池流动性 < 1 万美元者不估值**，列入“未估值”并写明原因，防止空投垃圾币以假流动性虚增净值 |
| 汇率 | `open.er-api.com` 的 USD→CNY，缓存 6 小时，只有人民币基准需要；取不到时**不折算**：总额显示“—”，只显示美元合计并给出提示条，绝不用过期或假定的汇率折算 |

**与方案文字的偏差**：方案写“估值走 DefiLlama coins 价格”，本设计链上代币改用 DexScreener 选定池。理由：① 同一枚代币在自选页、告警与总览里必须是同一个价格，只有一个来源才能保证；② 与 K 线用同一个池；③ DefiLlama 对长尾代币覆盖不全，会让用户明确自选的资产显示“未估值”；④ 少一个数据源与一条代码路径。垃圾币风险由流动性下限承担。你若坚持用 DefiLlama，可作为第二来源追加，代价是多一个客户端和一个不一致点。

基准币种默认 CNY，总览页上可切换 CNY / USD（写入 `UserSetting`）。

### 6.5 总览页

- 导航：资产总览是“交易台”的首个页签（页签栏：资产总览 · 套利雷达 · 策略运行，按市场过滤），侧栏只有“交易台”这一个入口，放在“自选”之后；A 股没有交易与雷达，只剩资产总览，页签栏隐藏，入口的文案与图标回到“资产”（新增 `tab_assets(_on).svg`）。
- 页面：顶部总额与汇率说明；来源状态条（成功 / 未配置 / 失败 + 原因）；按“资产类别（交易所 / 链上）”与“来源”的占比；持仓表（资产、来源、数量、价格、市值、占比）；“未估值”分组；一个入口——添加监控地址（交易所账户在设置里配置密钥，不在这里录入）。
- 来源逐项隔离：某个地址或某个来源失败，只让它自己显示失败，其余照常；沿用 `ShowContent` 空态 / 错误态模式与 v3 设计令牌。

---

## 七、风险与告警体检（`p2-risk`，已移除）

后台风险体检（持仓集中度、持有稳定币脱锚、EVM 危险授权、币安 API Key 权限）实施后整体移除，原设计不再适用也不再保留。

---

## 八、回归网与测试

**默认**：`src/` 改动后 `dotnet build MarketAssistant.slnx -c Debug`；里程碑跑全量测试，对照失败名单而不是失败计数（依赖外部服务的集成用例会随网络波动，口径见 `trading-desk-restructure-plan.md` 第六节），不得出现新面孔；CI 的单测排除 Integration / E2E / Evaluation，必须 0 失败。

| 范围 | 用例 |
|------|------|
| `CryptoAssetRef` | EVM 转小写、Solana 保留大小写；不支持的链、畸形地址、空串；`IsChainToken`；`DisplayCode`；`FileSafeKey` |
| `CryptoSymbolConverter` | 含 `:` 抛错；既有 `BTC / ETH / WBTC` 等用例全部不变 |
| 拒绝路径（**入口级**） | `TradingStrategyService` 创建策略、`CryptoTradingExecutionTools` 下单、`StrategyConfigViewModel` 添加交易对、`CryptoMetricsTools` / `CryptoSentimentTools` 各一个入口；`TradeExecutor` 借既有测试夹具 |
| 链上代币的 AI 分析 | 分析师选择（ChainToken 时跳过标 `[RequiresCexListing]` 的两位，A 股与币安标的的选择结果不变）；公共上下文仅 ChainToken 注入；`CryptoBasicTools` 分叉；`GetDexTokenOverview` 的映射与清洗（控制字符、截断、链接只留域名）；`SignalFlattener` / `TrackRecordService` 对链上符号的归一；`FileSafeKey` 文件名 |
| 收藏 | 链上代币在重新初始化（模拟重启）后原样保留；Solana 大小写不被改；`IsFavorite / Remove` 不区分大小写；`btcusdt → BTCUSDT` 等旧行为不变 |
| 告警 | 自选展开不含 ChainToken；ChainToken 规则不进币安订阅；轮询路径触发规则；指标类条件创建被拒 |
| `ChainTokenMarketService` | 搜索过滤与分组、选池（base 取向、排除复合地址）、批量分块 ≤30 且空结果语义、周 / 月聚合、K 线解析（科学计数法、最新在前→升序）、404 为空而 429 为错 |
| `PriceFormatter` | <0.001 取 4 位有效数字；≥0.001 输出不变 |
| 持仓 | 存储（临时目录，由 `TemporaryDirectory.Dispose()` 释放本目录数据库的连接池，**不要在测试里调 `SqliteConnection.ClearAllPools()`**，按测试夹具约定）；估值（CNY / USD 混合、汇率缺失不折算、低流动性未估值）；录入校验；`EvmRpcClient` 十六进制与 decimals 解析；来源逐项隔离 |
**旧数据零迁移的证据**：既有 `BTCUSDT` 收藏、告警、策略、成交记录的相关测试原样通过，且有专门用例构造旧格式数据走新代码。

**单元测试的 CI 约束**：不触碰系统钥匙串与真实 AppData（用 `TemporaryDirectory`）；网络一律用假 `HttpMessageHandler`。

---

## 九、链上代币的 AI 分析（D3 修订）

你的决定：链上代币的 AI 分析与其他资产**一样放行**，并为它优化分析师、新增链上工具。原则：**复用现有分析师与工作流，只在“资产类型”这一维度上加分叉**，不为链上代币另起一套分析流水线，不新增 `MarketType`，不新增分析师类型。

### 9.1 链路与分叉点

资产页“AI 研判”→ `AgentAnalysisViewModel` → `MarketAnalysisWorkflow.AnalyzeAsync(assetSymbol = chain:address)`，市场仍是 `Crypto`。

| 环节 | 处理 |
|------|------|
| 分析师选择 | 新增特性 `[RequiresCexListing]`（与 `SupportedMarketsAttribute` 同目录），标在**只有币安数据才成立**的分析师上：`MarketSentimentAnalystAgent`（加密提示词与工具全是资金费率 / 持仓量 / 多空比）与 `CryptoMetricsAnalystAgent`（订单簿、逐笔成交、按交易所的成交分布）。`GetEnabledAnalysts` 在分析标的是 ChainToken 时跳过它们——是**不运行**，不是运行失败，不会进失败名单。参与分析的是技术、基本面、新闻事件、链上，加协调分析师。A 股与币安标的的选择结果不变 |
| 公共上下文 | `MarketSnapshotContextProvider` 增加“标的类型 / 链与合约 / 主池概况（价格、流动性、FDV、池龄）”与一段链上代币规则（9.3），**仅 ChainToken 注入**，不影响现有标的的提示词与 Token 用量。注入发生在建分析师之前：**查不到任何可用交易对（池已撤空或地址有误）就直接以友好提示失败**，不空跑一整轮分析；这是工作流里唯一新增的一次网络请求，币安标的零额外请求（测试覆盖） |
| 行情与 K 线 | 技术分析师的工具走 `IKLineService`，因第五节的 K 线分叉自动可用，不改工具；指标仍复用 `ITechnicalIndicatorService`（日线 250 根只需一次上游请求，其余工具调用命中缓存） |
| 基本面基础工具 | `CryptoBasicTools.GetAssetInfoAsync` / `GetProjectInfoAsync` 对 ChainToken 分叉：行情取 DEX 主池；项目信息取 DexScreener 的官网 / 社交平台，并按合约查 CoinGecko（查不到则只有 DEX 数据，明示“CoinGecko 无收录”）。**实现细节**：① 按合约查 CoinGecko 是新增的 `CoinGeckoApiService.GetCoinByContractAsync`（`coins/{平台 ID}/contract/{地址}`，404 为“无收录”返回 null，其余非 2xx 抛出；链名到平台 ID 的映射收进 `ChainRegistry.ToCoinGeckoPlatformId`）；② DEX 行情只有现价、24 小时涨跌与成交额，`CryptoQuoteInfo` 的最高 / 最低 / 振幅 / 成交量等字段因此改为可空——**null 表示没有数据，而不是 0**（唯一消费者是 `CryptoBasicTools`，币安标的的取值与序列化不变）；开盘价与前收盘价由现价和 24 小时涨跌幅反推 |
| 新闻事件 | 工具不变；规则要求用代币符号与全名检索而不是合约键，并核对链与合约——同名币很多。**已知陷阱**：新闻工具按符号过滤 CoinTelegraph，**找不到匹配时退回最新的加密通用新闻**（对冷门币安标的同样如此），对链上代币等于塞进一批无关新闻，所以规则明确要求：新闻工具改传代币符号，并声明退回的通用新闻不得当作该代币的事件、无法确认同一合约时写明不确定 |
| 链上分析师 | 新增工具见 9.2；提示词增加“分析标的是 `chain:address`”一类：链与合约直接取上下文，不再 `ResolveTokenIdentity`；优先 `GetDexTokenOverview`，再 `AuditTokenSecurity`，需要池明细时才 `GetTokenPairs`。买卖压力与多窗口涨跌写入既有的 `HolderLiquidity.LiquidityRiskNote`（只扩展字段说明，不新增字段，卡片解析与旧报告都不受影响） |
| 信号与战绩 | `SignalFlattener` / `TrackRecordService` 的符号归一改用 `CryptoAssetRef.Parse(...).Key`，链上代币信号照常落旁表并参与评估（K 线来自分叉后的日线）。**已知局限**：成本模型沿用币安口径，未计入 DEX 滑点，流动性薄的代币胜率会偏乐观；写进 `backtest-metrics.md` 的“不做”一节；独立战绩页已于 2026-12-02 移除，报告页的战绩行目前不带这条提示 |
| 导出与展示 | 建议文件名用 `FileSafeKey`（含冒号的原键不能作文件名）；AI 分析页进度卡副标题与报告页头部显示 `名称 · DisplayCode`；聊天侧栏的会话卡片与欢迎语同样用缩写（整串合约键会撑破单行）。报告历史列表本来就不显示代码，无需改动；策略区的 AI 影子战绩只会出现币安标的（策略路径拒绝链上代币） |

### 9.2 新增链上工具

在 `CryptoOnChainTools`（`IOnChainTools`）新增一个工具，现有 `ResolveTokenIdentity` / `GetTokenPairs` / `AuditTokenSecurity` 与 DefiLlama 工具保持不变：

- `GetDexTokenOverview(chainId, tokenAddress)` → `DexTokenOverview`：身份（符号、名称、链、合约）；主池（DEX、报价币、价格、流动性、FDV、市值、池龄）；多窗口涨跌（5 分钟 / 1 / 6 / 24 小时）；买卖压力（1 / 6 / 24 小时的买单数、卖单数、成交额）；流动性结构（交易对数量、合计流动性、主池占比）；官网与社交平台名称。一次调用给出全貌，替代分析师多次调用 `GetTokenPairs` 自行拼凑；买卖压力与多窗口涨跌同时承担“链上情绪”的角色（`MarketSentimentAnalyst` 被跳过后，这部分仍有人看）。
- 数据补充：`DexScreenerPair` 增加 `txns` 与 `info` 的反序列化（现在没有读取）。
- **链上数据是不可信输入**：代币名称、符号、链接文本可被任意构造，其中可以夹带提示词注入。在入口一次性清洗（`ChainTokenMarketService` 与链上工具的映射共用）：去除控制字符与换行、名称与符号截断到 32 字符、链接只保留域名；上下文里把名称标注为“链上自报，不可信”。现有 `SearchHotTokenPairs` / `ResolveTokenIdentity` / `GetTokenPairs` 的映射也走同一处清洗（它们此前没有）。

### 9.3 链上代币规则（注入公共上下文）

约 8 行，要点：该标的是 DEX 链上代币，没有币安交易对，不存在资金费率、持仓量、多空比、订单簿与逐笔；价格与 K 线来自主池，成交量单位是美元，流动性薄时影线与单笔大额成交会失真；工具的 `symbol` 参数原样传入分析标的，链上工具的 `chainId` 与 `tokenAddress` 直接使用上下文给出的值；市值与 FDV 是主池价格推算，仅供参考；代币经济学与解锁日程没有免费数据源，如实写“数据不足”；严禁凭记忆编造合约地址或社交数据。

### 9.4 不做

不放行 AI 选币与交易 Agent（它们只认币安交易对，路径上仍然 fail-closed）；不改协调分析师的契约；不为链上代币新增分析师类型或提示词文件（分叉靠选择特性与上下文规则）。

---

## 十、提交切分与里程碑

按待办分组，每组一个或多个提交，格式 `[模块] 变更概要`，不推送、不开 PR。

| 待办 | 提交 |
|------|------|
| `p2-asset-ref` | ① `[Core]` `CryptoAssetRef`、`ToBinanceFormat` fail-closed、`PriceFormatter` 与图表精度 ② `[Assets]` `GeckoTerminalClient`、DexScreener 批量与 `txns` / `info`、`ChainTokenMarketService` ③ `[Assets]` 放行入口：收藏 / 搜索 / K 线 / 行情 / 实时 / 资产页 / 展示 ④ `[PriceAlert]` 链上代币价格告警 ⑤ `[Agents]` 链上代币 AI 分析：分析师选择特性、公共上下文、基础工具分叉、`GetDexTokenOverview`、信号与导出 |
| `p2-portfolio` | ⑥ `[Portfolio]` 存储、交易所只读、监控地址客户端与估值 ⑦ `[Portfolio]` 总览页、导航与设置项（`UserSetting` 新字段同步 `Clone()` 并补克隆测试） |
| `p2-risk` | ⑧ `[Risk]` 风险体检与 API Key 体检（已移除） |
| 收尾 | ⑨ 文档与各层 `AGENTS.md` 同步 |

**Phase 2 里程碑闸门**：构建通过、`dotnet format --verify-no-changes`、`tools/verify-resource-keys.ps1`、全量测试不低于基线，再加人工冒烟清单：

1. 币安 `BTC` / `ETH` 自选、告警、策略与重启后的表现与改动前一致。
2. 搜索 `PEPE` → 出现链上结果 → 加自选 → 自选页显示价格 → **重启后仍在且未被改写**；粘贴 Solana mint 同样验证。
3. 资产页：K 线 15 分钟 / 日 / 周切换；连点触发限流时提示友好；盘口与快捷交易不出现。
4. 链上代币 AI 研判：分析进度里只出现技术、基本面、新闻事件、链上四位分析师；报告页显示 `名称 · DisplayCode`；导出文件名不含冒号；报告页头部的战绩行能识别该代币的综合评级信号（样本不足时只显示已结算 / 持有中次数；没有带方向的综合评级信号时该行不显示）。
5. 链上代币价格告警：把目标设在现价另一侧能立即触发；自选范围规则与套利雷达不因链上自选报错。
6. 在交易台的策略运行页签的策略区输入链上代币地址 → 明确拒绝。
7. 总览：添加 EVM / Solana / BTC / TRON 监控地址（TRON 应读到 TRX 与 USDT）；实盘模式配置密钥后读取交易所账户；汇率切换；断网时单个来源失败不拖垮整页。
---

## 十一、已确认的决策

| 编号 | 问题 | 结论（2026-11-29） |
|------|------|--------------------|
| D1 | 是否按本文执行 | 按设计执行，三项待办连续做完，最后给出冒烟清单 |
| D2 | 监控地址覆盖范围 | (a) EVM 原生币 + 主流稳定币 + 自选的代币（手工持仓已移除）；Solana 与 BTC 全量；2026-12-04 增补 TRON（只读 TRX 与 USDT / USDC） |
| D3 | 链上代币的 AI 分析 | 与其他资产一样放行，优化分析师并新增链上工具（原方案是拒绝加安全体检按钮，已改，见第九节） |
| D4 | 链上代币估值用 DexScreener 选定池而非 DefiLlama | 同意偏差（6.4） |
| D5 | 是否保留手工录入持仓 | **移除**（2026-11-30）：资产只来自链上监控地址与受支持的交易所账户（当前为币安） |

---
