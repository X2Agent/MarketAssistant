# 交易台信息架构重整与多交易场所支持（实施计划）

> **已实施，存档备查**
> 本文是当时的设计稿与决策记录，含已过时的状态描述（如「待确认」「未改代码」「功能开关」）。
> **当前实现以 [`trading.md`](../trading.md) 为准。**
> 本文只用于追溯「为什么这样设计」，不要据此改代码，也不再更新。

---

## 一、问题定性（已核对代码）

四个疑问的根因是同一件事：**四套口径、两种受众被压在两个页签里**。

| 内容 | 实现 | 真实语义 | 应归属 |
|---|---|---|---|
| 成交与绩效 | `TradeHistoryViewModel` / `TradeHistoryView` | 策略执行的结果（实盘胜率 / 总盈亏 / 最大回撤 + 当前环境最近 100 条订单） | 策略运行 |
| 信号战绩 | `TrackRecordPageViewModel` / `TrackRecordPageView` | 历史分析报告里 AI 方向判断的对错，用途是评估分析师质量，**与资金无关** | 独立的「AI 信号检验」页 |
| 雷达机会战绩 | `RadarRecordService`（`radar_opportunities` 表） | 资金费类机会满 7 天后核对已结算资金费 | 套利雷达 |
| AI 策略影子战绩 | `TrackRecordService.GetAiStrategyRecordsAsync` | 某个策略自己的表现 | 策略运行（策略行内） |

后三者被塞进同一个「信号战绩」页，页头文案自己都承认"两者不可比"；雷达页头还要用一个跳转按钮把用户送到这一页的末尾。

**套利雷达当前无法打通交易是有意设计**：机会是两条腿，只做一条就是没有对冲的方向性仓位。落地路径是 E4（场所维度）→ E5（`arbitrage-hedge-loop.md`）。本次不改这条结论，但要让它可见，并补一份用户可自行执行的对冲清单。

---

## 二、目标信息架构

```mermaid
flowchart LR
    Desk[交易台] --> P[资产总览]
    Desk --> R[套利雷达]
    Desk --> Run[策略运行]
    Desk --> S[AI 信号检验]
    R --> R1[分段：机会]
    R --> R2[分段：战绩]
    R --> R3[分段：参数]
    Run --> Run1[固定状态条：资金 / 风控占用 / 开关与紧急动作]
    Run --> Run2[分段：策略（列表 + AI 影子战绩）]
    Run --> Run3[分段：持仓与挂单]
    Run --> Run4[分段：成交记录]
    Run --> Run5[分段：风控]
    S --> S1[综合评级命中率]
    S --> S2[各分析师]
    S --> S3[置信度校准]
```

---

## 三、信号战绩的数据来源（核对结论）

与套利雷达**没有任何关系**，数据来自历史分析报告。

```mermaid
flowchart TD
    A[一次 AI 分析] --> B[各分析师 + 协调分析师<br/>结构化 JSON：评级/操作/置信度/周期/目标价/止损]
    B --> C[AnalystSignalParser]
    C --> D[MarketAnalysisReport.AnalystSignals]
    D --> E[ReportArchiveService.SaveAsync<br/>同一事务写 reports + signals]
    E --> F[SignalFlattener.Flatten<br/>协调 1 行 + 每位分析师 1 行]
    F --> G[signals 旁表]
    G --> H[KeepLatestPerDay<br/>同标的 + 同来源 + 同 UTC 日只留最后一份]
    H --> I[BacktestEngine.Evaluate<br/>信号后首根日 K 开盘入场，按周期/止损/目标价出场<br/>扣 0.1% 手续费 + 0.05% 滑点，与 BTC 持有对比]
    I --> J[SignalStatistics<br/>命中率 / Wilson 区间 / 置信度分桶 / 滚动 / 一致率]
```

- 一条样本 = 某份历史报告里某个分析师当时的判断。
- 入场价取**信号之后第一根日 K 的开盘价**，不用报告里那一刻的价格。
- **不做大模型历史回放**，只检验上线后真实发出过的信号，样本靠日积月累。
- **已结算样本不足 30 条不给任何百分比**，规则只在 `SignalStatistics` 一处实现。

---

## 四、第一个工作流：信息架构重整（先交付，不碰资金安全链）

### 1. 页签与分段模型

