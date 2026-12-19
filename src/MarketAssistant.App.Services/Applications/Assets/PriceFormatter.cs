namespace MarketAssistant.Applications.Assets;

/// <summary>
/// 价格展示格式化工具（按市场选择小数位），供资产信息服务与实时行情刷新共用。
/// </summary>
public static class PriceFormatter
{
    /// <summary>
    /// A 股按最小报价单位取位：股票 0.01 固定 2 位，基金 / ETF 0.001 固定 3 位
    /// （<paramref name="code"/> 用于识别基金 / ETF，缺省按股票处理）；
    /// 虚拟币价格跨度极大，按量级取位：千及以上 2 位，1 及以上 4 位，0.001 及以上 6 位，
    /// 更小的价格取 4 位有效数字（PEPE 一类的 0.000003413 按固定 6 位会显示成 0.000003）。
    /// </summary>
    public static string Format(decimal price, MarketType market, string? code = null)
    {
        if (market == MarketType.AShare)
        {
            return price.ToString(StockSymbolConverter.IsFundOrEtf(code) ? "N3" : "N2");
        }

        if (price >= 1000)
        {
            return price.ToString("N2");
        }

        if (price >= 1)
        {
            return price.ToString("N4");
        }

        if (price > 0 && price < 0.001m)
        {
            var decimals = (int)Math.Ceiling(-Math.Log10((double)price)) + 3;
            return price.ToString($"F{Math.Min(decimals, 12)}");
        }

        return price.ToString("N6");
    }
}
