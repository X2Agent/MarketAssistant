# OKX 交易场所接入（合约，E4 延伸）

> **已实施，存档备查**
> 本文是当时的设计稿与决策记录，含已过时的状态描述（如「待确认」「未改代码」「功能开关」）。
> **当前实现以 [`trading.md`](../trading.md) 为准。**
> 本文只用于追溯「为什么这样设计」，不要据此改代码，也不再更新。

---

## 一、为什么做

套利雷达在 2026-12-02 把数据源从 Bybit 换成 OKX（Bybit 在本机持续 403）。雷达现在会产出含 **OKX 腿**的资金费类机会，而应用只有币安交易适配——含 OKX 腿的机会只能观察、不能执行。补齐适配才能让"发现 → 执行"闭环成立。

---

## 二、币安与 OKX 的语义差异（已核实，决定适配器写法）

| 维度 | 币安 | OKX | 对应用的影响 |
|---|---|---|---|
| 客户端订单 ID | `clientOrderId`，上限 **36** 字符 | `clOrdId`，上限 **32** 字符，字符集受限 | **现有条件单 ID 会超限**（见第三节，属资金安全链） |
| 条件单 | `STOP_MARKET` / `TAKE_PROFIT_MARKET` 自带 `stopPrice` | **独立的 `order-algo` 接口族**（`ordType=conditional` + `slTriggerPx` / `tpTriggerPx`，触发价与委托价分离），不能发到常规下单接口 | 不能直接复用类型映射表；需在适配器内转换并换一套接口（见第八节） |
| 数量单位 | 币（`quantity`） | **张**（`sz` / `pos` / `accFillSz` / `lotSz`），一张 = 面值 × 乘数 个币 | 应用全程按币数记账，换算必须在适配器边界做（见第八节） |
| 持仓方向 | 单向 `BOTH` / 双向 `LONG`·`SHORT` | `posSide=net`（净持仓）或 `long`·`short` | 净持仓模式下 `PositionAmt` 正负表达多空，与现有 `ExchangePosition` 语义可对齐 |
| 现货 OCO | `orderList/oco`（两腿锁定同一份余额，撤一即撤全部） | **没有 OCO** | 这也是本次只做合约的原因之一 |
| 强平价 | `liquidationPrice` | `liqPx`，净持仓模式下**可能为空** | 缺失按 0 处理（与 HL 适配器同口径），调用方据此跳过距离计算 |
| 追踪止损 | `TRAILING_STOP_MARKET` | 有 `move_stop`（移动止损），语义不同 | v1 **不支持**，能力闸门返回 `false` |
| 错误表达 | HTTP 4xx + `code` 负值 | **HTTP 200 + `code` 非 "0"**（`sCode` 在批量里逐单给） | 适配器必须在边界把 `code` 转成异常，不能当成成功 |
| 模拟盘 | `demo-api` / `demo-fapi` 独立域名 | **同一域名 + `x-simulated-trading: 1` 请求头** | 两个 `TradingMode` 走同一基址，靠请求头区分；漏掉请求头就是真钱下单 |

---

## 三、资金安全链：`clOrdId` 32 字符上限（必须先解决）

**现状**：`TradeExecutor.BuildConditionOrderClientOrderId` 生成 `"MC" + strategyId + "S"|"T"`。
- `strategy.Id` 默认是 `Guid.NewGuid().ToString("N")` = **32 字符**（`TradingStrategy.cs:12`）。
- 合计 `2 + 32 + 1 = 35` 字符，代码注释写明「币安上限 36 字符：…双腿也不会超限」。
- **OKX 上限 32**，35 > 32 → 直接拒单。

**后果的严重性**：条件单是交易所侧止损止盈。挂不上的表现是「策略看起来有止损、实际没有」——这与既有约定「订单类型必须是显式映射」属于同一类静默亏损缺陷。

**为什么不能截断**：`ExchangeConditionOrderService.ParseClientOrderId` 与 `OrderStateSyncService` 的对账都**按 `ClientOrderId` 精确匹配**来归因策略与腿。截断会让不同策略的单碰撞到同一个 ID，对账把 A 策略的挂单记到 B 策略上，撤单也可能撤错。

