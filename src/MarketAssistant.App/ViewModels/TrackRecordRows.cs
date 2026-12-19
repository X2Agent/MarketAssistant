using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Market;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Extensions;

namespace MarketAssistant.ViewModels;

/// <summary>
/// AI 策略的影子战绩与实盘闸门预检的一行（展示在策略运行页的策略区）：只读，不提供任何改动策略或闸门的入口。
/// </summary>
public sealed class AiStrategyRecordRow(AiStrategyRecord record)
{
    public string Symbol => record.Symbol;

    public string StatusText => record.Status.GetDescription();

    public string ModeText => record.ShadowMode ? "影子模式（不下单）" : "下单模式";

    public string ShadowText
    {
        get
        {
            var shadow = record.Shadow;
            if (shadow.ClosedTrades == 0)
                return "暂无影子平仓成交";

            var profitFactor = shadow.ProfitFactor is { } factor ? $"{factor:F2}" : "无亏损";
            return $"影子平仓 {shadow.ClosedTrades} 笔 · 胜率 {shadow.WinRate:F1}% · "
                   + $"累计 {shadow.TotalPnl:+0.00;-0.00;0.00} USDT · 盈亏比 {profitFactor} · 最大回撤 {shadow.MaxDrawdown:F2} USDT";
        }
    }

    public bool PreflightAllowed => record.Preflight.Allowed;

    public string PreflightTagText => record.Preflight.Allowed ? "闸门预检：放行" : "闸门预检：不放行";

    public string PreflightReason => record.Preflight.Reason;
}

/// <summary>
/// 雷达页「战绩」分段里一条记录的一行：记录时的预期与窗口走完后的实际并排；
/// 评估之前只说明窗口走了多少、何时核对，不给任何结论。只核对资金费这一项，不含基差漂移与滑点。
/// 毛收益为正与覆盖成本的判定都取自 <see cref="RadarRecord"/>，与汇总同一口径。
/// </summary>
/// <param name="now">读取这批记录的时刻，与评估用的是同一个，窗口走完仍待评估只可能是取数失败。</param>
public sealed class RadarRecordRow(RadarRecord record, DateTimeOffset now)
{
    public string Title => $"{record.Symbol} · {record.Kind.ToText()} · {record.Structure}";

    /// <summary>外推到参考持有期后盖过一次性成本：用成功色标出。</summary>
    public bool CoversCost => record.CoversCost;

    /// <summary>毛收益为负或无数据：用警示色标出，但它们不是错误。</summary>
    public bool IsWarning => record.Status == RadarRecordStatus.NoData || (record.Status == RadarRecordStatus.Settled && !record.IsGrossPositive);

    public string StatusText => record.Status switch
    {
        RadarRecordStatus.Pending => "待评估",
        RadarRecordStatus.NoData => "无数据",
        _ => record.CoversCost ? "覆盖成本" : record.IsGrossPositive ? "毛收益为正" : "毛收益为负"
    };

    public string WindowText =>
        $"记录于 {record.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} · 评估窗口至 {record.WindowEnd.ToLocalTime():MM-dd HH:mm}";

    public string ExpectedText =>
        $"预期 {RadarRecordStatistics.EvaluationDays} 天毛收益 {record.ExpectedGrossBps:+0.0;-0.0;0.0} bps（一次性成本 {record.CostBps:0.0} bps）";

    /// <summary>评估窗口已走过的比例（0–100），供待评估记录的进度条使用。</summary>
    public double ProgressPercent => Math.Clamp((now - record.CreatedAt) / RadarRecordStatistics.EvaluationWindow * 100, 0, 100);

    /// <summary>待评估记录的进度说明；窗口已走完仍待评估只可能是取已结算费率失败，下次刷新会重试。</summary>
    public string ProgressText => now >= record.WindowEnd
        ? "评估窗口已走完，取已结算资金费失败，刷新时重试"
        : $"已过 {(now - record.CreatedAt).TotalDays:0.0} / {RadarRecordStatistics.EvaluationDays} 天 · 预计 {record.WindowEnd.ToLocalTime():MM-dd HH:mm} 评估";

    public string ActualText => record.Status switch
    {
        RadarRecordStatus.Pending => "尚未评估：窗口走完后，打开或刷新本页时核对已结算资金费",
        RadarRecordStatus.NoData => (HasRetiredVenue
            ? "该记录涉及的场所已不在比较范围（如已下线的 Bybit），无法核对，不是取数失败"
            : "窗口内没有已结算费率（合约可能已下线）") + "，不计入毛收益为正率与覆盖成本率",
        _ => $"实际 {record.RealizedGrossBps:+0.0;-0.0;0.0} bps · 兑现率 {record.RealizationRatio * 100:0}% · 收取侧结算 {record.SettlementCount} 次"
             + $" · 外推 {ArbitrageCostModel.ReferenceHoldingDays:0} 天 {record.ExtrapolatedGrossBps:+0.0;-0.0;0.0} bps"
    };

    /// <summary>该记录涉及的场所已不在比较范围（如已下线的 Bybit）：说明是场所退出，不是数据缺失。</summary>
    private bool HasRetiredVenue => record.Status == RadarRecordStatus.NoData
        && (!DerivativesVenues.IsSupported(record.IncomeLeg.Venue)
            || (record.PayLeg is { } payLeg && !DerivativesVenues.IsSupported(payLeg.Venue)));
}