- `ViewModels/Trading/TradingDeskTab.cs`：`TradingDeskTab.Review` 改名为 `SignalCheck`（显示「AI 信号检验」）；`ReviewSegment` 替换为 `RadarSegment { Opportunities, Records }`；删除 `ShowReviewSegmentStrip`。
- `Views/Pages/Trading/TradingDeskPageView.axaml`：分段条从复盘移到套利雷达页签内；策略运行页按下方新顺序组合。
- `ViewModels/Trading/TradingDeskPageViewModel.cs`：`ShowRadarRecords()` 由"切页签 + 切分段"改为雷达页内的 `SelectRadarSegment(Records)`；告警历史「查看雷达」（`AlertEvent.IsOpportunity`）仍落 `TradingDeskTab.Radar` 的 `Opportunities` 分段。

### 2. 四个 ViewModel 的归位

| 原位置 | 新位置 | 动作 |
|---|---|---|
| `TrackRecordPageViewModel` + `TrackRecordPageView` | 「AI 信号检验」页 | 删去 AI 策略与雷达两块，只留综合评级 / 各分析师 / 置信度校准，加一句"本页与交易盈亏无关"的定位说明 |
| 雷达机会战绩（原信号战绩页末卡） | 雷达页 `Records` 分段 | 抽出 `RadarRecordPageViewModel` + `RadarRecordPageView`，逻辑与文案原样迁移，不重算 |
| `TradeHistoryViewModel` + `TradeHistoryView` | 策略运行页的「成交记录」分段 | 首版是页末的「成交与绩效」区块；2026-12-03 改为分段，订单记录改成虚拟化 `DataGrid`，ViewModel 与口径不变 |
| `AiStrategyRecordRow`（原信号战绩卡） | 策略列表里 AI 策略行的内联展开 | 见下条 |

- **AI 影子战绩进策略行**：`StrategyConfigViewModel` 读取 `TrackRecordService.GetAiStrategyRecordsAsync`，按 `TradingStrategy.Id` 匹配后挂到对应行；`Components/Trading/StrategyRowView.axaml` 增加 `Expander.inline`，展开显示 `ShadowText` / `PreflightTagText` / `PreflightReason`，读取失败只在该行提示。
- `ViewModels/TrackRecordRows.cs` 按归属拆分：`RadarRecordRow` 随雷达页走，`AiStrategyRecordRow` 并入策略行展示模型。`ViewLocator` 与 `AddViewModels` 同步登记两个新 ViewModel。

### 3. 策略运行页的重点重整（2026-12-03 按渲染实测重写）

首版（2026-12-02）只调整了区块顺序，原稿里"空态下把持仓与风控、成交与绩效折叠为一行摘要"并没有落地：渲染实测整页是一条长滚动页——
空态约 1570px、有策略与持仓时约 2541px，成交记录还会随条数继续加长；首屏看不到持仓与风控，紧急停止随滚动离开视口，用户反馈"还是很乱"。
重写为「固定状态条 + 三个分段」：

1. **状态条固定在页签栏之下、不随内容滚动**（紧急停止 / 全部平仓不会滚出视口；位置变动经用户确认）：资金（总资产 / 今日盈亏）→ 风控占用
   （今日亏损 / 总仓位，各带进度条）→ 次数与敞口（剩余交易 / 名义敞口 / 强平风险标签），右侧是自动交易状态标签 + 开关 + 紧急停止 + 全部平仓；
   三条横幅（加载失败 / 紧急停止 / 数据陈旧）固定在条上方。命令、确认框与文案一行不改。
2. **分段条**沿用 `period-button`（与雷达页同款）：策略 · 持仓与挂单 · 成交记录（2026-12-04 起增「风控」）；右侧三个 `btn-ghost`：余额详情 / 查看告警 / 刷新。
   三个 ViewModel 仍随页签一次创建，切分段只切可见性；从标的详情携带资产进入时落在「策略」分段。
3. **页内标题与重复信息一并去掉**：区块标题（页签与分段条已说明位置）、策略卡头的监控状态标签、持仓区的「风控指标」卡（四条进度行并入状态条）。
4. **策略分段**：无策略时是引导卡（一句话 + 三类场景，「新建策略」主按钮在卡头右上角）；行内操作 启动 / 暂停 + 历史 + 删除图标；
   AI 影子战绩收进默认折叠的 `Expander.inline`；风控设置当时仍是页内折叠卡，五组划分保持 `design.md` 8.4（后续已独立成「风控」分段，见 `trading.md` 第八节）。
5. **持仓与挂单分段**：7:5（当前持仓 + 合约强平风险 | 未完成订单）；强平风险只在有「接近 / 紧急」级时出现；窄内容区（< 860）上下堆叠。
6. **成交记录分段**：筛选 + 绩效摘要 → 虚拟化 `DataGrid`（AI 推理在选中行的行详情里）→ 统计口径脚注；表格自己滚动。
7. **API 密钥不在这页**（已升为「交易所连接」二级页面）。
8. **保留不可动项**：自动交易开关、紧急停止、全部平仓、解除紧急停止、风控拒单链路的逻辑一行不改；分段失败浮层不覆盖状态条。

