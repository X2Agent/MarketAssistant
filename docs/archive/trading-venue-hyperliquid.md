# 交易场所维度与 Hyperliquid 接入（Phase 4 专项设计）

> **已实施，存档备查**
> 本文是当时的设计稿与决策记录，含已过时的状态描述（如「待确认」「未改代码」「功能开关」）。
> **当前实现以 [`trading.md`](../trading.md) 为准。**
> 本文只用于追溯「为什么这样设计」，不要据此改代码，也不再更新。

---

## 一、结论（先看这里）

1. **能做，改动面比路线图设想的小。** Hyperliquid（下称 HL）永续与币安 U 本位合约（单向持仓）语义同构，`IExchangeClient` 现有成员足以映射；唯一对不上的 `PlaceSpotOcoAsync` 本就由 `IsFutures` 把关。执行链 9 个类的构造签名**不动**——它们拿到的是 `RoutingExchangeClient`，换场所只需改路由层并新增适配器。
2. **真正的风险是“环境身份被静默混用”，不是“接一个新交易所”。** 现有代码把 `TradingMode` 当作环境身份，用在至少 6 处安全判断上（下单确认期间的环境切换守卫、持久化分区键、账户缓存键、条件单对账重置等）。HL 与币安合约在语义上都是 `LiveFutures`，只加一个 `CurrentVenue` 属性会让这些判断**静默失效**：例如“确认期间从币安切到了 HL”不会被发现，两个场所还会共用同一个账户缓存键。→ 决策 D2。
3. **前置条件已调整（D1，已确认）。** 路线图把 E4 前置写成「M4a-1 完成」。核对代码后：M4a-1 里“`TradingMode` 与交易所品牌解耦”已基本完成；尚未做的“`IExchangeClient` 收敛为市场无关最小集”服务于 A 股模拟盘，HL 永续并不依赖它。前置已改为「本设计的 S0 完成」（**这改变了你在方案里设的闸门，已由你确认**）；S0 目前只放行 S0-1，S0-2 起的安全链改动仍逐项确认。
4. **币安路径行为字节级不变**：环境键字符串、凭证文件、`UserSetting.json`、数据库分区都不变；所有新增的都是新键 / 新字段 / 新文件。
5. **三个第三方陷阱必须设防**（HyperLiquid.Net 5.12.0 源码核对）：默认每单附带 1 bp builder fee 给库作者；市价单默认 5% 滑点；客户端订单号只有 16 字节，放不下现有的 `MC` + 策略 ID 方案。
6. **DEX 提案不推荐应用内签名**（WalletConnect / Reown）；推荐“预检卡片 + 外部 DEX 深链接”的最小方案——零新增资金路径，可独立排期。**D6 已确认选此方案，只记入路线图、稍后排期，暂不实施。**
7. **分三段推进**：S0（不下单：补测试 + 重构 + HL 只读）→ S1（测试网下单，功能开关默认关）→ S2（主网小额）。每段独立可回滚，S1、S2 开工前再次确认。

---

## 二、现状盘点（只读核对，HEAD `61a57f5`）

### 2.1 路线图与代码实际

| 项 | 路线图 | 代码实际 |
|---|---|---|
| M4a-1 · `TradingMode` 与品牌解耦 | 进行中 | **基本完成**：枚举数值冻结，且文档约定“成员名不带交易所品牌”（`TradingEnums.cs:82-95`）；但显示名与描述仍写死 Binance（`TradingEnvironmentService.cs:88-105`），环境键含品牌（`crypto-binance-futures-testnet`） |
| M4a-1 · `IExchangeClient` 收敛为市场无关最小集 | 进行中 | **未做**：接口仍带 `SetLeverageAsync` / `GetPositionsAsync` / `PlaceSpotOcoAsync` / `IsFutures` / `positionSide` / `trailingDelta` |
| “19 文件 / 100+ 引用点” | 耦合规模 | 现状：`src` 有 23 个文件引用 `TradingMode`（测试 15 个）；环境服务 API（`CurrentMode` 等）约 80 处引用、17 个文件；**只有 2 处**推导环境键（`TradingRepositoryBase.cs:26`、`TradingDataService.cs:43`） |
| 执行链绑定 `[FromKeyedServices(Crypto)] IExchangeClient` | 强耦合 | 属实（9 个类），但注入的是 `RoutingExchangeClient`，**路由层已是现成的扩展缝** |

### 2.2 执行链与交易所的耦合点

| 位置 | 依赖 | 币安专属假设 | 本设计处置 |
|---|---|---|---|
| `TradeExecutor`（`:16`） | 下单 / 回查 / 撤单 / 持仓 / 杠杆；入口 `ToBinanceFormat`（`:439`）；环境快照 `modeAtEntry`（`:446` `:535` `:600-614`）；`is BinanceExchangeClient` 手续费补查（`:806`）；两种 clientOrderId：`MA` + 16 位 hex、`MC` + 策略 ID（32 位 hex）+ `S/T`（`:127-147`） | 符号 `BTCUSDT`；ID ≤ 36 字符；“回查不到”以异常表达（−2013） | 适配器吸收；环境守卫改比较 `TradingEnvironment`（**C1**） |
| `RiskManager`（`:14`） | 账户 / 持仓；36 行提及 USDT；资金费率守卫用币安 `premiumIndex`（`:409`，仅合约开仓，`:302-313`） | USDT 记账；币安 8 小时结算 | **D3**；资金费率守卫沿用币安数据（已知局限，见 5.2） |
| `OrderStateSyncService`（`:14`）、`PositionReconciliationService`（`:26`）、`PendingOrderTimeoutService`（`:32`） | `GetOpenOrders` / 状态轮询 / 超时撤单 | 状态词汇是币安的 `NEW` / `PARTIALLY_FILLED` / `FILLED` / `CANCELED` / `REJECTED` / `EXPIRED`（`TradeExecutor.cs:895-898`、`PendingOrderTimeoutService.cs:141`） | 适配器把 HL 状态归一到该词汇（4.5）；**三者当前没有任何测试** |
| `ExchangeConditionOrderService` | 订阅 `ModeChanged`，清 `_liveOrderIds` 并触发对账（`:71` `:546`）；按 `MC` 前缀识别孤儿条件单（`:319` `:405-410`） | clientOrderId 字符串必须**可逆** | cloid 映射在适配器内闭环（4.6）；改订阅 `EnvironmentChanged`（**C3**） |
| `EmergencyStopService` | 记录 `modeAtEntry` 并传给逐仓平仓（`:115` `:142`） | — | 同 **C1** |
| `LiquidationRiskEvaluator`（`:20`） | `LiquidationPrice`、`MarginType` | 缺失按 0 | HL 的 `liquidationPx` 可空，同样按 0 |
| `CryptoPortfolioService`（`:16`） | 账户汇总，缓存键 `crypto_account_summary_{mode}`（`CacheKeys.cs:65`、`CryptoPortfolioService.cs:44`） | 币安行情估值、USDT | **缓存键必须带场所**，否则币安合约与 HL 合约共用一份缓存 |
| `BinanceUserDataStreamService` | 币安现货用户数据流，按 `CurrentMode` 选 HttpClient 与凭证（`:205-215`） | 币安专属 | 仅当场所 = Binance 时运行 |
| `CryptoTradingExecutionTools`（`:20`）、`TradeMonitorViewModel`（`:89`） | 只读工具 / 界面 | — | 不变 / 显示名随环境 |

