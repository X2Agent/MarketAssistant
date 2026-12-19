# MarketAssistant.App.Services — AGENTS.md

桌面应用的运行时与业务编排层：Agent/Workflow/Tool 实现、MCP、交易运行时、业务服务、持久化与运行时基础设施。Avalonia 视图与导航属于 `App`，文档解析/分块/嵌入/检索基础能力属于 `Rag`，Tool 接口定义在 `Agents`。

权威设计见 [`docs/architecture.md`](../../docs/architecture.md)（装配、AI 链路、横切约定）、[`docs/trading.md`](../../docs/trading.md)（交易、雷达、对冲）、[`docs/backtest-metrics.md`](../../docs/backtest-metrics.md)（统计口径）与 [`docs/local-storage.md`](../../docs/local-storage.md)（存储登记）。本文只列改代码时容易静默破坏的约束。

## 边界与失败语义

- 新增业务编排、Agent、Tool 实现、Workflow、MCP、交易服务放本项目；对外 HTTP 客户端放 `DataProviders`，命名 HttpClient（基址、超时、弹性策略）统一注册在本项目 `Services/BusinessServiceCollectionExtensions.HttpClients.cs`，数据源客户端通过 `IHttpClientFactory` 消费。
- 新增 SQLite 表、列或本地文件前，先在 `docs/local-storage.md` 登记；交易所与链上原始事实只现取并缓存（`IMemoryCache`），不建副本表。受控例外必须写明理由。
- **「空」与「失败」必须可区分**：正常查无数据才返回空集合 / `null` / 默认占位；数据源故障、解析失败、超时必须抛出，禁止吞成空结果。需要保留取消语义时先 `catch (OperationCanceledException) { throw; }` 再把其他异常包成 `FriendlyException`（带内层异常）。
- 批量接口逐项隔离（单项失败占位 `null`，不拖垮整批）；UI 层负责把异常映射为页面状态，业务层不再二次判断。
- 多源回退是产品级白名单：`AShareMarketSnapshotService`（财联社 → 新浪）与 `CryptoScreenerService`（CoinGecko → Binance 兜底）。主源失败按源隔离后走备源，备源仍失败必须抛出；新增回退前先确认属于同一产品语义。
- 异常统一落点见 `docs/architecture.md` 7.1：Tool 方法经 `ToolExecutor.ExecuteAsync`，业务服务不捕获，后台循环只用 `BackgroundLoop` 骨架在外层捕获一次；不要“记日志后原样 `throw`”，也不要吞异常返回 `false`/`null`。
- **唯一 fail-open 白名单**是两项软约束：同时持仓标的数上限与资金费护栏的辅助查询失败可记日志后跳过；杠杆设置、余额与开平仓判定、实盘准入、对冲腿风控等资金安全链必须 fail-closed。
- 市场能力按 `IMarketModule` 与 `IMarketCapability` 注册：只注册实际支持的 keyed 接口；旧行情市场缺某区块时用既有 `Noop*` 仅限页面已消费的接口，Prediction 不为 K 线、选股、财务或交易添加 Noop。

## AI 分析、工具与预算

