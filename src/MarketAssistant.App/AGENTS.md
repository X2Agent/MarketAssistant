# MarketAssistant.App — AGENTS.md

Avalonia UI 宿主：只放 View、ViewModel、导航、通知、对话框、样式资源与内容文件输出。业务逻辑、Agent/Workflow/Tool、RAG 与交易引擎都在下层项目，不回流到这里。

## 边界与页面地图

- ViewModel 不直接注入 `MarketAssistant.DataProviders` 的具体实现（如 `BinanceMarketDataService`），行情经 `App.Services` 暴露的抽象访问。新增 Agent、Tool、Workflow、业务服务放 `App.Services`；解析、向量化、检索放 `Rag`。
- `skills/` 随 App 输出，由运行时从输出目录加载，不在 UI 层再写一套加载逻辑；版本号只在 `.csproj` 的 `<Version>`，运行时读 `AppInfo.Version`。
- 页面：`Home`（收藏、快讯、每日简报）、`AssetSelection`（AI 选股/选币）、`AssetPage`（资产详情）、`AgentAnalysis`（分析报告与导出）、`PriceAlert`（规则/历史下钻）、`ChainTokens`/`Favorites` 等列表页、`TradingDesk`（页签：资产总览 / 套利雷达 / 策略运行，后两者仅 Crypto）、`PredictionMarkets`（预测市场，Polymarket 公共只读，支持 AI 决策分析卡片与智能助手对话）、设置页与 MCP 配置页。
- 视觉与组件规范以 [`docs/design.md`](../../docs/design.md) 为准；交易台结构以 [`docs/trading.md`](../../docs/trading.md) 第八节为准。本文件只写容易静默失效的实现约束与页面不变量。

## 加载、错误与生命周期（强制）

- `ViewModelBase.LoadAsync` 是页面加载的唯一入口：`true → Ready`、`false → Empty`、取消 `→ Idle`、其他异常 `→ Failed`。命令走 `SafeExecuteAsync`，不要手写重复 `try/catch`；构造函数末尾 `SetRetryCommand(...)` 并触发首次加载。
- **失败必须可见，且与空态区分**：已有数据时刷新保留旧内容；失败用 `StateOverlayView` 或局部 `StatusBanner`，不能把 `Failed` 时的默认值当真实数据展示，不能把读取失败说成“暂无数据”。
- `StateOverlayView` 自己管理可见性，只通过绑定 `OverlayState` 控制；首屏有骨架时加 `ShowLoading="False"`。页面内容用 `IsReady`/`!HasError` 门控，不能只绑 `!IsInitialLoading`。
- 骨架屏只服务首屏（`IsInitialLoading`），刷新不显示；骨架结构必须克隆真实卡片（同容器、同间距、同字号）。不要用 `ProgressBar` 假转圈，进行中文案统一用三个英文句点 `...`。
- **长耗时 AI 任务不接整页遮罩**：用页面自己的 `IsBusy` + 内联进度（来自服务层 `IProgress` 的真实阶段）并保留取消入口；这类页面的其它命令用 `GlobalExceptionHandler.SafeExecuteAsync`，避免误切 `IsBusy`。
- VM 使用 CommunityToolkit 源生成器；`ICommand` 不在 getter 中每次创建；订阅外部事件的 VM 实现 `IDisposable` 并退订；后台线程事件先投递 UI 线程；`ObservableCollection` 构造时初始化一次；不使用 `ServiceLocator`；纯筛选逻辑抽为静态类。
- `DailyBriefingViewModel` 是 Singleton 例外：构造/切市场只读当天缓存，绝不自动生成模型调用；`HomePageViewModel.Dispose` 不释放它。

## 资金与交易界面不变量

