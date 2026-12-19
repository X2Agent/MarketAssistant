using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.AlertCenter;

/// <summary>
/// 告警级别：Info（信号/状态变化）、Warning（风险预警）、Critical（紧急，需立即关注）。
/// </summary>
public enum AlertLevel
{
    Info,

    Warning,

    Critical
}

/// <summary>
/// 告警来源：价格告警规则、风险评估器、AI 信号、系统内部、套利雷达观察到的机会。
/// 枚举值以整数持久化到 alert_events.source，新增成员只能追加在末尾。
/// </summary>
public enum AlertSource
{
    PriceAlert,

    Risk,

    Signal,

    System,

    Opportunity
}

/// <summary>
/// 告警对交易的影响强度。RequireConfirmation 表示该标的的 AI 交易信号在告警触发期间
/// 升级为需人工确认（告警事件 ≠ 交易指令，不自动下单）。
/// </summary>
public enum AlertTradingImpact
{
    None,

    RequireConfirmation
}

/// <summary>
/// 统一告警事件。除 IsRead/OccurrenceCount 外均为不可变快照。
/// </summary>
public sealed class AlertEvent
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public MarketType MarketType { get; init; } = MarketType.AShare;

    /// <summary>标的代码（系统级告警可为空）。</summary>
    public string Symbol { get; init; } = string.Empty;

    public AlertLevel Level { get; init; } = AlertLevel.Warning;

    public AlertSource Source { get; init; }

    public string Title { get; init; } = string.Empty;

    public string Content { get; init; } = string.Empty;

    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;

    public bool IsRead { get; set; }

    public AlertTradingImpact TradingImpact { get; init; } = AlertTradingImpact.None;

    /// <summary>合并窗口内重复触发的累计次数（首次为 1）。</summary>
    public int OccurrenceCount { get; set; } = 1;

    /// <summary>
    /// 告警作用域：空 = 标的级（对所有交易环境生效）；非空 = 交易环境分区键，只对该环境生效。
    /// 两个环境各自的同类告警（如两个账户的强平预警）按作用域分别合并、分别登记与解除联动门，
    /// 一个环境的告警解除不会放开另一个环境的门。
    /// </summary>
    public string Scope { get; init; } = string.Empty;

    /// <summary>
    /// 去重键：同类告警（同来源/市场/标的/标题/作用域）在合并窗口内只产生一条记录。
    /// </summary>
    public string DedupeKey => BuildDedupeKey(Source, MarketType, Symbol, Title, Scope);

    public static string BuildDedupeKey(
        AlertSource source, MarketType marketType, string symbol, string title, string scope = "") =>
        $"{source}:{marketType}:{NormalizeSymbol(symbol)}:{title}:{scope}";

    /// <summary>标的归一：交易所代码大写；链上代币规范键（含 ':'，Solana 地址区分大小写）保持原样，大写后无法还原。</summary>
    public static string NormalizeSymbol(string symbol)
    {
        var trimmed = symbol?.Trim() ?? string.Empty;
        return CryptoAssetRef.IsChainToken(trimmed) ? trimmed : trimmed.ToUpperInvariant();
    }

    // ---- 展示辅助（UI 历史列表绑定用）----

    /// <summary>本地时间展示文本。</summary>
    public string LocalTimeText => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    /// <summary>级别文本。</summary>
    public string LevelText => Level switch
    {
        AlertLevel.Critical => "紧急",
        AlertLevel.Warning => "警告",
        _ => "提示"
    };

    /// <summary>合并次数展示文本（首次触发不显示）。</summary>
    public string OccurrenceText => OccurrenceCount > 1 ? $"已发生 {OccurrenceCount} 次" : string.Empty;

    /// <summary>标的展示文本（系统级告警无标的）。</summary>
    public string SymbolText => string.IsNullOrWhiteSpace(Symbol) ? "系统" : CryptoAssetRef.ToDisplayCode(Symbol);

    /// <summary>是否来自套利雷达（历史列表据此提供「查看雷达」入口）。</summary>
    public bool IsOpportunity => Source == AlertSource.Opportunity;

    /// <summary>所属市场展示文本。</summary>
    public string MarketTypeText => MarketType switch
    {
        MarketType.Crypto => "虚拟币",
        MarketType.Prediction => "预测",
        _ => "A股"
    };

    public bool IsLevelInfo => Level == AlertLevel.Info;

    public bool IsLevelWarning => Level == AlertLevel.Warning;

    public bool IsLevelCritical => Level == AlertLevel.Critical;
}