- **工具归属不重叠**：同一分析维度只由一个分析师持有对应工具；新增或改动分析师先检查 `[RequiresTools]` 是否与其他分析师重复。链上工具只归 `OnChainAnalystAgent`；A 股不注册 `IOnChainTools`。工具输出体积治理放通用执行层，不逐个改写工具数据契约。
- `AnalystAgentFactory.CreateAnalyst` 是中间件组合唯一入口，顺序固定为 `ChatClientAgent → ToolDrivenOutput（仅挂工具时）→ TokenTracking → FailureIsolation（最外层）`；不要在工厂外再包一层或下沉 catch。
- **汇聚点只规整一次**：`AnalysisAggregatorExecutor` 是分析师文本进入下游的唯一边界；失败标记原样保留，其余消息只提取首个结果 JSON。报告、`AnalystSignalParser`、导出都消费这份结果，下游不再重复清洗。
- 结构化信号随报告持久化；旧报告 `market_type` 为 `NULL` 表示“未知”，不得从代码形态或 `asset_code` 反推市场。模型分级映射、启用角色、挂载到分析师的 MCP 配置变化必须进入 `AnalysisCacheService.GetConfigFingerprint()`；runtime 缓存不设淘汰（会释放仍被会话引用的客户端）。`AnalystModelAssignment.ResolveRuntime` 解析失败回退默认 runtime。
- **输出预算**：本层分析类 LLM 调用（每日简报、选股筛选条件生成与候选分析、记忆抽取、市场分析）不设置 `ChatOptions.MaxOutputTokens`，不截断正文；成本由输入侧预算与模型选择控制。每日简报等单次调用场景不自动重试、失败不落盘；空正文必须带模型、`FinishReason`、输出/推理 Token 用量抛 `FriendlyException`。不重新引入货币成本估算或按模型猜价格。
- **Token**：`ITokenUsageRecorder.BeginScope(runId)` 打开作用域；用量记录必须覆盖 `session == null` 的早返回；熔断只按单次运行判定，会话累计不得用于熔断。用量持久化模型新增属性需 `[JsonIgnore]`，历史数据的 `Usage` 可能为 `null`。
- **限流**：应用层不叠加重试链；SDK 传输层重试由 `RateLimitAwareRetryPolicy` 接管。日配额 429 立即放行，不等待重试；分钟级限流仅在 `X-RateLimit-Reset` 有效且 ≤ 90 秒时等待重置，否则走 SDK 默认。新增模型供应商前先确认其限流头语义。
- **外部内容围栏**：分析上下文、检索结果、MCP 搜索、长期记忆等经 `ExternalDataFence` 以“数据而非指令”注入，记忆使用 User 角色。记忆不得依据外部内容保存或提升优先级。MCP 跨服务器同名工具只保留先出现者；服务端故障只少这台工具，不阻断分析，也不计入内置工具的必调闸门。
- **预测市场 AI 分析**：单次决策分析走 `PredictionAnalysisService` + `PredictionAnalystAgent`（只读 `IPredictionDataTools` + 搜索），不进入 `MarketAnalysisWorkflow`（该工作流在 Prediction 市场显式拒绝），结果由 `PredictionAnalysisResult` 结构化校验后直接返回页面；分析与扫描成功的结论由页面交给 `PredictionRecordService` 记入 `prediction_decisions`，口径见 `docs/backtest-metrics.md` §八（`Fair` / `InsufficientData` 不计分，分析与扫描分开统计，样本 < 30 只给计数）。预测市场页聊天复用 `MarketChatSession` 既有预测工具与协议。
- 聊天会话 `Instructions` 只在单轮 `ChatClientAgentRunOptions` 下发一处；工具往返上限 20 次并开启详细错误。AI 选股/选币的三步进度来自工作流真实事件，不造假进度；失败与“0 推荐”必须可区分，取消由 `CancellationToken` 贯穿到模型调用。
- 升级 `Microsoft.Agents.AI` 必须跑 `tests/MarketAnalysisWorkflowMafContractTest.cs`，并按 `ToolDrivenOutput`、聚合降级、会话压缩相关测试复核框架内部行为依赖。提示词与工具增删改名时同步改 `src/MarketAssistant.App/config/prompts/` 下对应 YAML。

## 业务口径速查