### 2.3 已有的扩展缝（直接利用）

- **`RoutingExchangeClient`**：已按环境路由；所有调用统一埋点 `ApiHealthMonitor`（仅传输层失败计入）；`GetActiveClientSnapshot()` 为同一笔订单固定客户端。
- **环境分区**：所有交易表带 `environment` 列，值来自 `TradingEnvironmentKeys.FromMode`（`:18`）。新增环境键 = 新增分区，**不需要迁移**。
- **`UserSetting.json`** 以属性名持久化，新增属性缺省取默认值，老用户零迁移（`Clone()` 需同步，`UserSetting.cs:307`）。
- **`SecureSettingsStore`**（Windows DPAPI / macOS Keychain / Linux Secret Service，`SecureSettingsStore.cs:20`）：已被用户机密（`usersecrets.bin`）与 MCP 机密（`mcpservers.bin`）使用，可直接复用来存 HL 的 Agent 私钥。
- **E1 的 `HyperliquidClient`**（`DataProviders/Derivatives`）：HL 公开资金费率 / 持仓量，只读行情不重复造。

### 2.4 测试现状（决定 S0 必须先补什么）

| 类 | 现状 |
|---|---|
| `OrderStateSyncService` / `PositionReconciliationService` / `PendingOrderTimeoutService` | `tests/` 下**无任何引用** |
| `EmergencyStopService` | 2 个用例（`EmergencyStopServiceTest` 1 个、`DailyStatsAndHaltStateTest` 1 个） |
| 币安账户服务 / `BinanceExchangeClient` | `BinanceFuturesAccountService` 无直接单测；`BinanceExchangeClient` 1 个测试文件 4 例 |
| `TradingCredentialStore`（具体类） | 无直接单测（只有接口替身） |
| `TradeExecutor` / `RiskManager` / `ExchangeConditionOrderService` | 较充分（`TradeExecutorResilience` 12、`FuturesFlow` 12、`Concurrency` 4；`RiskManagerGate` 25）；环境切换守卫有用例（`TradeExecutorResilienceTest.cs:358-367`） |

结论：安全链里**最需要保护却最没保护**的是状态同步 / 对账 / 超时三个服务——所以 S0 先在现有币安路径上写**特征化测试**固化当前行为，再动任何东西。上表是补测之前的基线。

---

## 三、Hyperliquid 事实

按官方文档与 HyperLiquid.Net 5.12.0 源码核对；标 ⚠ 的在 S0 / S1 用真实环境实测后回填本表。

| 主题 | 事实 | 对设计的影响 |
|---|---|---|
| 库 | HyperLiquid.Net 5.12.0（MIT）→ CryptoExchange.Net 13.4.0（MIT，最近提交 2026-11-27）、Secp256k1.Net 2.0.0（MIT，原生库覆盖应用的 4 个 RID）。自写 EIP-712 签名与 msgpack 动作哈希属于重复造轮子，故用库并把它关进适配器 | 固定版本；适配器是唯一引用点，便于替换 |
| 授权模型 | 主钱包在 HL 批准一个 **API（Agent）钱包**，Agent 只负责签名；查询账户数据必须传**主账户地址**，传 Agent 地址只会得到空结果。提现（`withdraw3`）、`sendAsset` 等是用户签名动作（带 `signatureChainId`），文档里专为 Agent 提供的变体只有 `agentSendAsset`（目的地必须等于来源地址）等少数几个 | 应用只存「主账户地址 + Agent 私钥」，**从不接触主钱包私钥**（4.3） |
| Agent 生命周期 | 重复注册匿名 Agent 会注销旧的，同名重注册同理；过期（最长 180 天）或账户无资金也会被清理，nonce 状态随之清除，**旧签名可被重放**；官方强烈建议不复用已注销的 Agent 地址。每个账户 1 个匿名 + 最多 3 个命名 Agent | 引导用户给本应用**单独生成命名 Agent**，失效后换新地址（R9） |
| nonce | 每个签名者保留最大的 100 个 nonce，新 nonce 须大于其中最小值且未用过，范围 `(T−2 天, T+1 天)` | 同一 Agent 只给本应用用；库用进程级加锁计数器保证 nonce 严格递增（`HyperLiquidAuthenticationProvider.cs:21-22`、`:83-100`），应用侧无需再做 |
| 订单 | 无原生市价单；触发单 `t.trigger{isMarket, triggerPx, tpsl: tp 或 sl}`；`grouping` 取 `na` / `normalTpsl` / `positionTpsl`；`cloid` 为 128 位十六进制（16 字节） | 市价 = 带滑点上限的 IOC 限价单；v1 用 `na`，沿用“客户端撤兄弟腿”（与币安合约一致） |
| 追踪止损 | 文档已有原生 `trailingStop` 动作，**HyperLiquid.Net 5.12.0 未实现** | v1 **不支持**追踪止损（能力闸门，4.8）；自己实现签名属重复造轮子 |
| 订单状态 | `orderStatus` 可按 `oid` 或 `cloid` 查，`unknownOid` 表示不存在；共 29 个状态值（含 `badAloPxRejected`、`reduceOnlyRejected`、`minTradeNtlRejected`、`siblingFilledCanceled`、`scheduledCancel` 等）；**不含成交均价与手续费**，需查 `userFills`（成交记录带 `cloid`） | 状态归一表（4.5）；成交均价 / 手续费由适配器补查 |
| 持仓 / 余额 | `clearinghouseState`：`szi`（带符号）、`entryPx`、`liquidationPx`（可空）、`leverage{type, value}`、`unrealizedPnl`、`positionValue`，**无标记价**；另有 `withdrawable`、`marginSummary.accountValue`。统一账户 / 组合保证金下永续余额口径改变，应改读 `spotClearinghouseState` | 标记价 = `positionValue ÷ abs(szi)`；检测 `userAbstraction`，非 `default` / `disabled` 一律只读并拒绝下单（R6） |
| 精度与下限 | 价格最多 5 位有效数字且小数位 ≤ `6 − szDecimals`；数量按 `szDecimals` 取整；最小订单价值 $10（`Order must have minimum value of $10.`）；⚠ reduce-only 平仓是否豁免 | 适配器下单前预检并给出中文原因 |
| 限速 | 每 IP 1200 权重 / 分钟：下单 1；`clearinghouseState` / `orderStatus` / `allMids` / `l2Book` 为 2；其余 `info` 为 20（`userFills` 另按条数加权）。**每地址**另有额度：累计成交每 1 USDC 换 1 次请求，初始 10000 次，耗尽后每 10 秒 1 次；撤单上限更高；默认最多 1000 个挂单 | 10 秒轮询的 IP 权重远低于上限；**小账户耗尽地址额度会让紧急平仓被限速**（R7），故不做撤改单式追踪止损，并监控 `userRateLimit` |
| 账户抽象 | `userAbstraction` 返回 `unifiedAccount` / `portfolioMargin` / `disabled` / `default` / `dexAbstraction`；**Agent 钱包也能切换抽象模式**（`agentSetAbstraction`） | 每次连接检测；不一致则降级为只读（R6） |
| 子账户 | 子账户无私钥，由主账户（或 Agent）签名并带 `vaultAddress`；每个子账户可另批 2 个命名 Agent | 可选：用子账户把 Agent 失陷的风险限定在子账户资金内（⚠ 创建条件以 HL 当前规则为准，S1 前确认） |
| `scheduleCancel` | 死人开关：到点撤掉**所有**挂单，每天最多触发 10 次 | **不用**：应用离线时它会把止损 / 止盈保护单一并撤掉，与“保护留在交易所侧”的设计目标相反 |
| 测试网 | 水龙头要求**同一地址在主网有过存款**，发放 1000 mock USDC；邮箱登录的主网 / 测试网地址不同 | S1 的用户侧前置（R10） |
| builder fee | `HyperLiquidRestOptions.BuilderFeePercentage` **默认 0.01m（= 1 bp）**，`BuilderAddress` 为库作者地址（`HyperLiquidRestOptions.cs:31-36`，Socket 选项同）；`BuilderFeePercentage > 0` 时每个下单动作都附带 builder 字段（`HyperLiquidRestClientApiTrading.cs:437-442`），且每次交易调用前 `CheckBuilderFeeAsync` 会尝试用钱包私钥签署批准；库自带示例以 `BuilderFeePercentage = 0` 关闭 | **必须显式置 0**（REST 与 Socket 选项各一处），并加断言测试（R1） |
| 市价滑点 | 库的市价 helper 默认 `MaxSlippage ?? 5`（%）（`HyperLiquidRestClientApiTrading.cs:376`） | 适配器**自己构造** IOC 限价单：`中间价 × (1 ± 滑点带)`（R2） |
| 元数据缓存 | 库把资产索引、`szDecimals` 等元数据放在静态字典里，**按环境名分区**、信号量保护、每个环境每小时刷新一次（`HyperLiquidUtils.cs:26-33`、`:199-221`） | 主网 / 测试网 / 假服务器（自定义环境名）互不串；新上市或精度变更最长滞后 1 小时，下单会被 HL 明确拒绝而不是静默错单，**不另建缓存**（R14） |

