# 本地存储登记

> **本文职责**：每一张表、每一个本地文件的归类、可否重建、保留期与负责服务；**新增表或文件，先在这里登记，再写代码。**第六节保留 `positions` 账本的长期决策与已知限制。
> 原则写在根 [`AGENTS.md`](../AGENTS.md) 的「数据存储原则」；本文是执行它的登记表。
> 外部事实现取与缓存的约定见 [`architecture.md`](architecture.md) 7.3。

---

## 一、归类

| 归类 | 含义 | 例 |
|---|---|---|
| 自有 | 用户的配置与意图；平台自己产生的决策、产出与审计记录。丢了没有别处可以取回 | 自选、风控参数、AI 报告、订单意图、告警 |
| 聚合 / 派生 | 由自有数据或外部数据算出的统计、评估结果、定期采样、索引 | `signals`、`daily_stats`、`account_snapshots` |
| 受控例外 | 外部事实的本地副本。只有取不回来、或为下单幂等与审计所必需时才允许；与外部不一致时以外部为准 | `trade_records` 的成交字段 |

外部事实（交易所的持仓、余额、订单明细、K 线、资金费，链上的余额、授权、代币价格，汇率）**不在登记表里**：它们不落库，现取并用内存缓存（第五节）。

---

## 二、market.db

路径 `%APPDATA%\MarketAssistant\market.db`。所有持久化服务共用这一个库（`SqliteServiceBase`），各服务自己建自己的表，交易相关的表由 `TradingSchemaInitializer` 建。

### 用户配置与意图

| 表 | 存什么 | 归类 | 保留期 | 负责服务 |
|---|---|---|---|---|
| `favorite_assets` | 自选：代码、市场、加入时间 | 自有 | 不设（用户手动管理） | `FavoriteService` |
| `recent_assets` | 最近浏览 | 自有 | 每个市场最新 10 条 | `AssetHistoryService` |
| `price_alert_rules` | 价格提醒规则与触发状态 | 自有 | 不设（用户手动管理） | `PriceAlertService` |
| `watch_addresses` | 资产总览的监控地址：链、地址、备注。只存地址，余额与价格现取 | 自有 | 不设（用户手动管理） | `PortfolioStore` |
| `risk_config` | 风控参数 JSON，按「环境 + 市场」分键 | 自有 | 不设（每个键一行） | `TradingDataService` |
| `strategies` | 策略定义与运行状态；按既有的 `environment` 列（场所 × 模式的分区键）归属于一个交易环境，各环境的运行时只读写自己的分区，策略对象的 `Environment` 由读取它的仓储填充，不新增列、无迁移 | 自有 | 不设（用户手动删除） | `TradingDataService` |
| `trading_control` | 紧急停止标记，全局单行，跨重启生效 | 自有（资金安全链） | 不设（单行） | `TradingDataService` |

### 决策、产出与审计