- **每日简报**：纯手动生成（构造只读当天缓存，不自动调模型）；`GenerateAsync(force:false)` 命中缓存直接返回，日期键用本地日期。不做本地重要性/相关性过滤，只做输入侧条数/长度钳制；自选与要闻均为空返回 `null`；提示词只允许给定事实，禁止编造与买卖建议。
- **快讯**：Crypto 只保留 Odaily 一个源；其业务错误以 HTTP 200 返回，边界必须校验 `success` / `data.list` 后抛出，不得当空列表。`isImportant` 本地过滤只属于数据源层。`NewsUpdateService` 只在循环自身令牌取消时上抛，单次 `HttpClient` 超时不得杀死轮询；列表内容不变时不要重建 `ObservableCollection`。
- **跨场所永续汇总**：按场所隔离，`Available` / `NotListed` / `Failed` 可区分；`Failed` 不得当费率 0 或无合约；全部失败由工具层抛 `FriendlyException`。只有年化值可跨场所比较；持仓量统一单边口径；任何窗口的已结算资金费失败必须抛出且不缓存。场所名取自 `DerivativesVenues`（会落库，改名让历史记录不可评估）；Bybit 已移除，历史行按“不在比较范围”记 `NoData`。
- **只读套利雷达与结论**：扫描器/候选池/服务不下单、不依赖下单类型；只有用户主动点击的资金费机会行“对冲”入口归对冲组。逐来源隔离，取消照常传播，“无主池/无合约”与“来源故障”可区分。成本模型单一来源；名义本金与占用资金分开；不截断强平距离；“扣费后年化”不得改称“净年化”。雷达直接调 `GoPlusSecurityClient`，不得走会发告警并上锁的 `AuditTokenSecurityAsync`。结论三档与持续性判定只在一处，持续性必须用已结算历史，历史缺失不下结论；告警按边沿上报，标题稳定，机会记录与告警开关解耦。雷达战绩口径见 `docs/backtest-metrics.md` §七，页面读取时评估、单条失败保持待评估、`NoData` 与失败可区分。
- **战绩验证**：口径以 `docs/backtest-metrics.md` 为准；报告与 `signals` 同事务写入，旧报告读取时幂等补录且不推断市场；样本不足 30 不出任何百分比（只在 `SignalStatistics` 实现）；行情失败按标的隔离且不缓存；AI 影子战绩与准入预检严格只读，不修改风控/闸门/策略状态。
- **链上代币**：只放行点名的读取入口；交易、策略、风控、持仓核算、盘口、指标告警必须 fail-closed。资产规范键在所有入口经 `CryptoAssetRef.Parse` 一元化（EVM 地址小写、别名归一）；链上自报文本在数据层入口清洗一次。价格只取显式选定主池；指标类价格告警在创建入口拒绝。信号照常评估，但成本模型未计 DEX 滑点，页面不得把它与 CEX 战绩直接对比。
- **资产总览**：只读来源（已配置实盘凭证的交易所账户 + 监控地址），无手工录入、无后台风险体检、不触碰交易/风控/紧急停止；不重算数字，汇率缺失不做假定折算，未估值持仓单列原因；来源逐项隔离。凭证是否存在问各场所工厂 `IsConfigured`，不按交易所类型分支。
- **告警中心与规则**：新增告警来源只走 `IAlertCenterService.RaiseAlertAsync`；需人工确认时置 `TradingImpact=RequireConfirmation`，解除必须用固定标题 `RaiseAlertClearedAsync`，保护性平仓 `requireClose` 不受门控；通道逐项隔离异常。指标类规则每 5 分钟评估并复用 `TechnicalIndicatorService`；批量规则每符号独立运行时副本；指标样本不足该符号跳过，不伪装成条件未满足；自选展开失败必须抛出，不降级为空列表。

## 交易、运行时与对冲

详细语义以 [`docs/trading.md`](../../docs/trading.md) 为准。以下约束改动前必须保持，不能为“简化”拆掉：