**候选方案**（需确认后实施）：

| 方案 | 做法 | 优点 | 代价 |
|---|---|---|---|
| A 稳定短哈希 | `"MC"` + 策略 ID 的 16 位稳定哈希 + 腿后缀 = 19 字符 | 两场所都够；长度固定 | 不可逆，需维护「短 ID → strategyId」映射（内存字典 + 启动时由策略表重建） |
| B 场所自适应长度 | `IExchangeClient.MaxClientOrderIdLength`；OKX 用短 ID、币安保持现有 | 币安侧零变化、旧挂单仍可对账 | 两场所 ID 规则不同，对账要按场所分支 |
| C 缩短策略 ID | 新建策略改用更短的主键 | 一劳永逸 | **需要迁移既有策略**，风险最高，不推荐 |

**已采用 B**：`IExchangeClient.ClientOrderIdMaxLength`（币安 36 / OKX 32），
`BuildConditionOrderClientOrderId(strategyId, leg, maxLength)` 超限时改用 `ShortStrategyToken`（SHA-256 前 8 字节的 16 位 hex）。

**短标识不可逆带来的对账约束（关键）**：`ParseClientOrderId` 增加了可选的候选策略集合参数，
按「正向计算候选策略的短标识」来匹配——不能反解。
并且当 token 匹配不到任何候选时，**必须返回 token 本身而不是 null**：
孤儿单清理正依赖这个语义（策略已删除 → 不在候选里 → 返回 token → 不在 protectiveIds → 撤单）。
早期实现返回 null 会让孤儿单被当成「非本应用的单」漏撤，保护性挂单永久留在交易所。

推荐 **B**：币安完全不动的价值很高（存量挂单、既有对账逻辑、金标测试全部保持），OKX 侧用 A 的短哈希。

---

## 四、为什么只做合约

1. 套利的两条腿都是永续合约，合约覆盖就能让雷达机会可执行。
2. **OKX 没有现货 OCO**：币安现货双腿必须打包单个 OCO（两张独立全量卖单的第二张必然因余额被锁而拒单）。OKX 侧要等价实现得自己撤兄弟腿，与"交易所侧保护优先"的既有原则冲突，需要单独设计。
3. 合约双腿本来就是 reduceOnly 条件单 + 客户端撤兄弟腿，与 OKX 语义一致。

---

## 五、分步实施

```mermaid
flowchart LR
  S1["S1 场所维度<br/>行为不变"] --> S2["S2 环境服务改二元组"]
  S2 --> S3["S3 删默认分支"]
  S3 --> S4["S4 工厂与路由"]
  S4 --> S5["S5 OKX 只读"]
  S5 --> S6["S6 clOrdId 方案"]
  S6 --> S7["S7 OKX 合约下单"]
  S7 --> S8["S8 UI 与凭证"]
```

| 步骤 | 内容 | 触及资金安全链 | 状态 |
|---|---|---|---|
| S1 | 新增 `TradingVenue` 与 `TradingEnvironment`，`TradingMode` 数值不动 | 否 | ✅ 已完成 |
| S2 | `TradingEnvironmentService` 改二元组（删旧 API 让编译器列调用点） | 是（守卫语义） | ✅ 已完成 |
| S3 | `TradingEnvironmentKeys.From` 删默认分支，未知组合抛错 | **是（最危险）** | ✅ 已完成 |
| S4 | `IExchangeClientFactory` 加 `Venue` / `SupportedModes`；路由按 `TradingEnvironment` | 是（路由） | ✅ 已完成 |
| S5 | OKX 只读适配器（余额 / 持仓 / 订单，不下单） | 否 | ✅ 已完成 |
| S6 | `clOrdId` 短标识方案（第三节方案 B） | **是（对账归因）** | ✅ 已完成 |
| S7 | OKX 合约下单、条件单、`posSide=net`、模拟盘请求头 | **是（下单）** | ✅ 已完成 |
| S8 | `ApiKeyConfigViewModel` 场所选择、凭证按 (Venue, Mode) 存 | 否 | ✅ 已完成 |

