using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.Analysis;
using MarketAssistant.Prediction;

namespace MarketAssistant.ViewModels;

/// <summary>预测事件分类筛选 chip；Slug 为空表示全部。</summary>
public sealed partial class PredictionCategoryRow(string label, string? slug) : ObservableObject
{
    public string Label { get; } = label;
    public string? Slug { get; } = slug;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed class PredictionEventRow(PredictionEventSummary networkEvent)
{
    public PredictionEventSummary Event { get; } = networkEvent;
    public string Id => Event.Id;
    public string Title => Event.Title;
    public string Metadata => $"{Event.MarketCount} 个市场 · 24h 量 {FormatMoney(Event.Volume24Hours)}";
    public string EndDateText => Event.EndDate.HasValue
        ? $"截止 {Event.EndDate.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)}"
        : "截止时间未知";
    public string VolumeText => FormatMoney(Event.Volume24Hours);

    internal static string FormatMoney(decimal? value) => value.HasValue
        ? "$" + value.Value.ToString("N2", CultureInfo.CurrentCulture)
        : "未提供";
}

public sealed class PredictionMarketRow(PredictionMarket market)
{
    public PredictionMarket Market { get; } = market;
    public string MarketId => Market.MarketId;
    public string GroupTitle => string.IsNullOrWhiteSpace(Market.GroupItemTitle) ? Market.Question : Market.GroupItemTitle;
    public string Title => GroupTitle;
    public string Question => Market.Question;
    public string Status => Market.Closed ? "已关闭" : Market.AcceptingOrders ? "可报价" : "未接单";
    public bool IsAcceptingOrders => !Market.Closed && Market.AcceptingOrders;
    public bool IsNotAcceptingOrders => !Market.Closed && !Market.AcceptingOrders;

    /// <summary>隐含概率：优先取最新成交价，没有时取买卖中间价。</summary>
    public decimal? ImpliedProbability => Market.LastTradePrice
        ?? (Market.BestBid is { } bid && Market.BestAsk is { } ask ? (bid + ask) / 2 : null);

    public string ImpliedText => PredictionEventDetailViewModel.FormatProbability(ImpliedProbability);

    /// <summary>隐含概率条宽度（0–100）。</summary>
    public double ImpliedPercent => ImpliedProbability is { } value ? (double)(value * 100) : 0;

    /// <summary>不可报价的市场才显示状态标签，可报价的不占位置。</summary>
    public bool NeedsStatusTag => !IsAcceptingOrders;

    /// <summary>市场问题与分组标题不同时才需要单独展示问题（否则重复）。</summary>
    public bool HasSeparateQuestion => !string.Equals(GroupTitle, Question, StringComparison.Ordinal);
}

public sealed class PredictionOutcomeRow(PredictionOutcome outcome, string marketId)
{
    public PredictionOutcomeRow(PredictionMarket market, PredictionOutcome outcome)
        : this(outcome, market.MarketId)
    {
    }

    public string MarketId { get; } = marketId;
    public string Name => outcome.Name;
    public string OutcomeId => outcome.OutcomeId;
    public int Index => outcome.Index;
    public string ProbabilityText => PredictionEventDetailViewModel.FormatProbability(outcome.Price);

    public PredictionOutcomeRef ToOutcomeRef() => new(MarketId, OutcomeId, Index);
}

public sealed class PredictionPriceLevelRow(PredictionPriceLevel level, decimal maxSize)
{
    public string PriceText => PredictionEventDetailViewModel.FormatProbability(level.Price);
    public decimal Size => level.Size;

    /// <summary>深度条宽度（0–100），按该档数量占买卖两侧最大档数量的比例。</summary>
    public double DepthPercent => maxSize > 0 ? (double)(level.Size / maxSize * 100) : 0;
}

/// <summary>事件级扫描的单行展示：按边际绝对值降序排列后交给视图。</summary>
public sealed class PredictionScanRow(PredictionMarketScanItem item)
{
    public string MarketId => item.MarketId;
    public string Question => item.Question;
    public string ImpliedText => PredictionEventDetailViewModel.FormatProbability(item.MarketImpliedProbability);
    public string FairText => PredictionEventDetailViewModel.FormatProbability(item.EstimatedFairProbability);
    public string EdgeText => PredictionEventDetailViewModel.FormatEdge(item.Edge);
    public string ConfidenceText => $"置信度 {item.ConfidencePercentage:F0}%";
    public string Note => item.Note;
    public bool IsUndervalued => item.Verdict == PredictionVerdict.Undervalued;
    public bool IsOvervalued => item.Verdict == PredictionVerdict.Overvalued;
    public bool IsFair => item.Verdict == PredictionVerdict.Fair;
    public bool IsInsufficientData => item.Verdict == PredictionVerdict.InsufficientData;
    public string VerdictText => item.Verdict switch
    {
        PredictionVerdict.Undervalued => "低估",
        PredictionVerdict.Overvalued => "高估",
        PredictionVerdict.Fair => "合理",
        _ => "数据不足"
    };
}

/// <summary>结算风险预检的单行展示。</summary>
public sealed class PredictionRiskRow(PredictionRiskItem item)
{
    public string Title => item.Title;
    public string Detail => item.Detail;
    public bool IsWarning => item.Level == PredictionRiskLevel.Warning;
    public bool IsDanger => item.Level == PredictionRiskLevel.Danger;
}
