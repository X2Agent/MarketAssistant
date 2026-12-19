using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>
/// 策略配置 - 新建策略表单：场景与风险档案、三类场景的参数、校验与创建。
/// 与策略列表、风险设置、监控状态（主文件）共用同一个 ViewModel，拆分只为控制单文件长度。
/// </summary>
public partial class StrategyConfigViewModel
{
    [ObservableProperty] private string _newSymbol = string.Empty;
    [ObservableProperty] private string _selectedSymbol = string.Empty;
    [ObservableProperty] private bool _isLoadingSymbols;
    [ObservableProperty] private string _symbolLoadError = string.Empty;

    public ObservableCollection<string> TradingSymbols { get; } = [];
    public ObservableCollection<string> FilteredTradingSymbols { get; } = [];
    public bool HasTradingSymbols => TradingSymbols.Count > 0;
    public bool HasSymbolLoadError => !string.IsNullOrWhiteSpace(SymbolLoadError);
    public bool CanCreateStrategy => HasTradingSymbols && !IsLoadingSymbols;
    public bool ShowSymbolEmptyState => !IsLoadingSymbols && !HasTradingSymbols && !HasSymbolLoadError;

    partial void OnSymbolLoadErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasSymbolLoadError));
        OnPropertyChanged(nameof(ShowSymbolEmptyState));
    }

    partial void OnNewSymbolChanged(string value)
    {
        FilteredTradingSymbols.Clear();
        foreach (var symbol in TradingSymbols.Where(symbol =>
                     symbol.Contains(value.Trim(), StringComparison.OrdinalIgnoreCase)))
            FilteredTradingSymbols.Add(symbol);

        if (!string.Equals(SelectedSymbol, value, StringComparison.OrdinalIgnoreCase))
            SelectedSymbol = string.Empty;
    }

    partial void OnSelectedSymbolChanged(string value)
    {
        if (!string.IsNullOrEmpty(value))
            NewSymbol = value;
    }

    partial void OnIsLoadingSymbolsChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCreateStrategy));
        OnPropertyChanged(nameof(ShowSymbolEmptyState));
    }

    private async Task LoadTradingSymbolsAsync()
    {
        IsLoadingSymbols = true;
        SymbolLoadError = string.Empty;
        try
        {
            var symbols = _instruments is null
                ? throw new NotSupportedException($"{TradingEnvironmentService.GetDisplayName(Environment)} 不支持查询可交易对")
                : await _instruments.GetTradableSymbolsAsync();
            TradingSymbols.Clear();
            foreach (var symbol in symbols)
                TradingSymbols.Add(symbol);
            OnPropertyChanged(nameof(HasTradingSymbols));
            OnNewSymbolChanged(NewSymbol);
        }
        catch (Exception ex)
        {
            TradingSymbols.Clear();
            OnPropertyChanged(nameof(HasTradingSymbols));
            SymbolLoadError = ErrorMessageMapper.GetUserFriendlyMessageWithContext(ex, "加载交易所交易对");
            Logger?.LogWarning(ex, "加载 {Environment} 交易对失败", TradingEnvironmentService.GetDisplayName(Environment));
        }
        finally
        {
            IsLoadingSymbols = false;
        }
    }

    [RelayCommand]
    private async Task RetryLoadTradingSymbolsAsync()
    {
        _symbolsLoadTask = LoadTradingSymbolsAsync();
        await _symbolsLoadTask;
    }

    private string? ResolveTradingSymbol()
    {
        if (!string.IsNullOrEmpty(SelectedSymbol) &&
            TradingSymbols.Contains(SelectedSymbol, StringComparer.OrdinalIgnoreCase))
            return SelectedSymbol;

        var symbol = TradingSymbols.FirstOrDefault(candidate =>
            string.Equals(candidate, NewSymbol.Trim(), StringComparison.OrdinalIgnoreCase));
        if (symbol is not null)
            return symbol;

        ValidationError = "请从当前交易所支持的交易对中选择";
        return null;
    }

    /// <summary>当前选择的场景卡片（UI 唯一创建入口：智能策略 / 省心定投 / 区间网格）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAISmartScenario), nameof(IsDCAScenario), nameof(IsGridScenario))]
    private ScenarioKind _selectedScenario = ScenarioKind.AISmart;

    /// <summary>当前选择的风险档案，驱动场景参数预填与引擎兜底护栏。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConservativeProfile), nameof(IsBalancedProfile), nameof(IsAggressiveProfile))]
    private RiskProfile _selectedProfile = RiskProfile.Balanced;

    partial void OnSelectedScenarioChanged(ScenarioKind value) => ApplyScenarioPreset();

    partial void OnSelectedProfileChanged(RiskProfile value) => ApplyScenarioPreset();

    public bool IsAISmartScenario
    {
        get => SelectedScenario == ScenarioKind.AISmart;
        set { if (value) SelectedScenario = ScenarioKind.AISmart; }
    }

    public bool IsDCAScenario
    {
        get => SelectedScenario == ScenarioKind.DCA;
        set { if (value) SelectedScenario = ScenarioKind.DCA; }
    }

    public bool IsGridScenario
    {
        get => SelectedScenario == ScenarioKind.Grid;
        set { if (value) SelectedScenario = ScenarioKind.Grid; }
    }

    public bool IsConservativeProfile
    {
        get => SelectedProfile == RiskProfile.Conservative;
        set { if (value) SelectedProfile = RiskProfile.Conservative; }
    }

    public bool IsBalancedProfile
    {
        get => SelectedProfile == RiskProfile.Balanced;
        set { if (value) SelectedProfile = RiskProfile.Balanced; }
    }

    public bool IsAggressiveProfile
    {
        get => SelectedProfile == RiskProfile.Aggressive;
        set { if (value) SelectedProfile = RiskProfile.Aggressive; }
    }

    // ---- 智能策略（AI）参数 ----
    [ObservableProperty] private string _aiBudgetUsdt = string.Empty;
    [ObservableProperty] private string _aiIntervalSeconds = string.Empty;
    [ObservableProperty] private string _aiConfidenceThreshold = string.Empty;
    [ObservableProperty] private string _aiMaxPositionPercent = string.Empty;
    [ObservableProperty] private string _aiStopLossPercent = string.Empty;
    [ObservableProperty] private string _aiTakeProfitPercent = string.Empty;
    [ObservableProperty] private bool _isAiTrailingExit;

    /// <summary>当前环境的交易所是否支持交易所侧追踪止损；不支持时出场方式里的「追踪止损」不可选。</summary>
    public bool SupportsTrailingStop => _exchangeClient.SupportsTrailingStop;

    /// <summary>追踪止损不可用的原因：表单里显示，创建时也用它拒绝，两处口径一致。</summary>
    public string TrailingStopUnsupportedMessage =>
        $"{_exchangeClient.ExchangeName} 暂不支持交易所侧追踪止损，请改用固定止盈止损";

    [ObservableProperty] private string _aiTrailingPercent = string.Empty;
    [ObservableProperty] private bool _aiShadowMode;

    /// <summary>maker 优先：先挂 post-only 限价，拒单立即回退市价（省 maker/taker 费率差）。</summary>
    [ObservableProperty] private bool _aiMakerFirst;
    [ObservableProperty] private OrderSide _aiSide = OrderSide.Buy;

    [ObservableProperty] private bool _isCreating;

    /// <summary>
    /// 表单校验错误信息。非空时显示在创建按钮旁。
    /// </summary>
    [ObservableProperty] private string _validationError = string.Empty;

    // ---- 网格参数 ----
    [ObservableProperty] private string _gridUpperPrice = string.Empty;
    [ObservableProperty] private string _gridLowerPrice = string.Empty;
    [ObservableProperty] private string _gridCount = "10";
    [ObservableProperty] private string _gridQuantityPerGrid = string.Empty;
    [ObservableProperty] private string _gridStopLossPrice = string.Empty;
    [ObservableProperty] private string _gridTakeProfitPrice = string.Empty;

    // ---- DCA 参数 ----
    [ObservableProperty] private string _dcaIntervalSeconds = "86400";
    [ObservableProperty] private string _dcaAmountPerInterval = string.Empty;
    [ObservableProperty] private string _dcaMaxBuyPrice = string.Empty;
    [ObservableProperty] private string _dcaDoubleBuyBelowPrice = string.Empty;
    [ObservableProperty] private string _dcaTakeProfitPercent = string.Empty;
    [ObservableProperty] private string _dcaStopLossPercent = string.Empty;
    [ObservableProperty] private bool _dcaStopLossSellOut;

    /// <summary>
    /// 按当前风险档案与场景预填表单参数（网格区间需现价，仅预填格数）。
    /// </summary>
    private void ApplyScenarioPreset()
    {
        switch (SelectedScenario)
        {
            case ScenarioKind.AISmart:
                var ai = ScenarioPresets.GetAISignalPreset(SelectedProfile);
                AiIntervalSeconds = ai.AnalysisIntervalSeconds.ToString();
                AiConfidenceThreshold = ai.ConfidenceThreshold.ToString();
                AiMaxPositionPercent = ai.MaxPositionPercent.ToString(CultureInfo.InvariantCulture);
                AiStopLossPercent = ai.StopLossPercent.ToString(CultureInfo.InvariantCulture);
                AiTakeProfitPercent = ai.TakeProfitPercent.ToString(CultureInfo.InvariantCulture);
                // 预设跟随场所能力：不支持追踪止损的场所不预选追踪出场（激进档预设默认是追踪出场）
                IsAiTrailingExit = ai.ExitStyle == ExitStyle.TrailingStop && SupportsTrailingStop;
                AiTrailingPercent = ai.TrailingPercent.ToString(CultureInfo.InvariantCulture);
                break;

            case ScenarioKind.DCA:
                var dca = ScenarioPresets.GetDcaPreset(SelectedProfile);
                DcaIntervalSeconds = dca.IntervalSeconds.ToString();
                DcaTakeProfitPercent = dca.TakeProfitPercent.ToString(CultureInfo.InvariantCulture);
                DcaStopLossPercent = dca.StopLossPercent.ToString(CultureInfo.InvariantCulture);
                DcaStopLossSellOut = dca.StopLossSellOut;
                break;

            case ScenarioKind.Grid:
                GridCount = ScenarioPresets.GetGridPreset(SelectedProfile).GridCount.ToString();
                break;
        }
    }

    [RelayCommand]
    private async Task CreateStrategyAsync()
    {
        if (!_isEnvironmentConfigured())
        {
            ValidationError = $"{TradingEnvironmentService.GetDisplayName(Environment)} 尚未配置 API 密钥，请先在交易台右上角「交易所接入」中完成配置，再创建策略。";
            return;
        }

        if (_symbolsLoadTask is not null)
            await _symbolsLoadTask;

        var symbol = ResolveTradingSymbol();
        if (symbol is null)
            return;

        await SafeExecuteAsync(async () =>
        {
            ValidationError = string.Empty;

            TradingStrategy? strategy;
            try
            {
                strategy = SelectedScenario switch
                {
                    ScenarioKind.AISmart => BuildAISignalStrategy(symbol),
                    ScenarioKind.DCA => BuildDCAStrategy(symbol),
                    ScenarioKind.Grid => BuildGridStrategy(symbol),
                    _ => null
                };
            }
            catch (FormatException ex)
            {
                ValidationError = ex.Message;
                return;
            }

            if (strategy == null)
                return; // 校验失败，ValidationError 已设置

            // 实盘二次确认：策略创建后立即启动并用真实资金下单（影子模式的 AI 策略不下真单，免确认）。
            // 这一次确认同时覆盖随之拉起的引擎，下面启动引擎时不再重复确认
            var confirmedRealMoney = !Environment.IsTestnet && !IsShadowStrategy(strategy);
            if (confirmedRealMoney)
            {
                var pendingResumeNote = PendingResumeCount > 0
                    ? $"该环境另有 {PendingResumeCount} 条标记为运行中的策略尚未恢复，创建后会一并开始执行。\n\n"
                    : string.Empty;
                var confirmed = await _dialogService.ShowConfirmationAsync(
                    "在实盘环境创建策略",
                    $"环境：{TradingEnvironmentService.GetDisplayName(Environment)}\n\n" +
                    "这是实盘环境：策略创建后会立即启动，并用真实资金按价格条件自动下单。\n\n" +
                    pendingResumeNote +
                    "是否创建？",
                    "创建策略",
                    "取消",
                    destructive: true);
                if (!confirmed)
                    return;
            }

            // 先让引擎运行起来再落库：紧急停止等原因导致引擎起不来时，不留下一条运行中却没人执行的策略
            try
            {
                if (!await EnsureMonitorRunningAsync(strategy, confirmedByCaller: confirmedRealMoney))
                    return;
            }
            catch (Exception ex)
            {
                ValidationError = ErrorMessageMapper.GetUserFriendlyMessage(ex);
                return;
            }

            await _strategyService.SaveStrategyAsync(strategy);
            Strategies.Insert(0, strategy);

            // 安全警示必须显式可见：本应用没有交易所原生条件单兜底，
            // 止损/止盈/追踪止损全部由客户端按秒轮询执行，进程退出或网络中断期间不生效
            _notificationService.ShowWarning(
                "注意：止损/止盈/追踪止损由本程序每秒轮询执行，程序退出或断网期间不会触发，请勿完全依赖程序止损。");

            ClearForm();
            await LoadAiStrategiesAsync();
        }, "创建策略");
    }

    private static bool IsShadowStrategy(TradingStrategy strategy) =>
        strategy.Type == StrategyType.AISignal
        && AISignalParams.TryFromJson(strategy.CustomParams, out var parameters)
        && parameters is { ShadowMode: true };

    /// <summary>构建智能策略（AI 信号）。止损/止盈价由 AI 决策给出，此处仅保存档案预设约束。</summary>
    private TradingStrategy? BuildAISignalStrategy(string symbol)
    {
        if (!decimal.TryParse(AiBudgetUsdt, NumberStyles.Float, CultureInfo.InvariantCulture, out var budget) || budget <= 0)
        {
            ValidationError = "请填写有效的单次开仓预算（USDT）";
            return null;
        }
        if (budget < RiskConfig.MinOrderAmount)
        {
            ValidationError = $"预算 {budget:F2} USDT 低于最小下单金额 {RiskConfig.MinOrderAmount:F2} USDT，容易被交易所拒绝";
            return null;
        }

        // 能力闸门的第一道（第二道在 ExchangeConditionOrderService）：场所不支持追踪止损时拒绝创建，
        // 不能让用户以为交易所侧有追踪保护。表单里该选项在不支持的环境已不可选，这里再兜一道
        if (IsAiTrailingExit && !SupportsTrailingStop)
        {
            ValidationError = TrailingStopUnsupportedMessage;
            return null;
        }

        var aiParams = new AISignalParams
        {
            RiskProfile = SelectedProfile.ToString(),
            BudgetUsdt = budget,
            AnalysisIntervalSeconds = ParseIntOr(AiIntervalSeconds, 600),
            ConfidenceThreshold = ParseIntOr(AiConfidenceThreshold, 65),
            MaxPositionPercent = ParseDecimalOr(AiMaxPositionPercent, 10),
            StopLossPercent = ParseDecimalOr(AiStopLossPercent, 8),
            TakeProfitPercent = ParseDecimalOr(AiTakeProfitPercent, 15),
            ExitStyle = IsAiTrailingExit ? "TrailingStop" : "FixedStop",
            TrailingPercent = ParseDecimalOr(AiTrailingPercent, 5),
            ShadowMode = AiShadowMode,
            EntryOrderStyle = AiMakerFirst ? "MakerFirst" : "Market"
        };

        return new TradingStrategy
        {
            Symbol = symbol,
            Type = StrategyType.AISignal,
            Status = StrategyStatus.Active,
            Side = AiSide,
            // AI 场景的 Quantity 语义为单次开仓预算（USDT），实际下单量由执行器按置信度换算
            Quantity = budget,
            MaxPositionPercent = aiParams.MaxPositionPercent,
            CustomParams = JsonSerializer.Serialize(aiParams)
        };
    }

    /// <summary>构建省心定投策略。金额必须满足交易所最小下单金额，避免被拒后策略自动暂停。</summary>
    private TradingStrategy? BuildDCAStrategy(string symbol)
    {
        if (!decimal.TryParse(DcaAmountPerInterval, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        {
            ValidationError = "请填写有效的定投金额（USDT）";
            return null;
        }
        if (amount < RiskConfig.MinOrderAmount)
        {
            ValidationError = $"定投金额 {amount:F2} USDT 低于最小下单金额 {RiskConfig.MinOrderAmount:F2} USDT，会被交易所拒绝";
            return null;
        }

        var dcaParams = new DCAParams
        {
            RiskProfile = SelectedProfile.ToString(),
            AmountPerInterval = amount,
            IntervalSeconds = ParseIntOr(DcaIntervalSeconds, 86400),
            MaxBuyPrice = ParseDecimalOr(DcaMaxBuyPrice, 0),
            DoubleBuyBelowPrice = ParseDecimalOr(DcaDoubleBuyBelowPrice, 0),
            TakeProfitPercent = ParseDecimalOr(DcaTakeProfitPercent, 0),
            StopLossPercent = ParseDecimalOr(DcaStopLossPercent, 0),
            StopLossSellOut = DcaStopLossSellOut
        };

        return new TradingStrategy
        {
            Symbol = symbol,
            Type = StrategyType.DCA,
            Status = StrategyStatus.Active,
            Side = OrderSide.Buy,
            TriggerPrice = dcaParams.MaxBuyPrice,
            // DCA 的 Quantity 存储每次定投的 USDT 金额（代币数量在执行时按实时价格换算）
            Quantity = amount,
            CustomParams = JsonSerializer.Serialize(dcaParams)
        };
    }

    /// <summary>构建区间网格策略。校验间距覆盖双边手续费，破网护栏未填时按档案百分比自动生成。</summary>
    private TradingStrategy? BuildGridStrategy(string symbol)
    {
        if (!decimal.TryParse(GridUpperPrice, NumberStyles.Float, CultureInfo.InvariantCulture, out var upper) ||
            !decimal.TryParse(GridLowerPrice, NumberStyles.Float, CultureInfo.InvariantCulture, out var lower) ||
            !int.TryParse(GridCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var gridCount) ||
            !decimal.TryParse(GridQuantityPerGrid, NumberStyles.Float, CultureInfo.InvariantCulture, out var qtyPerGrid))
        {
            ValidationError = "请填写完整的网格参数（上界价格、下界价格、网格数量、每格数量）";
            return null;
        }
        if (upper <= lower || gridCount < 2 || qtyPerGrid <= 0)
        {
            ValidationError = "网格参数无效：上界须高于下界，网格数量 ≥ 2，每格数量 > 0";
            return null;
        }

        // 间距必须覆盖双边手续费（单边 0.1%），否则每格利润被手续费吃掉
        var midPrice = (upper + lower) / 2m;
        var spacingPercent = midPrice > 0 ? (upper - lower) / gridCount / midPrice * 100m : 0;
        if (spacingPercent < 0.2m)
        {
            ValidationError = $"网格间距 {spacingPercent:F3}% 低于双边手续费（0.2%），请加宽区间或减少格数";
            return null;
        }

        var gridPreset = ScenarioPresets.GetGridPreset(SelectedProfile);
        var gridParams = new GridTradingParams
        {
            RiskProfile = SelectedProfile.ToString(),
            UpperPrice = upper,
            LowerPrice = lower,
            GridCount = gridCount,
            QuantityPerGrid = qtyPerGrid,
            // 破网护栏未填时按风险档案百分比自动生成，保证护栏永不缺失
            StopLossPrice = ParseDecimalOrNullable(GridStopLossPrice) ?? lower * (1 - gridPreset.BreakoutStopLossPercent / 100m),
            TakeProfitPrice = ParseDecimalOrNullable(GridTakeProfitPrice) ?? upper * (1 + gridPreset.BreakoutTakeProfitPercent / 100m)
        };

        return new TradingStrategy
        {
            Symbol = symbol,
            Type = StrategyType.GridTrading,
            Status = StrategyStatus.Active,
            Side = OrderSide.Buy,
            TriggerPrice = lower,
            Quantity = qtyPerGrid,
            CustomParams = JsonSerializer.Serialize(gridParams)
        };
    }

    /// <summary>
    /// 按当前价与风险档案自动生成网格区间（含破网护栏），消除手工定价门槛。
    /// </summary>
    [RelayCommand]
    private async Task GenerateGridRangeAsync()
    {
        if (_symbolsLoadTask is not null)
            await _symbolsLoadTask;

        var symbol = ResolveTradingSymbol();
        if (symbol is null)
            return;
        if (!decimal.TryParse(GridQuantityPerGrid, NumberStyles.Float, CultureInfo.InvariantCulture, out var qtyPerGrid) || qtyPerGrid <= 0)
        {
            ValidationError = "请先填写每格数量，再生成网格区间";
            return;
        }

        await SafeExecuteAsync(async () =>
        {
            ValidationError = string.Empty;
            var lastPrice = await _portfolioService.GetLatestPriceAsync(symbol);
            if (lastPrice is not > 0)
            {
                ValidationError = $"无法获取 {symbol} 当前价格，请检查交易对或手动填写区间";
                return;
            }

            var gridParams = ScenarioPresets.CreateGridParams(SelectedProfile, lastPrice.Value, qtyPerGrid);
            GridUpperPrice = gridParams.UpperPrice.ToString(CultureInfo.InvariantCulture);
            GridLowerPrice = gridParams.LowerPrice.ToString(CultureInfo.InvariantCulture);
            GridCount = gridParams.GridCount.ToString();
            GridStopLossPrice = gridParams.StopLossPrice?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            GridTakeProfitPrice = gridParams.TakeProfitPrice?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        }, "生成网格区间");
    }

    private static int ParseIntOr(string? text, int fallback)
    {
        if (string.IsNullOrWhiteSpace(text))
            return fallback;
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0)
            return value;
        throw new FormatException("非空整数参数必须是大于 0 的有效整数");
    }

    private static decimal ParseDecimalOr(string? text, decimal fallback) => ParseDecimalOrNullable(text) ?? fallback;

    private static decimal? ParseDecimalOrNullable(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0)
            return value;
        throw new FormatException("非空数值参数必须是大于 0 的有效数字，不能包含其他字符");
    }

    [RelayCommand]
    private void ToggleCreateForm()
    {
        IsCreating = !IsCreating;
        if (!IsCreating) ClearForm();
    }

    private void ClearForm()
    {
        SelectedSymbol = string.Empty;
        NewSymbol = string.Empty;
        GridUpperPrice = string.Empty;
        GridLowerPrice = string.Empty;
        GridQuantityPerGrid = string.Empty;
        GridStopLossPrice = string.Empty;
        GridTakeProfitPrice = string.Empty;
        DcaAmountPerInterval = string.Empty;
        DcaMaxBuyPrice = string.Empty;
        DcaDoubleBuyBelowPrice = string.Empty;
        AiBudgetUsdt = string.Empty;
        AiShadowMode = false;
        AiMakerFirst = false;
        ValidationError = string.Empty;
        IsCreating = false;
        ApplyScenarioPreset();
    }
}