**每一步结束时**：`dotnet build` 0 错误；`TradingEnvironmentContractTest` 的 4 个环境 key + 4 个枚举数值断言必须保持绿。

### 实施中发现并修正的三个问题

1. **环境分区键会撞**：第一版 `From` 没写 OKX 分支（OKX 合约直接抛错）；补上后又发现必须用 `crypto-okx-live-futures` 这种**带场所名**的键，否则 OKX 的 `LiveFutures` 与币安的 `crypto-live-futures` 共用分区，两个交易所的策略/持仓/交易记录会写进同一张分区。
2. **凭证会互相覆盖**：`ITradingCredentialStore` 原本按 `TradingMode` 存。两家的合约实盘都是 `LiveFutures` → 切到 OKX 会拿币安密钥下单。已改为 `(Venue, Mode)` 二元组；旧凭证文件（纯模式数值键）按币安解释，升级不丢密钥。
3. **币安用户数据流会在切到 OKX 后继续跑**：它订阅环境事件并重启。已改为「非币安场所时停止」，否则「已切到 OKX」会变成「仍在监听币安账户」。

---

## 六、验收标准

- 币安四个环境的**分区键字符串与枚举数值完全不变**（`TradingEnvironmentContractTest` 锁定）。
- `TradingEnvironmentKeys.From` 对未知组合抛错，不再静默落进币安现货分区。
- OKX 只读链路能取到余额、持仓、挂单，且凭证与签名可验证。
- OKX 合约下单（含条件单）在模拟盘（`x-simulated-trading: 1`）跑通。**尚未实跑**：冒烟测试已就绪，用法与待验证项见 [`trading.md`](../trading.md) 第十节。
- 条件单 ID 在两个场所都不超限，且对账能正确归因到策略与腿。
- 含 OKX 腿的资金费机会从"仅观察"变为可执行。

## 七、不做（v1）

- OKX 现货、现货 OCO、现货 Demo。
- OKX 移动止损（`move_stop`）——能力闸门返回 `false`（两道闸门见第八节）。
- 跨场所保证金合并与资金划转。
- 为 OKX 单独建交易表分区以外的任何迁移（新增环境键即新分区，零迁移）。

---

## 八、代码评审后的修正（2026-12-02）

首版 S7 落地后做了一次评审，发现几处"能编译、能通过协议层单测、但上实盘会静默出错"的缺陷，修正如下。

### 8.1 数量单位：张 ↔ 币（资金安全）

OKX 永续的 `sz`（委托量）、`pos`（持仓）、`accFillSz`（成交量）、`lotSz`（步长）都按**张**计，一张 = `ctVal × ctMult` 个币
（BTC-USDT-SWAP 一张 0.01 币，PEPE-USDT-SWAP 一张 1000 万币）。首版把应用的币数直接当 `sz` 发出、把 `pos` / `accFillSz` 直接当币数读回，
BTC 的数量差 100 倍、PEPE 差 1000 万倍，风控、对账与仓位展示全部失真，却没有任何报错。

- 换算只在 `OkxAccountService` 边界做：出站币数 → 张数（向下取整到 `lotSz`，宁可少下不可超量），入站张数 → 币数。
- 合约规格（`ctVal` / `ctMult` / `lotSz`）来自公共行情的 `instruments`，**内存缓存 1 小时**（`CacheKeys.OkxSwapInstruments`），是交易所事实，不落库、不新增表。
- 折算后不足一个步长、或 OKX 没有该合约：本地明确拒绝（`FriendlyException`，订单尚未发出），不发 `sz=0` 的单让交易所报晦涩的错。
- 不做本地最小下单量校验：`minSz` 由交易所校验，与币安适配器"只做步长取整"同口径。

### 8.2 止损 / 止盈走 `order-algo`

首版把止损止盈当作常规下单的一种 `ordType=conditional` 发到 `/api/v5/trade/order`，OKX 会拒绝——保护单永远挂不上，而策略看起来有保护。现在：

