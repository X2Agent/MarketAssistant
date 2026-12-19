using MarketAssistant.Agents.Analysts;
using MarketAssistant.Applications.TrackRecord;
using MarketAssistant.Infrastructure.Extensions;

namespace MarketAssistant.ViewModels;

public sealed record SignalReviewRow(SignalReview Review)
{
    public string Source => Review.Signal.IsCoordinator ? "综合评级" : AnalystDisplayNameMapper.GetDisplayName(Review.Source);

    public string StatusText => Review.Status switch
    {
        SignalReviewStatus.Settled => "已结算（模拟）",
        SignalReviewStatus.Pending => "待观察",
        SignalReviewStatus.NoPriceData => "无行情数据",
        SignalReviewStatus.PriceFailed => "行情读取失败",
        SignalReviewStatus.IncomparableDex => "DEX · 不可比",
        SignalReviewStatus.UnsupportedMarket => "A 股 · 暂不评估",
        SignalReviewStatus.UnknownMarket => "市场未知",
        _ => "无方向信号"
    };

    public string SnapshotText
    {
        get
        {
            var signal = Review.Signal;
            var direction = signal.Direction switch { SignalDirection.Long => "看多", SignalDirection.Short => "看空", _ => "无方向" };
            return $"归档观点：{signal.Rating?.GetDescription() ?? signal.Operation?.GetDescription() ?? "未记录"} · {direction} · "
                + $"{signal.EffectiveHorizon.GetDescription()} · 归档目标 {FormatPrice(signal.TargetPrice)} · 归档止损 {FormatPrice(signal.StopLossPrice)}";
        }
    }

    public string Explanation => Review.Explanation;

    public string? PricesText => Review.Outcome is { EntryPrice: { } entry } outcome
        ? $"模拟入场 {FormatPrice(entry)}（{outcome.EntryTime:yyyy-MM-dd} UTC）" + (outcome.ExitPrice.HasValue
            ? $" · 模拟退出 {FormatPrice(outcome.ExitPrice)}（{outcome.ExitTime:yyyy-MM-dd} UTC，{ExitReasonText(outcome.ExitReason)}）"
            : string.Empty)
        : null;

    private static string FormatPrice(decimal? value) => value is { } amount ? $"{amount:G29}" : "未记录";

    private static string ExitReasonText(SignalExitReason? reason) => reason switch
    {
        SignalExitReason.TargetHit => "触及目标价",
        SignalExitReason.StopLossHit => "触及止损",
        _ => "持有期结束"
    };
}