| 表 | 存什么 | 归类 | 可否重建 | 保留期 | 负责服务 |
|---|---|---|---|---|---|
| `trade_records` | 订单意图与结果：`clientOrderId` 作主键，下单前先落库；含 AI 理由、策略 ID、手续费、已实现盈亏 | 自有；成交字段是受控例外（第四节） | 否 | 不设（审计流水） | `TradingDataService` |
| `positions` | 本地 FIFO 批次：每笔开仓成交一行（数量、成本价、策略归属、开仓时间），平仓按先进先出累加已平量；读取只取未平批次 | 自有（成交记账）；对账的改写与补行是受控例外（第四节） | 近似：可由 `trade_records` 近似重放，但增量成交的价格与先后顺序会丢，不能精确重建 | 不设：已平批次不参与任何读取，只随成交笔数线性增长；加清理属资金安全链改动，须你先确认 | `TradingDataService` |
| `shadow_trades` | 影子模式的模拟成交，不触达交易所 | 自有 | 否 | 不设（随成交笔数增长） | `TradingDataService` |
| `hyperliquid_cloids` | 应用订单号（`MA…` / `MC…`）与 Hyperliquid cloid 的反查映射：`(environment, cloid)` 主键、订单号、时间；下单前先写、写失败则不下单 | 自有（下单幂等与订单认领所需）。cloid 是订单号的确定性哈希，不是外部事实，无「与外部不一致」的问题 | 近似：cloid 可对 `trade_records` 与策略派生的条件单号重新哈希还原，但没有现成的重建路径，按「否」处理 | 不设：每笔订单一行、约 150 字节，体量远小于 `trade_records`；删掉后挂单里的老订单就认不出是本应用的（条件单对账靠前缀认领自己的单），所以只增不删 | `HyperliquidClientOrderIds`（表由 `TradingSchemaInitializer` 建） |
| `hedge_groups` | 对冲组：类型、标的、状态机状态、目标名义本金、开平时间、对应的雷达机会键与确认时雷达行展示的净年化（`radar_net_annualized_percent`，复盘并排对照用）、退出原因、状态说明（`state_note`：最近一次失败、回滚或孤腿的原因，界面与告警直接展示）；平仓结算时回写组净盈亏与净年化（汇总值）。第一笔订单发出之前先落库（状态 `OpeningFirstLeg`），进程崩溃后据此对账孤腿 | 自有（意图、状态与结算汇总）；净盈亏与净年化是聚合 | 否（意图与结算时点的汇总不可复现） | 不设：每组一行，量级远小于 `trade_records`；审计与复盘要回看全部历史，加清理属资金安全链改动，须你先确认 | `HedgeGroupService`（表由 `TradingSchemaInitializer` 建） |
| `hedge_legs` | 对冲腿：所属组、序号、**交易环境键**（组不带环境，腿带环境）、合约、开仓方向、成交量、成交均价、平仓价、手续费、已实现盈亏、状态；资金费只存两个聚合列：`funding_collected_usd`（累计净额，收为正付为负）与 `funding_settled_through`（已计入的最后一个结算时间，拉取水位）。腿的订单明细仍在各环境的 `trade_records` 里，用 `strategy_id = hedge:{组 ID}` 关联 | 自有（腿的意图与成交摘要）；成交摘要与资金费聚合列是受控例外（第四节） | 否 | 不设：每组两行 | `HedgeGroupService` |
| `reports` | AI 分析报告完整 JSON（含可选的实际模型、运行耗时和工具调用审计元数据，不另存工具载荷），另存市场与评级；用量比较仅存配置摘要哈希，不保存配置原文 | 自有 | 否（模型输出，不可复现） | 不设（约 30 KB / 份） | `ReportArchiveService` |
| `opinion_tracking` | 用户主动追踪的报告 ID（主键）与暂停标记；不复制报告、行情或交易数据 | 自有（用户意图） | 否 | 不自动过期（由用户决定研究周期）；报告页确认删除后移除该行，原报告和信号不变；不随报告导出，仅随本地库备份 | `ReportArchiveService` |
| `briefings` | 每日简报正文与 token 用量，按（市场，日期）唯一 | 自有 | 否 | 不设（每市场每天一行） | `DailyBriefingService` |
| `alert_events` | 告警历史；`market_type` 是查询分区键（历史 / 未读 / 已读只作用于当前市场）；`scope` 列是告警作用域（交易环境分区键，空 = 标的级），同类告警按作用域分别合并，旧库启动时补列 | 自有 | 否 | 30 天（启动时裁剪） | `AlertCenterService` |
| `radar_opportunities` | 雷达当时发现的资金费机会（预期毛收益、成本），7 天后写回核对结果（已实现毛收益、结算笔数、状态） | 自有观察 + 聚合结果（第四节） | 否（时点不可重现） | 不设（每个机会一行） | `RadarRecordService` |
| `prediction_decisions` | 预测市场每次 AI 分析与事件扫描的结论：事件、市场、outcome 标识，隐含概率、AI 合理概率、边际、结论、置信度、建议、实际使用的服务商与模型、应用版本；市场结算后写回核对结果（状态、结算时间、获胜 outcome 序号） | 自有决策 + 聚合结果（第四节） | 否（模型输出与时点报价不可复现） | 不设（每次分析一行；每条约 1 KB，统计需要全部历史样本） | `PredictionRecordService` |
| `memories` | AI 长期记忆 | 自有 | 否 | 不设（用户可删） | `UserMemoryService` |
| `chat_sessions` | 对话记录（JSON），首次使用时才建表 | 自有 | 否 | 不设（用户可删） | `ChatSessionPersistenceService` |
| `triples` | 知识图谱三元组，首次使用时才建表 | 自有 | 否 | 不设（用户可删） | `UserKnowledgeGraphService` |

### 聚合与派生

| 表 | 存什么 | 归类 | 可否重建 | 保留期 | 负责服务 |
|---|---|---|---|---|---|
| `signals` | 从报告拆出的扁平信号（评级、方向、目标价、止损），战绩统计的底表 | 派生 | 是：由 `reports.report_json` 拆出，旧报告读取时幂等补录（`SignalFlattener`） | 随报告 | `ReportArchiveService` |
| `daily_stats` | 每日笔数、已实现盈亏、手续费、连续亏损；日亏损与连亏熔断读它 | 聚合 | 理论上可由 `trade_records` 重算，没有现成的重建路径 | 不设（每环境每天一行） | `TradingDataService` |
| `account_snapshots` | 每日账户净值采样；回撤熔断取近 30 天峰值 | 聚合采样，受控例外（第四节） | 否 | 不设（每环境每天一行，没有任何调用方读取 30 天以前的值） | `TradingDataService` |
| `chat_messages_fts` | 对话全文索引（FTS5），首次使用时才建表 | 派生索引 | 是：保存会话时由消息重写 | 随对话 | `ChatSessionPersistenceService` |