- **审批 fail-closed 不可改**：交易批准走 `ShowTradeApprovalAsync`，对冲批准走 `ShowHedgeApprovalAsync`；超时 / `Esc` / 关闭窗口 / 无可用窗口一律拒绝，由 `DialogService`、`TradeConfirmationService`、`HedgeConfirmationService` 保证。只改展示，不得绕过或另建确认入口。
- **批准的是订单自己的环境**：交易与对冲批准请求携带各自环境（对冲逐腿列出），窗口按它标识实盘/测试网，不读“默认环境”。实盘二次确认挂在“启动该环境的监控”和“在实盘环境创建策略”。
- **紧急操作始终可达**：状态条与紧急停止 / 全部平仓必须在固定区域（不随内容滚出视口），覆盖全部已配置环境而非选中分组；分段失败浮层不得盖住状态条与横幅。交易监控加载失败用 Danger `StatusBanner` 就地提示，不整页替换。
- **时刻可见的孤腿**：`HedgeGroupsViewModel` 随交易台创建一次，孤腿横幅挂在页签内容之上、任何页签都可见；离开交易台后依靠 Critical 告警。不要把对冲组塞进某个环境分组或某个页签才加载。
- **懒创建、不销毁**：交易台页签与策略运行分组首次选中才创建，之后只切 `IsVisible`；分组 ViewModel 绑定各自环境的运行时，不设“全局当前环境”，也不做切换后的整体重读。策略启停、风控保存、紧急停止后的列表/状态条刷新按现有分组联动实现，不要改成跨环境刷新。
- 交易台页内操作位置、页签与分段命名（机会 / 战绩 / 估算与告警）以及“为什么没有独立套利分析页/信号检验页”见 `docs/trading.md` 第八节；不要恢复旧入口。
- **没有值就不画假值**：无价格的订单隐藏价格字段，未成交不显示均价，无强平价隐藏；强平风险只分接近/紧急；空列表不算失败（新建表单仍可操作）。紧急停止、全部平仓、解除紧急停止与风控拒单链的改动超出样式范围，须先确认。

## 样式与控件易错点

- 颜色、间距、字重、焦点环一律用 [`docs/design.md`](../../docs/design.md) 的令牌与组件；字重绑定 `{DynamicResource Weight*}`，不写字面量 `Bold`。
- **模板内本地值会被类样式静默覆盖**：`DataTemplate`/`ControlTemplate` 里带排版类的文字不要把字重/颜色写成会被覆盖的本地值，改用 `UserControl.Styles` 的具名类 + `Classes.xxx`。`tests/Architecture/TemplateStyleOverrideGuardTest` 守这条。
- v3 已删除旧 `Primary*`/`Info*` 资源键；主题资源用 `{DynamicResource}`，固定资源用 `{StaticResource}`。**不要在 C# 里用 `FindResource("字符串键")`**（键删后返回 `UnsetValue`）；样式或资源键改动后跑 `tools/verify-resource-keys.ps1` 与 `tools/contrast-audit.ps1`。
- 状态/方向/环境标签只用 `StatusTag`（`info`/`success`/`warning`/`danger`/`bullish`/`bearish` 配对的文字令牌），不要用语义主色直接压在 12% 底色上，也不要手写 `Border + TextBlock` 标签。
- 全库页签只用 `Button.underline-tab`，分段胶囊只用 `Button.period-button`；不要用 `TabControl` 改模板，不要把页签栏放进页面滚动区。
- 整块可点用 `Activation.Command`（覆盖点击与 Enter/Space），不写 `Tapped + KeyDown`；条目自绘状态的 `ListBox` 加 `plain-list`；按钮行里的 `ItemsControl` 设 `ClipToBounds="False"` 以免裁掉焦点环；图标用 `PathIcon`/SVG，不用 Emoji 或字形字符。
- **下拉刷新用 `RefreshContainer`**：桌面鼠标默认不触发下拉手势，必须开 `IsMouseEnabled="True"`；内容在刷新期间保持可见（容器随内容高度塌缩，内容被隐藏时指示器一并消失）；在 `RefreshRequested` 里用 `e.GetDeferral()`，等加载完成后 `Complete()`，否则指示器不等加载结束就收起。
- 选择控件按规则选 `CheckBox` / `ToggleSwitch` / `RadioButton`；开关只做单向绑定 + `Command`，危险方向二次确认、安全方向零确认。可编辑 `ComboBox` 下拉关闭后会全选输入，需在 `DropDownClosed` 收回到末尾；表单里的 `ComboBox` 要显式 `HorizontalAlignment="Stretch"`。
- 交易台页签内布局只由交易台提供页面外边距；行模板唯一（`Views/Components/Trading/`），窄窗换排布用容器查询，不写代码后置尺寸判断。

## 页面与导出不变量

