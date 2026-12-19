using System.ComponentModel;
using MarketAssistant.Agents.Tools.Abstractions;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Prediction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Agents.Tools.Prediction;

/// <summary>
/// 预测市场公共只读工具。价格均表示 0–1 的事件概率，不包含下注、签名、钱包或账户能力。
/// </summary>
public sealed class PredictionTools(
    IPredictionMarketSource client,
    ILogger<PredictionTools> logger) : IPredictionDataTools
{
    private const int MaxSearchLimit = 20;
    private const int MaxBatchMarkets = 20;
    private const int MaxOrderBookDepth = 20;
    private const int MaxHistoryDays = 30;

    [Description("搜索或列出 Polymarket 预测市场事件。关键词走公共搜索；无关键词时按 24 小时成交量列出。返回事件 ID/slug、状态、截止时间、成交量和子市场数量；需要具体候选市场与 outcome 标识时再调用 GetEventDetails。")]
    public async Task<PredictionResult<IReadOnlyList<PredictionEventSummary>>> SearchEventsAsync(
        [Description("事件关键词；留空则列出热门事件")] string? query = null,
        [Description("是否包含已关闭事件，默认 false")] bool includeClosed = false,
        [Description("返回数量，默认 10，最大 20")] int limit = 10,
        CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync(
            "搜索预测事件", query ?? "热门", logger,
            _ => client.SearchEventsAsync(
                query, categorySlug: null, includeClosed, Math.Clamp(limit, 1, MaxSearchLimit), cancellationToken),
            cancellationToken);
    }

    [Description("按事件 ID 或 slug 获取预测事件规则、结算来源及其全部独立市场。多候选事件必须绑定具体市场与 outcome，不能把整个事件当成一个二元问题。")]
    public async Task<PredictionResult<PredictionEvent?>> GetEventDetailsAsync(
        [Description("Polymarket 事件数字 ID 或 slug")] string eventIdOrSlug,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(eventIdOrSlug))
            throw new FriendlyException("请提供预测事件的 ID 或 slug。");
        eventIdOrSlug = eventIdOrSlug.Trim();

        return await ToolExecutor.ExecuteAsync(
            "获取预测事件详情", eventIdOrSlug, logger,
            _ => client.GetEventAsync(eventIdOrSlug, cancellationToken), cancellationToken);
    }

    [Description("获取一个 outcome 的实时订单簿，返回按价格排序的买卖档位、best bid/ask、价差与交易所时间。marketId 与 outcomeId 必须从 GetEventDetails 取得：marketId 为 conditionId，outcomeId 为 CLOB tokenId。")]
    public async Task<PredictionResult<PredictionOrderBook?>> GetOrderBookAsync(
        [Description("市场标识：Polymarket 的 conditionId")] string marketId,
        [Description("outcome 序号：0 为第一个（通常 Yes/Up），1 为第二个（通常 No/Down）")] int outcomeIndex,
        [Description("具体 outcome 的来源内标识：Polymarket 的 tokenId")] string outcomeId,
        [Description("每侧返回档数，默认 5，最大 20")] int depth = 5,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(marketId) || string.IsNullOrWhiteSpace(outcomeId) || outcomeIndex is not (0 or 1))
            throw new FriendlyException("请提供有效的 marketId、outcomeId 与 outcomeIndex（0 或 1）。");
        var outcome = new PredictionOutcomeRef(marketId.Trim(), outcomeId.Trim(), outcomeIndex);

        return await ToolExecutor.ExecuteAsync(
            "获取预测盘口", outcomeId, logger,
            _ => client.GetOrderBookAsync(
                outcome, Math.Clamp(depth, 1, MaxOrderBookDepth), cancellationToken),
            cancellationToken);
    }

    [Description("获取一个 outcome 在完整时间窗内的小时级概率历史，点位按时间升序返回。marketId 与 outcomeId 从 GetEventDetails 取得：conditionId / tokenId。")]
    public async Task<PredictionResult<PredictionPriceHistory>> GetProbabilityHistoryAsync(
        [Description("市场标识：Polymarket 的 conditionId")] string marketId,
        [Description("outcome 序号：0 为第一个（通常 Yes/Up），1 为第二个（通常 No/Down）")] int outcomeIndex,
        [Description("具体 outcome 的来源内标识：Polymarket 的 tokenId")] string outcomeId,
        [Description("回看天数，默认 7，最大 30；固定 1 小时桶")] int days = 7,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(marketId) || string.IsNullOrWhiteSpace(outcomeId) || outcomeIndex is not (0 or 1))
            throw new FriendlyException("请提供有效的 marketId、outcomeId 与 outcomeIndex（0 或 1）。");
        var outcome = new PredictionOutcomeRef(marketId.Trim(), outcomeId.Trim(), outcomeIndex);

        return await ToolExecutor.ExecuteAsync(
            "获取预测概率历史", outcomeId, logger,
            _ => client.GetPriceHistoryAsync(
                outcome, Math.Clamp(days, 1, MaxHistoryDays), cancellationToken),
            cancellationToken);
    }

    [Description("按市场标识（最多 20 个）获取结算生命周期与结果。只有来源明确给出时才返回每份赔付或获胜标记；字段为 null 表示数据源未提供，不能推断为 0 或未结算。查无记录返回空列表。")]
    public async Task<PredictionResult<IReadOnlyList<PredictionResolution>>> GetResolutionStateAsync(
        [Description("市场标识列表：Polymarket 的 conditionId；一次最多 20 个")] IReadOnlyList<string> marketIds,
        CancellationToken cancellationToken = default)
    {
        if (marketIds is null || marketIds.Count is 0 or > MaxBatchMarkets || marketIds.Any(string.IsNullOrWhiteSpace))
            throw new FriendlyException($"请提供 1–{MaxBatchMarkets} 个非空市场标识；超过上限或包含空值时不会查询。");
        var normalizedIds = marketIds.Select(id => id.Trim()).ToArray();
        PredictionMarketRef[] markets = [.. normalizedIds.Select(id => new PredictionMarketRef(id))];

        return await ToolExecutor.ExecuteAsync(
            "获取预测结算状态", string.Join(',', normalizedIds), logger,
            _ => client.GetResolutionsAsync(markets, cancellationToken), cancellationToken);
    }

    public IEnumerable<AIFunction> GetFunctions()
    {
        yield return AIFunctionFactory.Create(SearchEventsAsync);
        yield return AIFunctionFactory.Create(GetEventDetailsAsync);
        yield return AIFunctionFactory.Create(GetOrderBookAsync);
        yield return AIFunctionFactory.Create(GetProbabilityHistoryAsync);
        yield return AIFunctionFactory.Create(GetResolutionStateAsync);
    }
}