---

## 四、设计

### 4.1 场所维度（决策 D2）

三种表达方式的对比：

| 方案 | 做法 | 问题 |
|---|---|---|
| X 新增 `TradingMode` 成员 | 加 `HyperliquidLive` / `HyperliquidTestnet` | 违背 `TradingMode` 文档约定（成员名不带品牌，`TradingEnums.cs:82-95`）；`FromMode` 的 `_ => LiveSpot` 默认分支会把新成员**静默落进币安现货实盘分区**，`RequiresLiveModeConfirmation`（`is LiveSpot or LiveFutures`）不会要求确认，显示名默认写“Binance 实盘”——至少 3 处静默失效，编译器一个都不会报 |
| Y2 加 `CurrentVenue`，保留 `CurrentMode` | 场所正交，旧 API 不动 | 约 80 处旧读取点编译照常通过：环境守卫、缓存键、对账重置全靠人工清单补，漏一处即静默错误；将来新增调用点也无保护 |
| **Y1（推荐）正交场所 + `TradingEnvironment` 值对象** | `TradingVenue` 与 `TradingMode` 正交；用 `TradingEnvironment(Venue, Mode)` **取代**环境服务里所有以 `TradingMode` 代表环境的 API | 17 个文件约 80 处机械改动，但**编译器逐点强制复核**；改动全是类型层面，语义判断仍用 `Mode` |

Y1 的类型（放 `MarketAssistant.Trading.Models`，Trading 层只依赖 Core）：

```csharp
public enum TradingVenue { Binance = 0, Hyperliquid = 1 }

public readonly record struct TradingEnvironment(TradingVenue Venue, TradingMode Mode);
```

> **落地注记**：实际枚举为 `TradingVenue { Binance = 0, Okx = 1, Hyperliquid = 2 }`（`src/MarketAssistant.Trading/TradingEnvironment.cs`）。上方是 2026-11-30 设计稿的原案；OKX 先于 HL 落地而占用了 1，枚举值会随环境分区键与凭证持久化，**不得再调整**。

`TradingMode` 的既有成员与数值**一个不动**，语义保持“哪种环境 × 哪种市场形态”；`Venue` 表达“在哪”。合法组合：

| 场所 | LiveSpot | LiveFutures | FuturesTestnet | SpotDemo |
|---|---|---|---|---|
| Binance | ✓ | ✓ | ✓ | ✓ |
| Hyperliquid | ✗ | ✓（主网永续） | ✓（测试网永续） | ✗ |

`TradingEnvironmentService` 的 API 替换（旧 API 全部删除，让编译器列出每个调用点）：

- `CurrentMode` / `ModeChanged` / `ApplyModeAsync(TradingMode)` → `CurrentEnvironment` / `EnvironmentChanged` / `ApplyEnvironmentAsync(TradingEnvironment)`；切换前停止市场监控的前置条件不变。
- `GetModeDisplayName` / `GetModeDescription` / `RequiresLiveModeConfirmation` / `IsTestnetMode` 改按 `TradingEnvironment` 计算；HL 显示为“Hyperliquid 实盘永续” / “Hyperliquid 测试网永续”；HL 主网沿用 `LiveFutures` 语义，因此切换到它**同样要求二次确认**。
- 非法组合只在这一处与工厂注册处拒绝。

调用点改法只有三类：**身份比较 / 分区 / 缓存 / 快照** → 整个 `TradingEnvironment`；**语义判断**（是否现货、是否测试网）→ `.Mode`；**展示** → 显示名。

### 4.2 环境键与持久化（零迁移）

- `TradingEnvironmentKeys.From(TradingEnvironment)`：穷举 `switch`，**无默认分支**，未知组合抛错（fail-closed，**C2**）。
  - Binance：`crypto-live-spot` / `crypto-live-futures` / `crypto-binance-futures-testnet` / `crypto-binance-spot-demo`，**字符串不变**（金标测试）。
  - Hyperliquid：`crypto-hyperliquid-live-futures` / `crypto-hyperliquid-futures-testnet`。
- `CacheKeys.GetCryptoAccountSummaryKey(TradingEnvironment)`：Binance 保持 `crypto_account_summary_{mode}`，HL 增加场所前缀。
- `UserSetting` 新增 `CryptoTradingVenue`（默认 `Binance`），`CryptoTradingMode` 不动；`Clone()` 同步；旧 JSON 缺字段 → Binance。
- 新环境键即新分区：策略、交易记录、持仓、风险档案、影子账本天然互不混淆，**不需要迁移**。

### 4.3 凭证（Agent 钱包，决策 D7）

- **存储**：HL 凭证**不并入** `trading-credentials.dat`，走 `SecureSettingsStore`（新增 `AppInfo.HyperliquidSecretsStoreName`，与现有机密存储同一机制，OS 级保护）。保留一个小接口 `IHyperliquidCredentialStore`（需要测试替身，不碰系统钥匙串），条目 = （主账户地址，Agent 私钥），主网 / 测试网各一份。**币安凭证文件一字不动。**
  - 说明：现有 `trading-credentials.dat` 的 AES 密钥由“机器名 + 用户名 + 固定串”派生（`TradingCredentialStore.cs:211-216`），强度低于 OS 安全存储。私钥比 API Key 更敏感（HL Agent 没有 IP 白名单），所以 HL 走更强的存储；把币安凭证迁过去不在本计划内，如需另议。
