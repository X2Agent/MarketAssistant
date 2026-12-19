namespace MarketAssistant.Prediction;

/// <summary>
/// 预测市场只读来源契约。实现只负责取数与口径映射，不做持久化、交易或业务编排。
/// </summary>
public interface IPredictionMarketSource
{
    Task<PredictionResult<IReadOnlyList<PredictionEventSummary>>> SearchEventsAsync(
        string? query, string? categorySlug, bool includeClosed, int limit, CancellationToken cancellationToken = default);

    /// <summary>平台顶层分类标签；Gamma 仅提供 tags 接口（无独立的 category/subcategory 树接口），标签由 /tags/{id} 拉取。</summary>
    Task<PredictionResult<IReadOnlyList<PredictionTag>>> GetCategoriesAsync(CancellationToken cancellationToken = default);

    Task<PredictionResult<PredictionEvent?>> GetEventAsync(
        string eventIdOrSlug, CancellationToken cancellationToken = default);

    Task<PredictionResult<PredictionOrderBook?>> GetOrderBookAsync(
        PredictionOutcomeRef outcome, int depth, CancellationToken cancellationToken = default);

    Task<PredictionResult<PredictionPriceHistory>> GetPriceHistoryAsync(
        PredictionOutcomeRef outcome, int days, CancellationToken cancellationToken = default);

    Task<PredictionResult<IReadOnlyList<PredictionResolution>>> GetResolutionsAsync(
        IReadOnlyList<PredictionMarketRef> markets, CancellationToken cancellationToken = default);
}