### 4. 雷达页的定位表达

- 页头说明保留"只读"，补一句**为什么现在不直接下单**：机会是两条腿，单腿下单等于无对冲的方向性仓位；真正的双腿执行在 E5，前置是交易场所维度（E4）。
- 「查看雷达战绩」改为页内分段切换，不再跨页签跳转。
- 分段条沿用全局 `Button.period-button`，不叠第二条下划线页签。

### 5. 对冲执行清单（解决"光有信号怎么执行"，应用仍不下单）

机会行内新增一段「执行清单」，把两条腿的可操作参数摆出来并可一键复制。定位是**给人看的下单说明书**：不调用下单接口、不写交易表、不碰风控与紧急停止。

- **补数据缺口**：`OpportunityLeg` 目前只有 `(Venue, Contract)`。在 `ArbitrageRadarScanner.BuildFundingOpportunityAsync` 里从 `VenueDerivativesQuote` 带上 `MarkPrice` / `FundingIntervalHours` / `AnnualizedFundingPercent` / `OpenInterestUsd`；方向按腿位固定推导（`IncomeLeg` = 做空永续收资金费，跨所的 `PayLeg` = 做多永续，期现的现货腿 = 买入现货）。字段只加在 `ArbitrageModels.cs`，不进入 `RadarRecord`（战绩口径不变）。
- **数量拆分放在纯函数里**：新增 `Applications/Arbitrage/HedgeExecutionPlan.cs`，输入 `ArbitrageOpportunity` + `ArbitrageRadarSetting`，输出两腿的 `Venue / Contract / 方向 / 名义本金 / 按标记价折算的代币数量 / 结算周期 / 当期费率 / 资金费结算时刻`。名义本金沿用成本模型已有口径（期现 `Capital × L / (L+1)`、跨所 `Capital × L / 2`），不在页面或 ViewModel 重算。
- **数量只到"参考值"就停**：按标记价折算，**不做交易所步长取整**（`stepSize` / `minNotional` 需额外取数）。文案必须写明"数量按标记价折算，实际下单请按交易所最小步长与最小名义额取整"，并写进 `design.md`。
- **风险与前提并入清单**：复用 `CostAnalysis.Risks` 与 `BreakEvenDays`，再加三条固定前提——两条腿必须同时成交、资金费率每期会变、保证金需两侧分别够用。
- **复制**：走 `TopLevel.Clipboard`，与 `ChatSidebarViewModel.CopyMessageAsync` 同一写法（`DataTransfer` + `DataItem.CreateText`，失败只记 Warning 不打断）。清单文本由 `HedgeExecutionPlan` 的展示属性拼装，视图只绑定。
- **不出现的措辞**：不写"收益""稳赚""无风险"；标题「对冲执行清单（手动执行）」，置顶一句"本清单不代下单，两条腿必须你自己同时成交；只成交一条等于没有对冲的方向性仓位"。
- **约定同步**：三处 `AGENTS.md` 里"雷达页不出现任何下单入口"改为"不出现任何下单入口；执行清单只描述参数、可复制，不调用下单接口"。CEX-DEX 类机会**不提供**清单（链上腿要跨链转账、不是原子套利），行内说明原因。

---

## 五、第二个工作流：交易场所维度与多交易所（E4，涉及资金安全链）

按 `trading-venue-hyperliquid.md` 已确认的 Y1 方案执行，**每一步单独提交、逐项确认**。

### 1. 场所抽象（行为不变，S0-2）

- 新增 `TradingVenue { Binance, Hyperliquid, Bybit, Okx }` 与 `readonly record struct TradingEnvironment(TradingVenue Venue, TradingMode Mode)`（放 `MarketAssistant.Trading`）。`TradingMode` 既有成员与数值一个不动。
- `TradingEnvironmentService`：删除 `CurrentMode` / `ModeChanged` / `ApplyModeAsync(TradingMode)` / `GetModeDisplayName` / `RequiresLiveModeConfirmation`，改为按 `TradingEnvironment`；**删旧 API 是为了让编译器列出全部约 80 处调用点**，漏一处即静默错误。
- `TradingEnvironmentKeys.From` 改穷举 `switch`、**无默认分支**、未知组合抛错；四个币安键字符串不变（金标测试守）。
- 同步 `CacheKeys` / `TradingRepositoryBase` / `TradingDataService` / `CryptoPortfolioService` 的键推导。

### 2. 安全链接缝（逐项确认后才动）