- **保存时一次性校验**（入口单次校验）：
  1. 由私钥推导地址；
  2. 查 `userRole(推导地址)`：必须是 `agent`，且 `data.user` 等于填写的主账户地址；`user` → 拒绝并提示“这是主钱包私钥，不能使用”；`missing` → 提示“Agent 尚未批准或已过期”；
  3. 查 `userAbstraction`，非 `default` / `disabled` 时提示“该账户仅可只读”。
- **UI**：凭证页新增场所选择；HL 区块两个输入框 + 引导文案（在 HL 网页 API 页生成**命名 Agent**、只给本应用用、建议专用小额账户或子账户）。

### 4.4 路由与工厂

- `IExchangeClientFactory` 增加 `TradingVenue Venue { get; }` 与 `IReadOnlyCollection<TradingMode> SupportedModes { get; }`，`Create(mode)` 不变。DI 汇总所有工厂得到 `IReadOnlyDictionary<TradingEnvironment, IExchangeClient>`，取代现有 `Enum.GetValues<TradingMode>().ToDictionary(...)`（后者要求单个工厂支持枚举的每个值，HL 只支持其中 2 个）。
- `RoutingExchangeClient` 的键改为 `TradingEnvironment`；快照、健康埋点语义不变。
- `BinanceUserDataStreamService` 仅在场所 = Binance 时运行；HL 用 REST 轮询（与币安合约一致，`OrderStateSyncService` 已是轮询驱动）。

### 4.5 适配器 `HyperliquidExchangeClient`（逐成员映射）

适配器是 HyperLiquid.Net 的唯一引用点，放在 App.Services 的交易所适配目录；Trading 层不引入第三方依赖。

| `IExchangeClient` 成员 | HL 实现 | 备注 |
|---|---|---|
| `ExchangeName` / `IsFutures` | `"Hyperliquid"` / `"Hyperliquid Testnet"`；`true` | |
| `GetAccountInfoAsync` | `clearinghouseState` + `userAbstraction` | 余额按 D3 报告；`CanTrade` = 抽象模式合规；`Free` / `Locked` 的口径在 S0 对照币安合约适配器确认 |
| `PlaceOrderAsync` | 见下表 | 通用：符号映射与白名单、数量 / 价格取整、$10 预检、builder 置空、`positionSide` 恒 `BOTH` |
| `GetOrderAsync(oid)` | `orderStatus` + 已成交时补查 `userFills` | 取均价 / 手续费，使返回值自洽（**不改** `TradeExecutor.cs:806`） |
| `GetOrderByClientOrderIdAsync` | 确定性 cloid → `orderStatus` | `unknownOid` → 抛 `FriendlyException`（契约：回查不到抛异常，调用方按状态未知处理，`IExchangeClient.cs:47`） |
| `CancelOrderAsync` | `cancel(asset, oid)` | |
| `GetOpenOrdersAsync` | `frontendOpenOrders` | 含触发单、`reduceOnly`、`triggerPx`；cloid 反查见 4.6 |
| `GetPositionsAsync` | `clearinghouseState.assetPositions` | `PositionSide = "BOTH"`；标记价 = `positionValue ÷ abs(szi)`；`LiquidationPrice` 缺失 = 0；`MarginType` = `leverage.type` |
| `SetLeverageAsync` | `updateLeverage(asset, isCross: false, leverage)` | 逐仓（D5）；上限取 `meta.maxLeverage` 与应用现有 1–125 范围的较小者 |
| `PlaceSpotOcoAsync` | `NotSupportedException` | 与币安合约客户端一致，调用方只在 `!IsFutures` 时走此路径 |

`PlaceOrderAsync` 的类型映射：

| `OrderType` | HL 动作 | 备注 |
|---|---|---|
| `Limit` | `limit{tif: Gtc}` | |
| `PostOnlyLimit` | `limit{tif: Alo}` | `badAloPxRejected` → 抛 `PostOnlyWouldTakeException`（沿用 `TradeExecutor.cs:831` 的分类） |
| `Market` | `limit{tif: Ioc}`，价格 = 中间价 × (1 ± 滑点带) | 滑点带取 `TradeExecutor` 现有默认 0.3%（`:101`）；`iocCancelRejected` / `marketOrderNoLiquidityRejected` → `REJECTED` |
| `StopMarket` | `trigger{isMarket: true, tpsl: sl}` + `reduceOnly` | ⚠ `p` 字段语义与触发方向 S1 实测 |
| `TakeProfitMarket` | `trigger{isMarket: true, tpsl: tp}` + `reduceOnly` | ⚠ 同上 |
| `TrailingStopMarket` | **不支持** | 能力闸门（4.8） |
| `StopLoss` / `TakeProfit`（现货条件单） | **不支持** | HL 仅做永续 |

状态与字段归一（应用词汇沿用币安的）：

| HL | 应用 |
|---|---|
| `open` | 已成交量 = 0 → `NEW`；> 0 → `PARTIALLY_FILLED` |
| `filled` | `FILLED` |
| `triggered` | ⚠ S1 实测触发后的 oid 与后续状态；暂按 `NEW` |
| `canceled`、`marginCanceled`、`vaultWithdrawalCanceled`、`openInterestCapCanceled`、`selfTradeCanceled`、`reduceOnlyCanceled`、`siblingFilledCanceled`、`delistedCanceled`、`liquidatedCanceled`、`scheduledCancel` | `CANCELED` |
| `rejected` 及全部 `*Rejected` | `REJECTED` |
| `unknownOid` | 抛异常（状态未知，不得据此重发） |
| 方向 | `B` → `BUY`，`A` → `SELL` |
| 类型串 | `Limit` → `LIMIT`，`Market` → `MARKET`，触发单按 `tpsl` → `STOP_MARKET` / `TAKE_PROFIT_MARKET`（让 `IsConditional` 与对账按类型匹配） |

**异常形状是资金安全契约**：`TradeExecutor.cs:780` 把“`FriendlyException` 且无 `InnerException`”判为明确拒单并记 `REJECTED`；其余异常进入“按 clientOrderId 收敛查询”分支。所以适配器必须——业务拒单（`error` 字符串 / 拒单状态）→ `FriendlyException` 无内层异常；传输失败 / 超时 / 5xx → 带内层异常或非 `FriendlyException`，让 `RoutingExchangeClient` 的健康埋点与收敛查询生效。把超时误判成拒单会造成“订单其实落地了却被重发”的重复下单。币安侧的同一契约已由 S0-1 固化（`TradeExecutorExceptionShapeTest`），适配器契约测试逐条对照。

**订单结果归一契约**（币安侧已固化在 `TradeRecordContractTest`；HL 适配器必须产出同样的形状，否则对账会静默偏离）：

