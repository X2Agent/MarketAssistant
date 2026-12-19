using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using MarketAssistant.Applications.Assets;
using MarketAssistant.Infrastructure.Extensions;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>对冲组行里的一条腿：展示文案在这里算好，视图只绑定。</summary>
/// <param name="IsHeld">仍持有（状态标签用成功色）</param>
/// <param name="NeedsAttention">待开仓或开仓失败（状态标签用警告色）；已平仓保持中性</param>
public sealed record HedgeLegRow(
    string EnvironmentText, bool IsShort, string DetailText, string StatusText, bool IsHeld, bool NeedsAttention)
{
    public static HedgeLegRow From(HedgeLeg leg)
    {
        string Price(decimal price) => PriceFormatter.Format(price, MarketType.Crypto, leg.Symbol);

        List<string> parts = [leg.Symbol];
        if (leg.FilledQuantity > 0)
        {
            parts.Add($"数量 {leg.FilledQuantity:0.########}");
            parts.Add($"开仓 {Price(leg.AveragePrice)}");
            if (leg.ClosePrice is { } closePrice)
                parts.Add($"平仓 {Price(closePrice)}");
            parts.Add($"手续费 {leg.Fee:0.00}");
            if (leg.Environment.IsFutures && leg.FundingCollectedUsd != 0)
                parts.Add($"资金费 {leg.FundingCollectedUsd:+0.00;-0.00;0.00}");
        }
        else
        {
            parts.Add($"目标数量 {leg.TargetQuantity:0.########}");
        }

        return new HedgeLegRow(
            TradingEnvironmentService.GetDisplayName(leg.Environment),
            leg.OpenSide == OrderSide.Sell,
            string.Join(" · ", parts),
            leg.Status.GetDescription(),
            leg.Status == HedgeLegStatus.Open,
            leg.Status is HedgeLegStatus.Pending or HedgeLegStatus.Failed);
    }
}

/// <summary>
/// 对冲组页的一行：一个对冲组，加监控最近一次的实时读数（持有中的组才有）。
/// 实时读数在两次读库之间由 <see cref="ApplySnapshot"/> 原地更新，行不重建；组本身变化时整页重建。
/// </summary>
public sealed partial class HedgeGroupRowViewModel : ObservableObject
{
    public HedgeGroupRowViewModel(HedgeGroup group, HedgeGroupSnapshot? snapshot, ICommand closeCommand, ICommand resolveCommand)
    {
        Group = group;
        CloseCommand = closeCommand;
        ResolveCommand = resolveCommand;
        Legs = [.. group.Legs.Select(HedgeLegRow.From)];
        ApplySnapshot(snapshot);
    }

    public HedgeGroup Group { get; }

    public string GroupId => Group.Id;

    /// <summary>行尾「平仓」/「平掉剩余腿」的命令，参数是本行。</summary>
    public ICommand CloseCommand { get; }

    /// <summary>孤腿的「已手动处理」命令，参数是本行。</summary>
    public ICommand ResolveCommand { get; }

    public IReadOnlyList<HedgeLegRow> Legs { get; }

    public string Title => $"{Group.BaseAsset} · {Group.Kind.GetDescription()}";

    public string StateText => Group.State.GetDescription();

    public bool IsOpen => Group.State == HedgeState.Open;

    /// <summary>开仓、回滚或平仓正在进行：状态标签用警告色。</summary>
    public bool IsInProgress => Group.State is HedgeState.OpeningFirstLeg or HedgeState.OpeningSecondLeg or HedgeState.RollingBack or HedgeState.Closing;

    public bool IsOrphaned => Group.State == HedgeState.Orphaned;

    /// <summary>孤腿与开仓失败：需要用户看到的结果，状态标签用危险色。</summary>
    public bool NeedsAttention => Group.State is HedgeState.Orphaned or HedgeState.Failed;

    public bool CanClose => Group.IsHeld && Group.Legs.Any(leg => leg.Status == HedgeLegStatus.Open);

    public string CloseButtonText => IsOrphaned ? "平掉剩余腿" : "平仓";

    public bool IsClosed => Group.State == HedgeState.Closed;

    public string NotionalText => $"每腿名义本金 {Group.NotionalUsd:#,0.##} USDT";

    public string PeriodText
    {
        get
        {
            var held = (Group.ClosedAt ?? DateTimeOffset.UtcNow) - Group.OpenedAt;
            var heldText = held.TotalDays >= 1 ? $"持有 {held.TotalDays:0.0} 天" : $"持有 {held.TotalHours:0.0} 小时";
            var opened = Group.OpenedAt.ToLocalTime();
            return Group.ClosedAt is { } closed
                ? $"{opened:MM-dd HH:mm} → {closed.ToLocalTime():MM-dd HH:mm} · {heldText}"
                : $"开仓于 {opened:MM-dd HH:mm} · {heldText}";
        }
    }

    public string? StateNote => Group.StateNote;