| 项 | 文件 | 要点 |
|---|---|---|
| C1 | `TradeExecutor.cs`、`EmergencyStopService.cs` | 环境快照与"确认/平仓期间被切换"守卫改比 `TradingEnvironment` |
| C3 | `ExchangeConditionOrderService.cs` | 订阅场所切换以清理 `_liveOrderIds` 并对账 |
| C4 | `RoutingExchangeClient.cs`、`IExchangeClientFactory.cs`、DI | 路由键改 `TradingEnvironment`；工厂加 `Venue` / `SupportedModes`；DI 汇总成字典 |
| C6 | `IExchangeClient.cs`、`StrategyEngine.cs` | 追加 `SupportsTrailingStop`，HL 返回 false 并在两处拒绝 |

`IExchangeClient` 契约保持稳定（新增成员只加带默认值的属性），`TradeExecutor` 签名不动。

### 3. 适配器（HL → Bybit → OKX，每个一个提交）

- `HyperliquidExchangeClient`：逐成员映射按设计稿 4.5 表；凭证走 `SecureSettingsStore`（Agent 私钥，独立存储，不进 `trading-credentials.dat`）。
- Bybit / OKX：复用同一 `IExchangeClientFactory` 形状，各自 `Venue` + `SupportedModes`；能力差异用 `SupportsTrailingStop` 与 `SupportedModes` 表达，**不在业务层堆 if/else**。
- 每个适配器都必须：`GetOrderByClientOrderIdAsync` 查不到时抛异常（状态未知，不得静默）；`PositionSide` 与强平价语义守住；测试用假服务器而非真实网络。

### 4. 资产总览改为按场所多来源

- `PortfolioService.ReadExchangeAsync` 由"只读当前模式一个账户"改为**遍历所有已配置凭证的 `TradingEnvironment`**，每个账户一个 `PortfolioSourceStatus`（沿用现有逐项隔离）。
- `CryptoPortfolioService` 的余额读取按场所抽象（币安实现行为不变）；`PortfolioSourceStatus.Name` 用 `TradingEnvironment` 的显示名（"Binance 实盘合约"/"Hyperliquid 实盘永续"）。
- 资产总览页顶部加一行"已配置交易所 N 个"，并按交易所分组展示（现有 `Sources` 卡已能表达，只需加分组）。

---

## 六、必须同步的文档与测试

- 文档：`trading.md` 第八节、`design.md`（页签与页面结构）、`roadmap.md`（页签命名、E4 进度）、`arbitrage-hedge-loop.md`（雷达页定位表述）、三处 `AGENTS.md`（App / App.Services 的页签与场所约定）、`local-storage.md`（若新增 HL 凭证存储条目）。
- 测试：`TradingDeskPageViewModelTest`（页签顺序、`SelectRadarSegment`、交易所连接入口的导航消息）、`RadarRecordPageViewModelTest`、`StrategyConfigViewModel` 的影子战绩挂载、`RoutingExchangeClientTest` / `TradingEnvironmentContractTest` 的 `TradingEnvironment` 版本。
  「AI 信号检验页瘦身」与 `HedgeExecutionPlan` 两条未实施，对应的 `TrackRecordPageViewModelTest` 与 `HedgeExecutionPlanTest` 不存在。
  「套利分析」页已并入雷达（2026-12-02 同日再调整），它的 `ArbitrageAnalysisPageViewModelTest` 由 `ArbitrageVerdictTest` 承接纯判定与机会行档位断言。
- 每个阶段结束跑 `dotnet build MarketAssistant.slnx -c Debug`；场所重构阶段跑全量测试对照基线。
  **基线口径（2026-12-02 实测）**：全量 1974 个用例中约 40 个失败，全部是依赖真实外部服务的集成用例（智图 licence 过期、CoinGecko 不可用、LLM 会话与分析工作流、VectorStore、AlternativeMe），
  不是固定数字——早期写的「32 个基线失败」已经过时，判断回归应当按「失败名单是否出现新面孔」而不是计数。

---

## 七、边界与不做

- 雷达页在 E5 交付前**没有任何下单入口**；执行清单只描述参数、可复制，不调用下单接口、不写交易表，也不做"预填标的跳转下单"这类半截入口。
- 不引入 `TradingMode` 新成员（会让 `FromMode` 默认分支静默落进币安现货实盘分区）。
- 不合并跨场所保证金、不做资金划转、不做 OKX / Hyperliquid 的套利组合执行（雷达仍标"仅观察"，直到对应适配器与 E5 预检齐备）。
- 紧急停止 / 全部平仓的位置、样式以外的逻辑不动。