- **状态词汇**：`FILLED` → 已成交；`PARTIALLY_FILLED` → 部分成交；`CANCELED` / `CANCELLED` → 已撤；`REJECTED` / `EXPIRED` → 失败（记录完成并移出未结队列）；**其余任何字符串（含 `NEW`、`TRIGGERED`）一律按“挂单中”处理且不报错**——映射漏掉的 HL 状态会让订单永远挂着，而不是显式失败。这份词汇在代码里有两份拷贝（对账 `TradeRecordRepository.cs:340-343`、下单应答 `TradeExecutor.cs:895-898`），超时服务另按 `NEW` / `PARTIALLY_FILLED` 判断挂单中（`PendingOrderTimeoutService.cs:141`）；本设计不改词汇，由适配器归一进去。
- **成交均价优先级**：累计成交额 ÷ 成交量 > 应答里的均价 > 委托价。已成交订单若只带委托价，盈亏会按委托价而非成交价计算——HL 的 `orderStatus` 不含均价，这正是要求适配器补查 `userFills` 的原因。
- **订单号**：`OrderId` 必须能解析为 `long`；否则记录的交易所订单号保持 0，并因“有待核对的下单请求”拦截同一标的的后续下单。HL 的 `oid` 以十进制字符串给出即可。
- **手续费**：`FillCommission` 按订单**累计**；已记录非零手续费后手续费币种不得再变（变则抛 `InvalidOperationException` 并回滚，大声失败）；日统计只累计 `CommissionAsset == "USDT"` 的手续费。→ D3 方案 A 下，HL 以 USDC 计的手续费**必须标注为 `USDT`**，否则当日手续费会被漏记。

### 4.6 clientOrderId ↔ cloid（决策点：适配器内闭环）

现状：`MA` + 16 位 hex（18 字符）、`MC` + 策略 ID（32 位 hex）+ `S/T`（35 字符）；HL 的 cloid 只有 16 字节。

- **正向（纯函数，无状态）**：`cloid = 0x + SHA-256(UTF-8(clientOrderId))` 的前 16 字节。同一意图永远得到同一个 cloid，所以幂等回查（`GetOrderByClientOrderIdAsync`）不需要查表。
- **反向**（`GetOpenOrdersAsync` / 成交 / 状态里只有 cloid）：适配器内部的持久化映射表（随环境分区，新增表）：`(environment, cloid 主键, client_order_id, created_at)`。**先写后发**——写失败则不下单（fail-closed）；~~已终态且超过保留期的行清理~~。查不到映射的 cloid 视为“非本应用订单”，与币安上手工挂单没有 `MA` / `MC` 前缀的处理一致。
- **不改全局 ID 方案的理由**：`MC` + 策略 ID 的确定性设计是孤儿条件单对账的基础（`TradeExecutor.cs:123-135`、`ExchangeConditionOrderService.cs:405-410`）；把它压到 16 字节要改资金安全链，收益只有 HL 一家。
- ⚠ S1 实测：`frontendOpenOrders` 是否回传 `cloid`（库模型含该字段）；若不回传，对每个挂单补查 `orderStatus(oid)`（权重 2 / 单）。

### 4.7 报价币种（决策 D3）

HL 永续以 USDC 结算；应用的风控 / 组合 / 界面以 USDT 记账（`RiskManager` 36 行、`CryptoPortfolioService` 13 行提及 USDT）。

- **A（推荐）**：适配器把 USDC 余额与盈亏按 1:1 报告为 USDT 等价，**风控 / 组合 / 界面零改动**；HL 环境下界面把“USDT”标注为“USDC（按 1:1）”（仅文案）。已知局限：稳定币脱锚时口径偏差（E1 的脱锚雷达会告警）。
- **B**：引入 `QuoteAsset`，把风控 / 组合 / 界面里写死的 USDT 改成交易所报价币——改动面大且全部落在资金安全链内，只为一对 1:1 的稳定币，不值。

### 4.8 能力闸门与符号白名单

| 能力 | HL v1 | 处置 |
|---|---|---|
| 追踪止损 | 不支持 | `IExchangeClient` 追加 `bool SupportsTrailingStop => true;`（默认接口成员，加法；HL 返回 `false`）。`TrailingStop` 策略在创建 / 激活时据此拒绝，下单侧再兜底抛错（双层，fail-closed，**C6**） |
| 双向持仓 | 不适用（HL 单向） | `positionSide` 恒 `BOTH` |
| 现货 OCO | 不适用 | `NotSupportedException` |
| 现货 / HIP-3 永续 / 金库 / TWAP | 不做 | 白名单只含 HL 主 perp dex 的币种 |
| 账户抽象非 `default` / `disabled` | 只读 | 下单拒绝（R6） |

**符号白名单（fail-closed）**：策略与止损触发价来自币安行情（`TradeExecutor` 入口 `ToBinanceFormat`），HL 侧必须保证是**同一资产**。

- 白名单 = HL `meta.universe`（未下架）∩ 币安 U 本位永续列表，并做**价格比对**：HL 中间价与币安标记价相差超过 2% 视为“同名不同物 / 单位不同”而排除（防止 `kPEPE` ↔ `1000PEPEUSDT` 这类单位换算错误）；v1 不做 `1000X` ↔ `kX` 的自动换算，只放行通过比对的符号，具体清单在 S0-3 实测生成并入档。
- 不在白名单内的符号下单直接拒绝，给出中文原因。

### 4.9 界面改动面

- 设置 / 凭证页：场所选择；HL 凭证区块与引导文案。Hyperliquid 与 OKX 一样直接出现在场所下拉里（2026-12-05 晚起没有功能开关），模式是「实盘合约」（主网）与「合约测试网」，凭证区块换成「主账户地址 + Agent 私钥」表单（「验证并保存」联网核对，失败原因原样展示），「各模式密钥状态」里主网与测试网各一行；实盘风险提示按场所给出（HL 说 Agent 钱包的能力边界，而不是 API Key 权限），凭证引导按当前模式点明网络（`app.hyperliquid.xyz` / `app.hyperliquid-testnet.xyz`，Agent 的批准按网络分开）；USDC 按 1:1 记为 USDT、不支持追踪止损写在环境说明里；Agent 钱包的引导文案要求**先给 Agent 起名再批准**，保存时没查到的报错也这样提示。
- 交易台 / 策略运行页签：环境显示名随 `TradingEnvironment`（“Hyperliquid 实盘永续”）；确认弹窗已使用环境显示名（`TradeConfirmationService.cs:68`），会自动带出场所。
- 资产总览：HL 只读来源（S0-3，沿用 E2 的来源接入方式）。
- 不新增页面。

### 4.10 不做（v1）

HL 现货交易、HIP-3 永续、金库 / 子账户下单、TWAP、原生追踪止损、WebSocket 下单与用户事件推送、`expiresAfter`（被拒时消耗 5 倍地址额度）、`scheduleCancel`（见第三节）、任何提现 / 转账 / 批准类调用——适配器不引用库中的 `WithdrawAsync` / `TransferUsdAsync` / `ApproveAgentAsync` / `ApproveBuilderFeeAsync`，并用一条架构测试（扫描适配器源码）固化。

### 4.11 S0-2 改动面汇总（预估）

