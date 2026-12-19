using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Applications.TrackRecord;

/// <summary>
/// AI 信号策略的影子战绩与实盘准入预检。预检只是"如果现在关闭影子模式，闸门会不会放行"的只读结论，
/// 真正的准入判定仍由风控在下单时执行。
/// </summary>
/// <param name="ShadowMode">策略当前是否处于影子模式。</param>
/// <param name="Preflight">按"已关闭影子模式"口径对当前影子战绩求得的闸门判定。</param>
public sealed record AiStrategyRecord(
    string Symbol,
    StrategyStatus Status,
    bool ShadowMode,
    ShadowPerformance Shadow,
    LivePromotionDecision Preflight);