---

## 三、同目录的其他本地数据

| 文件 | 存什么 | 归类 | 保留期 | 负责 |
|---|---|---|---|---|
| `usersettings.json` | 用户设置，正常只存非敏感项；旧版本可能残留币安测试网明文 Key，迁入 `trading-credentials.dat` 成功后清除，失败则保留以便重试 | 自有；残留 Key 按机密对待 | 不设 | `UserSettingService`、`TradingCredentialStore` |
| `usersecrets.bin` | 用户设置中的敏感信息（AI 与服务密钥），加密保存 | 自有（机密） | 不设 | `UserSettingService` |
| `trading-credentials.dat`、`trading-credentials.migrated` | 加密保存的交易所 API 密钥；`.migrated` 只表示旧设置已处理，不是凭证副本 | 自有（机密） | 不设 | `TradingCredentialStore` |
| `hyperliquid.bin` | Hyperliquid 的主账户地址与 Agent 钱包私钥，按交易环境分区，经系统安全存储（Windows DPAPI / macOS 钥匙串 / Linux Secret Service）保护。私钥比 API Key 敏感（Agent 没有 IP 白名单），所以不并入 `trading-credentials.dat` | 自有（机密） | 不设（用户在连接页清除） | `HyperliquidCredentialStore` |
| `mcpservers.json`、`mcpservers.bin` | MCP 服务器配置；其中的密钥加密另存（`.bin` 在配置了密钥后才生成） | 自有 | 不设 | `MCPServerConfigService` |
| `analyst-artifacts/{runId}/{analyst}.md` | 每次分析各分析师的全文（协调阶段只传摘要，全文按需读取） | 自有 | **30 天**：启动时按 Run 目录整个删除 | `FileAnalystArtifactStore` |
| `logs/` | Serilog 滚动日志 | — | 按天滚动，单文件 10 MB，保留 7 个 | 日志配置（`AddBusinessServices`） |
| `vector.sqlite`、`rag-catalog.sqlite` | RAG 的文档分块、向量与目录，首次摄取文档时才生成 | 派生（来自用户文档） | 随文档 | `MarketAssistant.Rag` |

---

## 四、受控例外

| 项 | 为什么必须存 | 与外部不一致时 |
|---|---|---|
| `trade_records` 的成交字段（`executed_qty`、`executed_price`、`commission`、`status`、交易所订单号） | 整行是下单意图与审计记录：`clientOrderId` 下单前先落库，超时后靠回查收敛，不能依赖交易所留存。成交字段由交易所订单结果回填：下单后、撤单后，以及未完结订单约每 10 秒同步一次 | 以交易所为准，回填覆盖本地 |
| `account_snapshots` | 回撤熔断要近 30 天的净值峰值；交易所通常只给有限窗口的账户快照，所以平台自己每天采一行 | 同一天内覆盖更新，不回改以前的日期 |
| `radar_opportunities` | 机会当时的预期是时点观察，事后无法复原；只写回核对结果（毛收益 bp、笔数、状态），已结算资金费明细不落库 | 不回改当时的预期；核对结果以评估时现取的已结算资金费为准 |
| `prediction_decisions` 的核对结果 | 判断当时的概率、边际与结论是时点观察，事后无法复原；只写回核对结果（状态、结算时间、获胜 outcome 序号），结算赔付明细不落库 | 不回改当时的判断；核对结果以核对时现取的结算结果为准，已结算与「无唯一获胜方」都是终态，不再核对 |
| `hedge_legs` 的成交摘要（成交量、均价、手续费、已实现盈亏）与资金费聚合列 | 成交摘要：持仓在交易所是按「标的 × 方向」汇总的，同一标的可有多个对冲组，单靠交易所取不回「哪一组占多少」，对冲组自己记一份才能按组平仓、按组算盈亏；订单明细仍以各环境的 `trade_records` 为准。资金费聚合列：币安与 OKX 的资金费流水只保留有限的历史窗口，持有时间长的组一部分流水过期后取不回来，所以累计值必须在拉取当下累加落库；逐笔流水不落库 | 成交摘要是回填缓存：`HedgeMonitor` 每轮拿交易所持仓核对，腿缺失或缩水则组转 `Orphaned` 并告警，不凭本地值继续；资金费聚合只靠水位（`funding_settled_through`）幂等推进，拉取失败水位不前进，不记「没有」 |
| `positions` 的对账改写与补行 | 批次是平台自己的成交记账（FIFO 成本与策略归属，交易所给不了），只由本应用的成交写入；应用关闭期间的手动平仓、漏单、条件单成交会让它与交易所永久漂移，风控可卖量、DCA 均价与盈亏统计随之失真。所以 `PositionReconciliationService` 在监控启动与每 5 分钟把它的未平量收敛到交易所数量，必要时补一条 `strategy_id` 为空、价格取交易所均价的批次 | 以交易所为准：合约双向收敛；现货只处理「本地多于交易所」（交易所多可能是你自己买的，不凭空造批次）。有容差（相对 0.5% 或绝对 1e-8）、两阶段确认、标的执行锁内复核，有未结算订单时跳过；每次校准发「持仓已按交易所校准」告警，含前后数量（`alert_events` 保留 30 天） |