- **交易 Agent 只读**：`TradingAgent` 不暴露下单、撤单、改策略状态或建护栏工具；下单只经 `AISignalStrategyExecutor` 解析决策后走 `TradeExecutor`。AI 决策方向驱动 `entrySide`，不得退回 `strategy.Side`；现货 SELL 走 `requireClose`。
- **护栏与订单语义**：已有持仓的加仓保留原止损止盈并把数量对齐全部未平余量；订单类型必须显式映射，不能字符串派生；普通 `clientOrderId` 随机生成并先落库，结果未知只回查收敛、不重发 POST；条件单的 `MC` 前缀确定性 ID 映射除外。
- **资金正确性**：杠杆设置失败即拒开仓（平仓豁免）；持仓以交易所为准，本地 `positions` 仅作 FIFO 成本与策略归属，对账写入必须先取执行门锁并两阶段复核；现货止损止盈打包为单个 OCO，现货追踪止损不可用；AI 策略仅在确有本策略持仓时挂护栏腿。
- **风控与退出**：退出单（止损、对冲平仓/回滚、紧急平仓）豁免逐单确认；条件单不经 `ValidateOrderAsync`，但挂单前必须过 `ValidateConditionOrderAsync`（停机 + 对冲腿独占）；`RequireLivePromotion` 等收紧性默认值不得静默打开；影子模式只记账、不触达交易所。`RiskConfig` 新增字段可直接加属性（JSON 持久化）。
- **时间与迁移**：交易表时间一律以 UTC ISO 往返写读（`ToString("O")` / `RoundtripKind`），界面展示再转本地；新增表/列走 `TradingSchemaInitializer` 并补迁移测试。
- **环境与凭证**：`TradingEnvironment(Venue, Mode)` 是完整身份，环境键字符串与枚举数值落盘后不可改名；凭证按 `(Venue, Mode)` 分区，不能按模式单键共用。OKX 的三段凭证只用统一的分段/合并方法；数量“张 ↔ 币”换算只在客户端边界做，减仓单只要求一个步长；签名交易客户端不得自动重试。Hyperliquid 的 SDK 调用必须在适配器白名单内，builder fee 固定为 0，cloid 映射先写后发，减仓单不能被白名单拦住。
- **运行时**：`TradingRuntimes` 按环境持有一张完整对象图并绑定固定环境，`TradingEnvironmentService` 只是默认环境，任何资金安全判断都不得读它。可选能力不进 `IExchangeClient`，运行时用 `rawClient as IXxx` 探测，缺失语义见 `trading.md` 3.3（含 `IExchangeInstruments` 支撑策略创建页标的下拉）。`CreatePriceFeed` 与 `CreateOrderUpdateStream` 都按环境产出。
- **批准与告警**：确认请求携带订单所在环境，无订阅者一律拒绝；告警作用域（环境键）参与去重与联动门，保护性/强平类告警必须带本环境 scope；实盘二次确认挂“启动该环境的监控”和“在该环境创建策略”；不要引入“确认期间切环境”的旧快照守卫。
- **紧急停止**：两条路径（停止策略并撤单 / 停止并全部平仓）都遍历全部已配置环境并逐环境隔离失败；停机后可重复执行，用于清理上次失败残留；“全部平仓”在停机状态下仍可用；紧急平仓绕过风控与确认，但不绕过执行安全机制。
- **对冲**：两条腿必须同为实盘或同为测试环境；组状态由各腿收敛，**读取失败绝不当作“腿已不在”**；回滚失败必须进入 `Orphaned` 并 Critical 告警，手动处理前再向交易所核对；持有年化与净敞口提示不自动开平仓（H8 未放行）。同一合约存在未平对冲腿时拒绝非对冲订单（“对冲腿独占”），放宽此闸门属于风控链改动，须先经用户确认。
- **只读边界**：雷达战绩、影子战绩预检、持仓总览不改交易状态与风控；组合总览不得调用下单/持仓执行接口。**当前没有任何交易路径在真实交易所环境验收过**，测试或文档不得宣称“已验证”。

## 常见改动路径

- **加分析师/工具/工作流**：同步 `[RequiresTools]` 归属、提示词 YAML、注册与缓存指纹；中间件只能经工厂；执行器进度映射到用户可感知阶段；补对应回归测试。
- **加数据源或字段**：命名 HttpClient 注册到 `BusinessServiceCollectionExtensions.HttpClients.cs`，客户端放 `DataProviders`；明确“空 / 失败”语义、缓存 TTL 与限流/异常形状；字段口径变化同步改 `DataProviders/AGENTS.md` 与 `docs/` 权威文档。
- **加交易场所/运行时能力**：按 `docs/trading.md` 3.5 的登记清单改齐（枚举、派生业务场所、环境键金标、显示名、凭证表单、DI、数据轴与客户端工厂）；补齐可选能力时同步能力矩阵与缺失语义。
- **加存储或告警**：先登记 `local-storage.md`；告警按稳定标题、边沿触发、逐项隔离；退出单/保护性动作的处理必须先确认不在门控范围内。
- **加提示词或外部输入**：先决定归属哪个分析师，再确认全部外部文本经过围栏或清洗；不要把外部内容写入指令角色。
- **验证**：构建/测试命令见根 [`AGENTS.md`](../../AGENTS.md)；涉及交易、AI 中间件、雷达统计的改动按 `docs/trading.md` §10.4、`docs/backtest-metrics.md`、对应测试类中的回归清单执行。配置、依赖升级或缓存结构变化额外检查 [架构文档](../../docs/architecture.md) 4.7 的清单。