| 层 | 内容 |
|---|---|
| Trading | 新增 `TradingVenue`、`TradingEnvironment`；`IExchangeClient.SupportsTrailingStop`；`IExchangeClientFactory` 扩展 |
| App.Services（安全链内） | `TradeExecutor`、`EmergencyStopService`、`ExchangeConditionOrderService`、`TradingEnvironmentKeys`（**C1~C3**） |
| App.Services（其余） | `TradingEnvironmentService`、`CacheKeys`、`TradingRepositoryBase`、`TradingDataService`、`RoutingExchangeClient`、`BinanceExchangeClientFactory`、DI 装配、`StrategyEngine`、`CryptoPortfolioService`、`PortfolioService`、`BinanceUserDataStreamService`、`UserSetting` |
| App | `TradingDeskPageViewModel`、`TradeMonitorViewModel`、`SettingsPageViewModel`、`ApiKeyConfigViewModel`、`TradeConfirmationService`、`AssetSelectionPageViewModel` |
| 测试 | 引用 `TradingMode` 的 15 个测试文件按需调整；新增金标与特征化测试 |

### 4.12 后续衔接：雷达一键对冲（E5，只记录约束，不实施）

2026-11-30 用户确认了「雷达监测到机会后应能一键交易」的目标档位：**双腿对冲一键执行（币安 + Hyperliquid）**（决策 D10），排在 E4 之后。雷达机会天然是两条腿（跨所资金费率差：一边做多、一边做空；期现基差：现货 + 永续），而应用目前一次只有一个当前交易环境，所以它必须建立在本设计的场所维度之上。**在 E4 落地并经确认之前，雷达保持只读**，页面不出现任何下单或“预填标的”的入口——只做其中一条腿就是没有对冲的方向性仓位，预填会让人误以为单边操作等于套利。

本设计在 S0-2 起需要为 E5 保留的几点（只约束设计，**不新增任何 E5 代码**）：

- **同一次操作要能同时访问两个环境。** `TradingEnvironment` 是“当前环境”的单一身份，安全链（C1 确认期间的环境切换守卫、C3 对账重置、C5 缓存键）都以它为准；双腿的两条腿分别落在 `(Binance, LiveFutures)` 与 `(Hyperliquid, LiveFutures)`。建议 C4 的路由与工厂不要假定“只有当前环境这一个入口”，要能按**显式的环境参数**取到对应客户端。
- **单腿成交后的回滚是 E5 自己的专项设计**：一条腿成交、另一条腿被拒 / 超时 / 部分成交时，是平掉已成交的腿、重试，还是交给用户处理，涉及 `TradeExecutor` 的风控与批准链，**逐项确认后才动**，本设计不预设答案。
- **紧急停止与“全部平仓”要同时覆盖两个场所**，且任一场所失败不得阻止另一场所执行（逐项隔离）。
- 保证金 / 余额、两侧名义本金对齐、杠杆与强平距离沿用雷达成本模型（`ArbitrageCostModel`）里的假设，但下单前必须用实时账户数据**重新校验**，不使用扫描时的快照。

E5 的完整生命周期（预检、开仓回滚状态机、持有监控、资金费记账、退出与复盘）与对应的资金安全链接缝（H1~H8）见 [`arbitrage-hedge-loop.md`](arbitrage-hedge-loop.md)（**待确认，未改代码**）；上面四条约束在那里落实。其中 H6（路由与工厂按显式环境参数取客户端）是对本设计 C4 的验收补充，属于 E4 的前置，不是 E5 新增。

---

## 五、资金安全链：逐项改动清单

### 5.1 需要你单独确认的改动

| 编号 | 位置 | 改动 | 币安路径影响 | 必要性 |
|---|---|---|---|---|
| C1 | `TradeExecutor`（`:446` `:535` `:600-614`）、`EmergencyStopService`（`:97` `:115` `:142`） | 环境快照与“确认 / 平仓期间环境被切换”守卫，由比较 `TradingMode` 改为比较 `TradingEnvironment`（含场所），文案同步 | 同一场所内等价；保留 `TradeExecutorResilienceTest.cs:358-367` 并新增“场所切换”用例 | **必须**——否则“币安合约 → HL 合约”的切换发现不了。**✅ 2026-12-05 晚落地**：`TradeExecutor` 下单确认复检与 `ExecuteEmergencyCloseAsync(expectedEnvironment)`、`EmergencyStopService` 入口快照与完成日志都比较 / 记录 `TradingEnvironment`，拒单文案显示环境名（如「Binance 实盘合约 → Hyperliquid 实盘永续」）；用例：确认期间与紧急平仓中途各覆盖「换模式」与「同模式换场所（OKX / HL 主网 / HL 测试网）」，另有环境不变时不误拒的两个对照用例（改回只比较模式时，4 个场所切换用例会失败） |
| C2 | `TradingEnvironmentKeys` | 删除 `FromMode` 的 `_ => LiveSpot` 默认分支，按 `TradingEnvironment` 穷举，未知组合抛错 | 4 个键字符串不变（金标测试） | **必须** |
| C3 | `ExchangeConditionOrderService`（`:71` `:546`） | 订阅 `EnvironmentChanged`（场所切换同样清 `_liveOrderIds` 并对账）；`MC` 前缀识别不改 | 不变 | **必须** |
| C4 | `RoutingExchangeClient`、`IExchangeClientFactory`、DI 装配 | 路由键改为 `TradingEnvironment`；工厂加 `Venue` / `SupportedModes` | 路由结果与快照语义不变 | **必须** |
| C5 | `TradingRepositoryBase:26`、`TradingDataService:43`、`CacheKeys:65`、`CryptoPortfolioService:44` | 环境键 / 缓存键由 `TradingEnvironment` 推导 | 字符串不变（金标测试） | **必须** |
| C6 | `IExchangeClient`、`StrategyEngine` / 条件单创建处 | 追加 `bool SupportsTrailingStop => true;`；HL 返回 `false`，追踪止损在创建 / 激活与下单侧双层拒绝 | 币安恒为 `true`，行为不变 | 必须（否则 HL 上追踪止损“保护从未上链”） |
| C7 | `StrategyEngine:395`、`TradeConfirmationService`、`PortfolioService`、各 ViewModel | 随 API 替换的机械改动：语义判断改 `.Mode`，展示改显示名 | 不变 | 编译强制 |
| C8 | `TradingDataService.ReconcileOpenPositionAsync`（S0-1 发现，S0-2 前置） | 仅把方法改为 `virtual`（可见性变更，行为不变；同类方法如 `UpdateStrategyLastTriggeredAtAsync` 已是 `virtual`），使“对账发现差异后写库”这条路径可被测试 | 无 | **✅ 已确认并完成（`1e2e3b8`）**——S0-1 唯一未覆盖的对账写库路径，已补 10 个用例 |

### 5.2 不改代码，但需要你知悉