**关于 `positions` 这一行**：「取不回来」只部分适用——交易所数量可以现取，但落进批次是为了让自有的批次口径（策略归属、FIFO 成本）与现实对齐，这两样交易所给不了。你在 2026-12-01 评估了去掉镜像层（A）与改成重放（B）后，选择保持现状并接受这个例外，理由与已知限制见第六节。

**两条刻意的设计取舍**（避免被当成遗漏）：

- 不给 `trade_records` 加 `hedge_group_id` 列：对冲腿的订单用 `strategy_id = hedge:{组 ID}` 关联，复用已有的 `strategy_id` 列与按策略查询路径。
- 不建逐笔 `hedge_funding` 表：资金费只存 `hedge_legs` 上的两个聚合列（`funding_collected_usd` / `funding_settled_through`），逐笔流水现取不落库。

---

## 五、外部数据：现取与缓存（不落库）

| 数据 | 怎么取 | 缓存 |
|---|---|---|
| 行情、K 线、盘口 | 各市场数据服务现取 | 信号战绩的日 K 在内存缓存 5 分钟 |
| 汇率（美元兑人民币） | `FxRateService` | 内存缓存 6 小时 |
| 链上余额、授权、代币价格与流动性 | 资产总览每次进入页面现取一份快照；`watch_addresses` 只存地址 | 不缓存 |
| 交易所账户余额与总资产 | 资产页与风控现取 | 不缓存；`account_snapshots` 每天采一行聚合 |
| 已结算资金费 | 雷达评估时通过 `ISettledFundingSource` 现取 | 不缓存；只把结果写回 `radar_opportunities` 一行 |
| 对冲腿的资金费流水 | `HedgeMonitor` 通过 `IFundingIncomeSource` 向各场所现取水位之后的流水 | 不缓存；净额累加进 `hedge_legs` 的聚合列，逐笔不落库 |
| 合约下单规则（步长、最小数量、最小名义） | 对冲预检通过 `IInstrumentRules` 现取（币安 24 小时进程内缓存，OKX 1 小时内存缓存，Hyperliquid 现取） | 见各场所客户端；不落库 |

---

## 六、持仓账本 `positions`：保持现状（已决 2026-12-01）

`positions` 是本地 FIFO 账本：每笔开仓成交一条批次，平仓先进先出结算；`PositionReconciliationService` 在监控启动与每 5 分钟
用交易所持仓校准它的数量与均价，必要时插入 `strategy_id` 为空的外部行。它既是「平台自己的成交批次」，又是「向交易所对齐的镜像」，
两种身份混在一张表里。**对账写入已按第四节登记为受控例外。**

**为什么不能删表**——账本承担的职责里，前三项交易所给不了，只能由平台自己的成交历史推出（本身符合「平台自有数据」）：

| 职责 | 交易所能给吗 |
|---|---|
| FIFO 已实现盈亏 → `trade_records.realized_pnl`、`daily_stats`（日亏损、连亏熔断） | 合约逐笔成交带 `realizedPnl`；**现货没有** |
| 现货成本价与浮盈 | **不能**：现货只有余额，没有成本价 |
| 按策略归属的库存（网格逐批卖出、DCA 均价止盈止损、AI 策略护栏、现货 OCO 数量、持仓标注所属策略） | **不能**：交易所不知道哪笔是哪条策略买的 |
| 现货卖出校验：本地可卖量与交易所余额取更严者 | 余额可以（已在取）；「本策略自己持有多少」不能 |
| 向交易所校准（镜像写入） | —（这一层才是镜像，也就是受控例外本身） |

**已知限制**（保持现状就是接受它们）：

- 对账的改写在账本里与真实平仓混在一起，事后分不开；审计只能靠对账告警，且只留 30 天。
- 账本不能由 `trade_records` 精确重建：增量成交的价格与先后顺序会丢。
- 已平批次没有清理，体量随成交笔数线性增长；读取只取未平批次。加清理属于资金安全链的改动，须先确认。

**重新评估的条件**（任一出现时重新评估「另加只追加的 `trade_fills`、逐笔等价」方案）：需要可审计、可重放的账本；
对账漂移频繁到需要事后追溯；有真实成交数据可以核对等价性。