| 动作 | 接口 |
|---|---|
| 挂止损 / 止盈 | `POST /api/v5/trade/order-algo`（一张只带一条腿；`slTriggerPxType` / `tpTriggerPxType` = `mark`，委托价 `-1` 即市价；`reduceOnly` 是 JSON 布尔） |
| 查条件单 | `GET /api/v5/trade/order-algo?algoId=`（已触发的以子订单为准：成交量、均价、手续费都在子订单上） |
| 撤条件单 | `POST /api/v5/trade/cancel-algos`（请求体是**数组**） |
| 条件单列表 | `GET /api/v5/trade/orders-algo-pending?ordType=conditional&instType=SWAP`，与 `orders-pending` 合并 |

- 订单 ID 用 **`-algoId`**（负数）与常规单区分，与币安合约 algo 单同一约定；下游的 `ExchangeConditionOrderService`、`OrderStateSyncService` 按 ID 符号分流，无需知道交易所差异。
- 状态词汇不同：`order_failed`（触发后子单下不出去）映射为 `REJECTED`，否则交易记录会永远停在待成交；`effective`（已触发）按待成交继续跟踪，直到能读到子订单成交。
- 类型映射：止盈腿映射为 `TAKE_PROFIT_MARKET`（界面与对账按类型区分止损 / 止盈）。
- 写请求（下单、撤单、挂条件单、撤条件单）一律先看 `data[0].sCode`：外层 `code` 为 "0" 时拒绝原因也可能只在逐单码里，只看外层会把"撤单失败"当成成功。

### 8.3 异常形状是资金安全契约

`TradeExecutor` 靠异常形状判定订单是否落地：**无内层异常的 `FriendlyException` = 明确被拒**（记 REJECTED）；其余异常 = 状态未知，先按客户订单 ID 回查，回查失败则冻结该交易对，等人工对账。

- 业务拒绝（`sCode`、4xx）抛 `OkxApiException`，它继承 `FriendlyException` 且不带内层异常。
- 服务端故障（5xx、408）抛 `HttpRequestException`——请求可能已经落地，必须回查而不能记为被拒。
- 首版 `OkxApiException` 不是 `FriendlyException`：OKX 的明确拒单（保证金不足、参数错误等）会被当成"状态未知"走回查，回查再失败就冻结交易对。
- 外层 `code` 非 "0" 但 `data` 为空（如 "请求过于频繁"）时，先报外层 `code` / `msg`，不再落到晦涩的 "缺少 data"。

### 8.4 签名请求不自动重发

公共行情与交易共用一个 `"Okx"` HttpClient 时，标准弹性管道会对 POST 自动重试，而下单不是幂等的（重发可能重复下单）。现在拆成两个客户端：
`"Okx"`（公共行情与服务器时间，GET，可重试）与 `"OkxTrading"`（带签名的账户 / 交易请求，`Retry.DisableForUnsafeHttpMethods()`）。

### 8.5 追踪止损的能力闸门（两道）

OKX 不支持交易所侧追踪止损（`SupportsTrailingStop = false`）。仅在 `ExchangeConditionOrderService` 里软跳过是不够的——用户已经以为有保护。

1. **第一道（创建 / 启动处）**：`StrategyConfigViewModel` 在创建 AI 策略（出场方式为追踪止损）与启动 `TrailingStop` / 追踪出场的 AI 策略时，对不支持的场所明确拒绝；激进档预设按场所能力决定是否预选追踪出场。暂停始终允许。
2. **第二道（执行期）**：`ExchangeConditionOrderService` 对遗留策略（如先在币安创建、后切到 OKX）不下交易所侧追踪单，改由客户端评估保护。

`HealthTrackingExchangeClient`（每个环境的客户端外包的那一层，取代了已删除的 `RoutingExchangeClient`）转发 `SupportsTrailingStop`、`ClientOrderIdMaxLength` 与 `PlacementResponseOmitsCommission`——包装层漏转发时，调用方读到的是接口默认值（36、支持追踪止损，币安口径）。

---
