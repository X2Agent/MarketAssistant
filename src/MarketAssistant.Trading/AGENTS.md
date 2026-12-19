# MarketAssistant.Trading — AGENTS.md

共享交易契约层：交易所统一接口、跨层共享模型与稳定 DTO。仅依赖 `Core`，被 `Agents`、`App.Services`、`App` 引用。这里只放稳定契约、轻量模型和持久化对象，**不放交易流程编排、风控实现、持久化、Agent 决策或 UI 逻辑**；运行时能力放 `App.Services/Trading/`（对冲在 `Trading/Hedge/`）或 `App.Services/Agents/Tools/Crypto/`。

## 关键契约

- `IExchangeClient`：获取账户信息、下单、查单、撤单、获取持仓等统一入口；相关 DTO（`ExchangeAccountInfo`、`ExchangeBalance`、`ExchangeOrderResult`、`ExchangePosition`）同文件定义。
- `IExchangeClientFactory`：每个场所一个，声明 `Venue` / `SupportedModes`，产出该模式的客户端（`Create`）、价格源（`CreatePriceFeed`）与订单推送流（`CreateOrderUpdateStream`，默认 `null`），`IsConfigured(mode)` 判定凭证是否已配置。
- `IVenuePriceFeed` / `PriceKind`：行情轴按环境产出价格源并上报连接中断/恢复；`PriceKind`（成交价 `Last` / 盘口中间价 `Mid`）是环境级属性，策略触发条件按它判断。
- `IOrderUpdateStream`：独立于客户端，由工厂产出；没有推送能力的场所返回 `null`，由周期对账兜底。
- **可选能力是窄接口，不进 `IExchangeClient`，使用方用 `as` 探测**：`IExchangeReadiness`（监控启动前校验账户配置）、`IInstrumentRules`（步长/最小数量/最小名义，数量以基础币计）、`IFundingIncomeSource`（账户在某合约实际收付的资金费流水）、`IExchangeInstruments`（当前环境 USDT 计价可交易对，供策略创建页加载标的下拉）。缺失时各使用方按 [`docs/trading.md`](../../docs/trading.md) 3.3 的语义降级或拒绝，不在这里提供默认实现。
- `HedgeGroup` / `HedgeLeg` / `HedgePlan` 等对冲模型在本层；状态机、对账与生命周期在 `App.Services/Trading/Hedge/`，不要搬回本层。

## 语义与持久化约束

- `TradingEnvironment(Venue, Mode)` 是完整交易环境身份（`TradingMode` 只表达实盘/测试网/现货/合约语义，不表达交易所）；环境键字符串与枚举数值会落盘，上线后不能改名。`TradingEnvironmentKeys` 只映射受支持组合，未知组合抛错。
- `PositionInfo.IsShort` 表达持仓方向（数量是绝对值），紧急平仓等必须据此决定买卖方向；`ExchangePosition.LiquidationPrice` 缺失为 `0`，调用方不得把 0 当真实强平价。
- `TradeRecord.SlippagePercent` 与 `RealizedPnl` 是绩效统计基础（开仓成交的 `RealizedPnl` 为 0）；`DailyStats.ConsecutiveLosses` 只计已实现盈亏，开仓不参与。
- `RiskConfig` 走 JSON 持久化，**新增字段直接加属性、无需迁移**；`MaxHedgeNotionalPercent` 默认 30、`0 = 不限`，独立于方向性仓位上限、按环境累计。持久化模型上仅供计算/展示的属性不要引入需要迁移的结构变化。
- `TradingStrategy.Environment` 由读取它的仓储按分区填充，不写入策略 JSON；未持久化的新策略为 `null`。对冲腿的订单用 `HedgeOrderTag`（`strategy_id = hedge:{组 ID}`）复用既有风控、幂等下单与成交链路。
- 交易时间字段一律以 UTC ISO 8601 往返读写，展示在客户端转本地；具体写入与读取约定见 `docs/trading.md` 5.3。
- 新增交易运行时能力前先确认它属于契约（模型/接口）还是实现（运行时编排）；实现不要为了“复用”回流进本层。构建与测试命令见根 [`AGENTS.md`](../../AGENTS.md)。