    // ---- 持有中的实时读数 ----

    /// <summary>监控已经读到这个组：开仓进行中、回滚中的组没有读数，整排读数不显示。</summary>
    [ObservableProperty]
    private bool _hasSnapshot;

    [ObservableProperty]
    private decimal? _unrealizedPnlUsd;

    [ObservableProperty]
    private string _unrealizedPnlText = "—";

    [ObservableProperty]
    private string _netExposureText = "—";

    [ObservableProperty]
    private string _liquidationDistanceText = "—";

    /// <summary>当前资金费毛年化；转负表示继续持有每一期都在付钱（颜色按全应用的涨跌配色，负为绿）。</summary>
    [ObservableProperty]
    private decimal? _carryAnnualizedPercent;

    [ObservableProperty]
    private string _carryText = "—";

    /// <summary>应用监控最近一次的读数；组不在持有中，或监控尚未读到时传 null，各项保持「—」。</summary>
    public void ApplySnapshot(HedgeGroupSnapshot? snapshot)
    {
        OnPropertyChanged(nameof(PeriodText));
        if (snapshot is null)
            return;

        HasSnapshot = true;
        UnrealizedPnlUsd = snapshot.UnrealizedPnlUsd;
        UnrealizedPnlText = $"{snapshot.UnrealizedPnlUsd:+0.00;-0.00;0.00} USDT";
        NetExposureText = $"{snapshot.NetExposureUsd:0.00} USDT";
        LiquidationDistanceText = snapshot.MinLiquidationDistancePercent is { } distance ? $"{distance:0.0}%" : "—";
        CarryAnnualizedPercent = snapshot.CarryAnnualizedPercent;
        CarryText = snapshot.CarryAnnualizedPercent is { } carry ? $"{carry:+0.0;-0.0;0.0}%" : "—";
    }

    /// <summary>各腿累计收付的资金费净额（收取为正）；现货腿没有。</summary>
    public decimal FundingCollectedUsd => Group.Legs.Sum(leg => leg.FundingCollectedUsd);

    public string FundingText
    {
        get
        {
            var lastSettled = Group.Legs.Where(leg => leg.FundingSettledThrough is not null).Max(leg => leg.FundingSettledThrough);
            var suffix = lastSettled is { } settled ? $"（最近结算 {settled.ToLocalTime():MM-dd HH:mm}）" : "（暂无结算）";
            return $"{FundingCollectedUsd:+0.00;-0.00;0.00} USDT{suffix}";
        }
    }

    // ---- 已结束的复盘 ----

    public decimal? NetPnlUsd => Group.NetPnlUsd;

    public string NetPnlText => Group.NetPnlUsd is { } netPnl ? $"{netPnl:+0.00;-0.00;0.00} USDT" : "—";

    public string FeesText => $"手续费合计 {Group.Legs.Sum(leg => leg.Fee):0.00} USDT";

    /// <summary>开仓时雷达行上的预期净年化，与平仓结算后的实际并排：复盘要回答的是「雷达说的和实际赚的差多少」。</summary>
    public string RadarVersusActualText
    {
        get
        {
            var actual = Group.NetAnnualizedPercent is { } value ? $"{value:+0.0;-0.0;0.0}%" : "—（持有不足 1 小时）";
            return Group.RadarNetAnnualizedPercent is { } radar
                ? $"雷达预期 {radar:+0.0;-0.0;0.0}% · 本组实际 {actual}"
                : $"没有雷达预期 · 本组实际 {actual}";
        }
    }

    public string? ExitReason => Group.ExitReason;

    /// <summary>平仓确认框的正文：列出将被平掉的腿与方向，让用户在决策点看到范围与代价。</summary>
    public string CloseConfirmationText
    {
        get
        {
            var held = Group.Legs.Where(leg => leg.Status == HedgeLegStatus.Open).ToList();
            var lines = held.Select(leg =>
            {
                var action = !leg.Environment.IsFutures ? "卖出现货" : leg.CloseSide == OrderSide.Buy ? "买入平空" : "卖出平多";
                return $"· {TradingEnvironmentService.GetDisplayName(leg.Environment)}：{action} {leg.FilledQuantity:0.########} {leg.Symbol}";
            });
            var orphanNote = IsOrphaned ? "\n这个组只剩部分持仓（对冲已破裂），平仓会消除没有对冲的单边价格风险。" : string.Empty;
            var pnlNote = UnrealizedPnlUsd is { } pnl ? $"\n当前浮动盈亏约 {pnl:+0.00;-0.00;0.00} USDT（未含手续费与资金费）。" : string.Empty;
            return $"{Title}（{StateText}）\n\n将以市价、只减仓的方式平掉仍持有的 {held.Count} 条腿：\n{string.Join("\n", lines)}\n{orphanNote}{pnlNote}\n\n" +
                   "各条腿同时发出、各自独立重试；市价成交存在滑点，且不可撤销。是否继续？";
        }
    }
}
