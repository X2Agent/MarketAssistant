using System.ComponentModel;

namespace MarketAssistant.Prediction;

[Description("预测市场事件或分类摘要。成交量与流动性单位为美元，null 表示数据源未提供。")]
public sealed class PredictionEventSummary
{
    public string Id { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public DateTimeOffset? EndDate { get; init; }
    public bool Closed { get; init; }
    public decimal? Volume24Hours { get; init; }
    public decimal? Liquidity { get; init; }
    public int MarketCount { get; init; }
    public string Source { get; init; } = string.Empty;
}

[Description("预测市场事件或分类详情。一个事件可能包含多个独立市场，不能把整个事件视为一个二元选项。")]
public sealed class PredictionEvent
{
    public string Id { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? ResolutionSource { get; init; }
    public DateTimeOffset? EndDate { get; init; }
    public bool Closed { get; init; }
    public decimal? Volume24Hours { get; init; }
    public decimal? TotalVolume { get; init; }
    public decimal? Liquidity { get; init; }
    public decimal? OpenInterest { get; init; }
    public IReadOnlyList<PredictionTag> Tags { get; init; } = [];
    public IReadOnlyList<PredictionMarket> Markets { get; init; } = [];
    public string Source { get; init; } = string.Empty;
}

public sealed class PredictionTag
{
    public string Id { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string Slug { get; init; } = string.Empty;
}

[Description("独立预测市场。价格均为 0 到 1 的概率，不是资产价格；MarketId 是该来源内市场的稳定标识。")]
public sealed class PredictionMarket
{
    public string MarketId { get; init; } = string.Empty;
    public string Question { get; init; } = string.Empty;
    public string? GroupItemTitle { get; init; }
    public string? Description { get; init; }
    public string? ResolutionSource { get; init; }
    public DateTimeOffset? EndDate { get; init; }
    public bool Closed { get; init; }
    public bool AcceptingOrders { get; init; }
    public bool NegRisk { get; init; }
    public decimal? TickSize { get; init; }
    public decimal? MinOrderSize { get; init; }
    public decimal? BestBid { get; init; }
    public decimal? BestAsk { get; init; }
    public decimal? Spread { get; init; }
    public decimal? LastTradePrice { get; init; }
    public decimal? Volume { get; init; }
    public decimal? Liquidity { get; init; }
    public IReadOnlyList<PredictionOutcome> Outcomes { get; init; } = [];
    public string Source { get; init; } = string.Empty;
}

public sealed class PredictionOutcome
{
    public string Name { get; init; } = string.Empty;
    public int Index { get; init; }
    public decimal? Price { get; init; }
    public string OutcomeId { get; init; } = string.Empty;
}

public readonly record struct PredictionMarketRef(string MarketId);

public readonly record struct PredictionOutcomeRef(string MarketId, string OutcomeId, int OutcomeIndex);

[Description("单个 outcome 的盘口。买价从高到低、卖价从低到高；Notional 为该档 Price × Size，单位美元。")]
public sealed class PredictionOrderBook
{
    public string MarketId { get; init; } = string.Empty;
    public string OutcomeId { get; init; } = string.Empty;
    public int OutcomeIndex { get; init; }
    public DateTimeOffset? ExchangeTimestamp { get; init; }
    public IReadOnlyList<PredictionPriceLevel> Bids { get; init; } = [];
    public IReadOnlyList<PredictionPriceLevel> Asks { get; init; } = [];
    public decimal? BestBid { get; init; }
    public decimal? BestAsk { get; init; }
    public decimal? Spread { get; init; }
    public decimal? LastTradePrice { get; init; }
    public decimal? TickSize { get; init; }
    public decimal? MinOrderSize { get; init; }
    public bool NegRisk { get; init; }
    public string Source { get; init; } = string.Empty;
}

public sealed class PredictionPriceLevel
{
    public decimal Price { get; init; }
    public decimal Size { get; init; }
    public decimal Notional { get; init; }
}

[Description("单个 outcome 在完整时间窗内的概率历史，按 Timestamp 升序返回。")]
public sealed class PredictionPriceHistory
{
    public string MarketId { get; init; } = string.Empty;
    public string OutcomeId { get; init; } = string.Empty;
    public int OutcomeIndex { get; init; }
    public DateTimeOffset WindowStart { get; init; }
    public DateTimeOffset WindowEnd { get; init; }
    public IReadOnlyList<PredictionPricePoint> Points { get; init; } = [];
    public string Source { get; init; } = string.Empty;
}

public sealed class PredictionPricePoint
{
    public DateTimeOffset Timestamp { get; init; }
    public decimal Price { get; init; }
    public int? ResolutionSeconds { get; init; }
}

[Description("预测市场结算状态。PayoutPerShare 为每份额应付金额（1 表示全额兑付），只有来源明确提供时才存在；IsWinner 只在来源给出胜负状态时存在。")]
public sealed class PredictionResolution
{
    public string MarketId { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public DateTimeOffset? ResolvedAt { get; init; }
    public DateTimeOffset? ExpectedSettlementTime { get; init; }
    public bool WasDisputed { get; init; }
    public IReadOnlyList<PredictionOutcomeResolution> Outcomes { get; init; } = [];
    public string Source { get; init; } = string.Empty;
}

public sealed class PredictionOutcomeResolution
{
    public int OutcomeIndex { get; init; }
    public bool? IsWinner { get; init; }
    public decimal? PayoutPerShare { get; init; }
}

public sealed class PredictionResult<T>
{
    public T Data { get; init; } = default!;
    public DateTimeOffset AsOf { get; init; } = DateTimeOffset.UtcNow;
}