| 项 | 说明 |
|---|---|
| `RiskManager` 资金费率守卫 | 继续用币安 `premiumIndex`（8 小时结算窗口）。对 HL（每小时结算）只是**近似**：既可能因币安数据多拒，也可能漏掉 HL 自己的结算窗口。该守卫只作用于合约开仓、是最软的一道闸（行情失败即放行，`:302-313`），减仓与保护单不受影响。v1 接受并记录为已知局限，不改 `RiskManager` |
| `OrderStateSyncService` / `PositionReconciliationService` / `PendingOrderTimeoutService` / `LiquidationRiskEvaluator` | 零代码改动；靠适配器守住契约（状态词汇、异常形状、`ClientOrderId` 可逆）；S0-1 先补特征化测试 |
| `TradeExecutor.cs:806` | `is BinanceExchangeClient` 的手续费补查不改；HL 适配器在 `PlaceOrderAsync` 内部补查 `userFills`，返回值自洽 |
| 紧急停止 | 逻辑不变；HL 环境下 `CloseAllPositionsAsync` 逐仓平仓走同一条 IOC 限价路径；**不引入 `scheduleCancel`** |
| 风险档案默认值 | HL 环境是新分区，首次使用代码默认 `RiskConfig`；原计划 S2 前与你确认一套保守默认值，主网开放时这一项没有做，分区从代码默认值起步 |
| 币安凭证存储 | 一字不动（含上述强度偏弱的问题） |

---

## 六、测试与回滚

**测试**

- **适配器契约测试**：同一套 `IExchangeClient` 契约用例，对币安假客户端与 HL 适配器各跑一遍；HL 侧用本地假服务器（`HyperLiquidEnvironment.CreateCustom` 指向本地 HTTP 监听）。覆盖：超时后按 cid 回查而不重发；`unknownOid` 抛异常；异常形状（传输失败 vs 业务拒单）；状态归一表逐值；符号映射与白名单；价格 / 数量取整与 $10 预检；市价 → IOC 价格带；**请求体不含 builder 字段**；条件单 `reduceOnly`；cloid 往返；适配器不含任何提现 / 转账调用（架构测试）。
- **金标回归**：`TradingEnvironmentKeys` 四个字符串、币安账户缓存键、旧 `UserSetting.json`（无 `CryptoTradingVenue`）反序列化为 Binance、凭证文件字节不变。
- **编译强制**：旧 API 删除后全量编译通过。
- 凭证存储测试走假 `ISecureSettingsStore`，**不碰系统钥匙串与真实 AppData**。

**回滚**

- S0：币安行为不变，可单独回滚。
- S1 / S2：功能开关已于 2026-12-05 晚删除，没有运行时开关；回滚 = 回退提交（或把 `TradingEnvironmentKeys.IsSupported` 与 `HyperliquidExchangeClientFactory.SupportedModes` 收回到只含 `FuturesTestnet`）。HL 分区数据（`crypto-hyperliquid-live-futures` / `crypto-hyperliquid-futures-testnet`）与 `hyperliquid.bin` 里的凭证都保留不删。用户侧的紧急退路与币安 / OKX 相同：紧急停止 / 全部平仓，以及在 Hyperliquid 网页撤销 Agent 钱包（Agent 只能下单、撤单、调杠杆，撤销后应用立刻失去下单能力）。
- 降级到旧版：旧版忽略未知字段 `CryptoTradingVenue`，按 `CryptoTradingMode` 在**币安**同模式环境启动（旧版不认识场所）；HL 分区与 HL 凭证旧版都不读取；是否自动启动监控以现有行为为准，不因本改动变化。

---

## 七、风险清单

| 编号 | 风险 | 触发 | 后果 | 处置 |
|---|---|---|---|---|
| R1 | builder fee 默认 1 bp | 使用库默认选项 | 每单向库作者付费，并尝试用钱包私钥批准 | REST / Socket 选项均置 0，断言测试，升级库时复测 |
| R2 | 市价单默认 5% 滑点 | 用库的市价 helper | 劣价成交 | 自构 IOC 限价单，滑点带 0.3% |
| R3 | cloid 仅 16 字节 | HL 放不下现有 ID | 孤儿条件单识别失效 / 幂等失效 | 4.6 |
| R4 | USDC ≠ USDT | 稳定币脱锚 | 风控口径偏差 | D3；E1 脱锚雷达告警 |
| R5 | 币安价格驱动 HL 执行 | 策略 / 止损触发价基于币安价 | 两所基差（平时通常较小，极端行情会放大） | v1 接受并标注；HL 条件单直接挂在 HL，触发在 HL 侧，不依赖应用在线 |
| R6 | 账户抽象非标准 | 用户账户为统一账户 / 组合保证金（Hyperliquid 新账户默认即统一账户，首次接入多半触发） | 余额口径变化，风控读错 | 检测，非 `default` / `disabled` 只读；拒绝文案与连接页提示都指引到 Account Type → Manual |
| R7 | 地址级请求额度耗尽 | 小账户长期频繁撤改单 | 紧急平仓被限速到 1 次 / 10 秒 | 不做撤改单式追踪止损；监控 `userRateLimit`，低于 10% 告警 |
| R8 | Agent 私钥失陷 | 恶意软件 / 设备失窃 | 攻击者可用账户权益下单 / 撤单 / 改杠杆（可能经对敲转移权益），不能直接提现 | OS 级安全存储；专用小额账户或子账户；保存时拒绝主钱包私钥 |
| R9 | Agent 被修剪 / 复用 | 重复注册匿名 Agent；复用已注销地址 | 订单被拒；旧签名可重放 | 引导生成命名 Agent、不复用；UI 提示到期（⚠ `extraAgents` 是否可查到期，S1 实测） |
| R10 | 测试网前置 | 水龙头要求主网有过存款 | 无存款无法做 S1 真实验证 | 用户侧前置；否则 S1 只能用假服务器（不等价于真实验证） |
| R11 | 资金费率守卫口径 | 币安 8 小时 vs HL 每小时 | 近似判断 | 5.2 |
| R12 | 保证金模式 | `updateLeverage` 必须带 `isCross`；部分资产只允许逐仓 | 全仓默认可能被拒，或放大爆仓范围 | 默认逐仓（D5） |
| R13 | 对账服务无测试 | 适配器字段细节错误静默影响对账 | 未知 | 已缓解：S0-1 与 C8 已补（“不动手”与“写库”两条路径均有特征化测试） |
| R14 | 库元数据每小时刷新 | HL 调整精度 / 新上市 | 下单被 HL 明确拒绝（可见失败，不会静默错单） | 接受；拒单原因原样展示。已核对缓存按环境名分区，无需设防 |
| R15 | 手续费口径 | HL 下单应答无费用 | 手续费记 0，盈亏偏乐观 | 适配器补查 `userFills` |
| R16 | $10 下限 | 小仓位止损单 | 保护单被拒 | 下单前预检；⚠ reduce-only 是否豁免，S1 实测 |

---

## 八、DEX 现货交易提案：可行性评估（只评估，不实施）

目标（方案原文）：报价 → 预检 → 模拟 → 用户钱包签名。

