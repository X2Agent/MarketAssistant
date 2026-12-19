namespace MarketAssistant.Applications.Arbitrage;

/// <summary>
/// 套利雷达设置，嵌套在 <c>UserSetting</c> 内。默认关闭：关闭时雷达不产生任何后台请求。
/// 费率、杠杆、本金与阈值取保守默认值：费率取三个场所 VIP0 档中最高的永续吃单费率与币安现货费率，
/// 用户按自己的实际费率档位调整。旧版本的设置文件没有该节点时整体取默认值。
/// </summary>
public sealed class ArbitrageRadarSetting
{
    /// <summary>是否启用雷达（后台轮询公开行情）。</summary>
    public bool Enabled { get; set; }

    /// <summary>机会越过阈值时是否经告警中心上报；关闭后仍可在雷达页查看。</summary>
    public bool AlertsEnabled { get; set; } = true;

    /// <summary>计划投入的本金（USD），用于推算两条腿的名义本金与 DEX 价格冲击。</summary>
    public decimal CapitalUsd { get; set; } = 10_000m;

    /// <summary>永续腿杠杆倍数，只影响名义本金与强平距离提示。</summary>
    public decimal Leverage { get; set; } = 2m;

    /// <summary>永续合约单次吃单费率（bps，1 bps = 0.01%）。</summary>
    public decimal PerpTakerFeeBps { get; set; } = 5.5m;

    /// <summary>现货单次吃单费率（bps）。</summary>
    public decimal SpotTakerFeeBps { get; set; } = 10m;

    /// <summary>资金费类机会的告警阈值：扣费后的净年化（%，按名义本金）。</summary>
    public decimal MinNetAnnualizedPercent { get; set; } = 10m;

    /// <summary>CEX-DEX 价差的告警阈值：扣除全部成本后的净价差（bps）。</summary>
    public decimal MinCexDexNetBps { get; set; } = 20m;

    /// <summary>稳定币脱锚告警阈值：价格偏离 1 美元的幅度（%）。</summary>
    public decimal DepegThresholdPercent { get; set; } = 0.5m;

    public ArbitrageRadarSetting Clone() => new()
    {
        Enabled = Enabled,
        AlertsEnabled = AlertsEnabled,
        CapitalUsd = CapitalUsd,
        Leverage = Leverage,
        PerpTakerFeeBps = PerpTakerFeeBps,
        SpotTakerFeeBps = SpotTakerFeeBps,
        MinNetAnnualizedPercent = MinNetAnnualizedPercent,
        MinCexDexNetBps = MinCexDexNetBps,
        DepegThresholdPercent = DepegThresholdPercent
    };
}