- **AI 选股/选币**：输入 / 运行 / 结果三态互斥；`RunSelectionAsync` 是所有入口（需求、新闻、快速策略）的唯一运行入口；取消回到输入态，失败就地展示并提供重试，不弹全局框；离开页面或切换市场取消在途运行，结果不跨页保留；筛选条件文案 `AppliedCriteria` 由服务层回填，页面不拼。
- **告警**：告警历史已读时机是离开，不是进入；历史 / 未读 / 全部已读跟随当前市场，不提供市场筛选；筛选后为空与从未有告警用不同文案；规则列表不提供按规则查历史（无 RuleId）。规则行的条件列是通用模板，新增 `AlertCondition` 必须同步 `PriceAlertRule.IsUpwardCondition` / `IsDownwardCondition` / `ConditionValueText` / `RuleOptionsText`，不要在 XAML 里按条件分支。
- **雷达**：只读观察；只有资金费类机会行有「对冲」入口，没有单腿下单或“预填交易对”的半截入口；不可对冲时只写“仅观察：原因”，不显示置灰按钮。机会行的所有数字与结论取自服务层展示属性，页面不重算。雷达设置在“估算与告警”分段即时持久化，下一次扫描生效；设置改过后要有提示，扫描结果到达后清除。
- **资产总览**：只读、无手工录入、无 Hyperliquid 专用卡片；页面不重算总额/占比/折算，汇率缺失显示“—”并保留美元合计；录入校验只在 `PortfolioService` 做一次；来源逐项显示状态且互不阻断。空态横幅要给出「添加监控地址」「交易所接入」的可达入口。
- **MCP 配置**：给 `MCPServerConfig` 加字段必须同步 `EditServer` 手工复制、`LoadConfigToUI`、`SaveUIToConfig`、`HasUnsavedChanges` 四处；分析师勾选候选不按当前市场过滤。
- **Markdown**：`RichTextBlock` 必须给文档根补 `Markdown_Avalonia_MarkdownViewer` 类，并在库样式之后加本地覆盖层 `Resources/Styles/MarkdownStyles.axaml`；不要放进 `App.axaml`。
- **卡片**：`AdaptiveCardConverter.Convert` 是唯一入口（先 `LlmJsonExtractor` 再解析器链）；解析器失败按解析器隔离回退原文，不吞异常；可空数值显示 `N/A`，不拼孤立的 `%`。改卡片/改解析器后在 Debug 的卡片预览页验证，并同步 `CardPreviewSamples.All`；预览页只用假会话与临时库，不碰真实模型和历史。
- **报告导出**：Markdown 只认首个结果 JSON，JSON 原样代码块输出、前后说明与重复 JSON 不进导出；分享图/PDF 复用页面 `AnalysisReportView` + `ReportImageView` 附录，不另写摘要版式。离屏渲染必须挂进从未 `Show` 的 `Window` 做宿主、走 UI 线程、手动布局排两遍并隐藏 `Svg`，否则得到透明图或空白页；PDF 分页只看像素的纯函数 `ReportPdfPager`，分页规则改动需用真实长度数据重新目视检查。
- **IME**：`ImeCommitGuard` 用于绕过 Avalonia Win32 提交重复缺陷，随启动安装、无需按窗口处理；上游修复后才删除。它只覆盖 `Window`，在 `Popup`/`Flyout` 放输入框前需另行验证。

## 常见改动路径与验证

- 新页面/ViewModel：页面经 `ViewLocator` 注册；交易台内同一 ViewModel 的第二个视图用内联 `ContentTemplate` 例外，不进 `ViewLocator`。单文件超过 600 行由 `FileSizeGuardTest` 拦截，按现有 partial 文件拆分（如 `StrategyConfigViewModel.CreateForm.cs`、`AssetSelectionPageViewModel.Run.cs`）。
- 改模板/样式/资源：跑 `dotnet build MarketAssistant.slnx -c Debug` 与上述两个样式脚本；新增控件/样式类后检查暗色主题与对比度。
- 改交易台、导出、报告卡片、IME 绕过：除编译外按上文做对应回归（交易台/告警/资产页 VM 测试、离屏渲染目视、Debug 预览页）；构建与测试命令统一见根 [`AGENTS.md`](../../AGENTS.md)。
- 凭证与安全规则统一见根 `AGENTS.md`、[`docs/local-storage.md`](../../docs/local-storage.md) 与 [`docs/trading.md`](../../docs/trading.md) 2.3；本文件不重复。
