namespace MarketAssistant.Applications.Portfolio;

/// <summary>资产总览设置，嵌套在 <c>UserSetting</c> 内。旧版本的设置文件没有该节点时整体取默认值。</summary>
public sealed class PortfolioSetting
{
    /// <summary>基准币种：折算总额与占比都按它显示，总览页上可切换。</summary>
    public PortfolioCurrency BaseCurrency { get; set; } = PortfolioCurrency.Cny;

    public PortfolioSetting Clone() => new()
    {
        BaseCurrency = BaseCurrency
    };
}