| 选项 | 内容 | 评估 |
|---|---|---|
| **A 应用内签名**（WalletConnect） | 应用作为 dApp，经 WalletConnect v2 向用户手机钱包发 `eth_sendTransaction` / Solana 签名请求 | **不推荐**。① .NET 生态：旧 `WalletConnectSharp` 已归档；Reown 的 `Reown.Sign`（1.7.1，兼容 net10）仍在维护，但 WalletKit 面向钱包端、AppKit 仅 Unity；② 依赖 Reown Project ID 与托管 relay（新的云依赖与限流 / 可用性风险），`Reown.Sign` 的许可是自带 `LICENSE.md` 的 Community License（GitHub 未识别为 SPDX 许可，采用前须读条款）；③ 要自建：聚合器 calldata / Solana 交易构造、ERC-20 授权（allowance / Permit2）、`eth_call` 模拟、RPC（公共 RPC 限流与可靠性）、gas / nonce、回执跟踪、失败对账、EVM 与 Solana 两套 namespace；④ 安全面：第三方 API 返回的 calldata 必须解码核对（目标合约白名单、收款人 = 用户、最小到手量），并要应对蜜罐 / 税币。本质是与 `TradeExecutor` 并行的**第二条资金路径**，需自带风控 / 确认 / 审计，与本应用定位不匹配 |
| **B 提案卡片 + 只读预检 + 外部 DEX 深链接** | 在链上代币页生成“兑换提案”卡片：参考价（E2 的选池逻辑）、流动性与价格冲击估算、预检（E1：GoPlus 蜜罐 / 税率 / 持仓集中度 / LP 锁仓；E2：脱锚；原定的危险授权检查已随风险体检移除）、与 CEX 参考价偏离（E1 雷达口径）、建议最大滑点；按钮 = 在外部 DEX 打开（预填代币与数量），由用户**自己的钱包**签名 | **推荐的最小方案**。应用不接触私钥、不构造交易、不签名、不广播、不连 RPC；`TradeExecutor` / 风控 / 批准 / 紧急停止完全不涉及（链上代币在这些路径上仍 fail-closed，E2 已落实）；复用 E1 / E2 的全部数据源；规模小（一个预检聚合服务 + 一个提案卡片 + 链接构造）。局限：价格冲击为估算（EVM 报价聚合器多需 Key，不引入）；深链接预填能力需实测——Uniswap 文档给出 `#/swap?field=input&value=…&inputCurrency=…`，**未见文档化的 `chain` 参数**，非以太坊主网链需实测；Solana 可用 Jupiter（swap API 无 Key 限速 0.5 RPS，免费 Key 1 RPS）。无法预填时降级为“复制参数 + 打开交易对页面”。链接主机固定白名单（`app.uniswap.org`、`jup.ag`），代币地址以校验和格式展示并与选池结果一致 |
| **C 不做** | — | 可行；放弃“从提案到成交”的最后一步，保留现有只读预检能力 |

建议 **B**，且它与场所维度**无依赖**，可在 S0–S2 之前或之后独立排期（D6）。

---

## 九、对路线图的修订（D1、D6 已确认，已写入路线图 v1.7）

- E4 前置：由「M4a-1 完成 + 专项设计经确认」改为「本设计 S0 完成 + 专项设计经确认」（D1 已确认）；M4a-1 里“`IExchangeClient` 收敛”保留为 M4a-2 的前置，两条线通过“适配器遵循现有契约、将来能力标志以追加方式引入”衔接。
- S0-2 补完 M4a-1 中残留的品牌耦合（显示名、环境键），届时在路线图里拆开标注 M4a-1 的两项。
- `docs/roadmap.md` 已更新到 v1.8：E4 前置改为「S0 完成」，状态为“S0-1 已完成（含 C8 与 F1 修复），其余待确认”；DEX 提案按 D6 记入（预检卡片 + 外部深链接，排期待定，暂不实施）。

---

## 十、待确认的决策

**已确认**：D1（E4 前置改为「S0 完成」）、D6（选 B，只记入路线图、稍后排期）、D10（雷达一键交易定为双腿对冲一键执行，排在 E4 之后，见 4.12；这只是方向，**不等于放行 S0-2**）；当前只放行 S0-1。其余 D2~D5、D7~D9 默认取推荐值，你只需要改动与推荐不同的几条；**C1~C7（第五节）不适用“默认”，每一项都要明确确认**（C8 已确认并完成）。

| 编号 | 决策 | 推荐 | 备选 |
|---|---|---|---|
| D1 ✅ | E4 前置条件 | 改为「S0 完成」（**已确认**） | 仍等 M4a-1 全部完成（HL 工作推迟到 A 股模拟盘之后） |
| D2 | 场所表达 | 正交 `TradingVenue` + `TradingEnvironment` 值对象，编译强制复核（Y1） | Y2：保留 `CurrentMode`、另加 `CurrentVenue`（改动更小，漏一处即静默错误）；X：新增 `TradingMode` 成员（不推荐） |
| D3 | 报价币种 | USDC ≈ USDT（1:1，仅改文案） | 引入 `QuoteAsset`（改动面大，全在安全链内） |
| D4 | HL 范围 | 仅主 perp dex 永续（单向、IOC 市价、触发单、限价、PostOnly） | 追加现货 / HIP-3 / 金库（另立专项） |
| D5 | 保证金模式 | 逐仓 | 全仓 |
| D6 ✅ | DEX 提案 | B：预检卡片 + 外部深链接（**已确认**：只记入路线图，稍后排期） | A：应用内签名；C：不做 |
| D7 | HL 凭证存储 | `SecureSettingsStore`（OS 级） | 并入 `trading-credentials.dat` |
| D8 | S0-3 HL 只读（仅地址） | 做 | 不做 |
| D9 ✅ | 节奏 | 先 S0；S1、S2 各自再确认（**S1 已于 2026-12-05 确认并实施；同日晚你要求 Hyperliquid 与币安一样模拟 / 真实并列开放，主网（S2）随之开放、功能开关删除**——S2 原计划的保守风险档案、前 N 笔强制人工确认、`userRateLimit` 监控三项未做） | S0 + S1 一并推进 |
| D10 ✅ | 雷达一键交易的范围 | 双腿对冲一键执行（币安 + Hyperliquid，路线图 E5），排在 E4 之后；此前雷达保持只读（**已确认**，2026-11-30） | 引导跳转（预填标的）；币安单腿快速下单；保持只读 |

---

## 附：证据来源

- HL 官方文档（2026-11-30 读取）：[Exchange endpoint](https://hyperliquid.gitbook.io/hyperliquid-docs/for-developers/api/exchange-endpoint)、[Info endpoint](https://hyperliquid.gitbook.io/hyperliquid-docs/for-developers/api/info-endpoint)、[Perpetuals](https://hyperliquid.gitbook.io/hyperliquid-docs/for-developers/api/info-endpoint/perpetuals)、[Rate limits](https://hyperliquid.gitbook.io/hyperliquid-docs/for-developers/api/rate-limits-and-user-limits)、[Nonces and API wallets](https://hyperliquid.gitbook.io/hyperliquid-docs/for-developers/api/nonces-and-api-wallets)、[Testnet faucet](https://hyperliquid.gitbook.io/hyperliquid-docs/onboarding/testnet-faucet)。
- HyperLiquid.Net 5.12.0 源码（JKorf/HyperLiquid.Net，MIT）：`Objects/Options/HyperLiquidRestOptions.cs`、`Clients/BaseApi/Rest/HyperLiquidRestClientApiTrading.cs`、`Utils/HyperLiquidUtils.cs`、`HyperLiquidAuthenticationProvider.cs`。
- 本地代码（HEAD `61a57f5`）：文中给出的 `文件:行号`。
