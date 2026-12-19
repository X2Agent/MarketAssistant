using MarketAssistant.Services.Archive;

namespace MarketAssistant.Applications.TrackRecord;

/// <summary>归档判断与可空追踪标记；null 为未追踪，暂停记录仍保留。</summary>
public sealed record TrackedOpinion(ReportSummary Report, bool? IsPaused);

/// <summary>一份报告内单个来源的只读逐信号复盘。</summary>
public sealed record SignalReview(
    string Source,
    SignalDirection? Direction,
    SignalReviewStatus Status,
    SignalRecord Signal,
    SignalOutcome? Outcome,
    string Explanation);

/// <summary>单条信号复盘状态；链上 DEX 与 A 股不套用 CEX Crypto 收益口径。</summary>
public enum SignalReviewStatus
{
    NoDirection,
    Settled,
    Pending,
    NoPriceData,
    PriceFailed,
    IncomparableDex,
    UnsupportedMarket,
    UnknownMarket
}
