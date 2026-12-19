using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Services.Trading.Hedge;

namespace MarketAssistant.ViewModels;

/// <summary>
/// 套利雷达里资金费类机会的一行：机会本身只读，对冲入口（按钮或「仅观察」原因）由对冲计划器按已配置的交易环境判定。
/// 「可执行替代」行是理论最优对不能直接对冲时，按已配置场所算出的最优对。
/// </summary>
public sealed partial class ArbitrageOpportunityRow(
    ArbitrageOpportunity opportunity,
    HedgeAssessment assessment,
    bool isAlternative,
    Func<HedgeOption, Task> openHedge) : ObservableObject
{
    public ArbitrageOpportunity Opportunity { get; } = opportunity;

    public bool IsAlternative { get; } = isAlternative;

    public HedgeOption? LiveOption => assessment.Live;

    public HedgeOption? TestOption => assessment.Testnet;

    public bool CanHedgeLive => LiveOption is not null;

    public bool CanHedgeTest => TestOption is not null;

    public bool ObserveOnly => !assessment.CanHedge;

    public string ObserveOnlyText => $"仅观察：{assessment.ObserveOnlyReason}";

    public string LiveToolTip => LiveOption?.Description ?? string.Empty;

    public string TestToolTip => TestOption?.Description ?? string.Empty;

    /// <summary>开仓确认流程进行中（预检、等待用户批准、下单）：期间禁用本行按钮，避免重复点击。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanClickHedge))]
    private bool _isOpening;

    public bool CanClickHedge => !IsOpening;

    [RelayCommand]
    private async Task OpenHedgeAsync(HedgeOption option)
    {
        IsOpening = true;
        try
        {
            await openHedge(option);
        }
        finally
        {
            IsOpening = false;
        }
    }
}
