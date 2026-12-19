using MarketAssistant.Trading.Models;

namespace MarketAssistant.Applications.Market;

/// <summary>
/// 跨场所永续合约汇总里的场所名。它同时是 <see cref="ISettledFundingSource"/> 的入参，
/// 也会随雷达机会战绩写进数据库，改名会让旧记录再也无法评估。
/// </summary>
/// <remarks>
/// Bybit 已于 2026-12-02 移除（本机对该主机持续 403，跨所费率差因此长期只剩一个场所）。
/// 历史 radar_opportunities 里仍有 Bybit 的支付侧，评估时按"场所已不在比较范围"记为 NoData，
/// 不要把 "Bybit" 加回来——除非确实要恢复该场所的查询与交易适配。
/// </remarks>
public static class DerivativesVenues
{
    public const string Binance = "Binance";

    public const string Okx = "OKX";

    public const string Hyperliquid = "Hyperliquid";

    /// <summary>
    /// 当前参与汇总的场所（按展示顺序），供拿不到 DI 的纯计算与界面使用（如战绩评估的“场所是否仍受支持”）。
    /// 新增场所要在此同步加入；它与已注册的 <see cref="IVenueDerivativesSource"/> 是否一致由测试保证。
    /// </summary>
    public static IReadOnlyList<string> All { get; } = [Binance, Okx, Hyperliquid];

    /// <summary>该场所名是否仍是受支持的场所；历史记录里的已下线场所返回 false。</summary>
    public static bool IsSupported(string venue) => All.Contains(venue, StringComparer.Ordinal);

    /// <summary>
    /// 交易场所对应的行情场所名：风控的资金费护栏、雷达对冲据此找到“订单所在场所”的行情源。
    /// <b>刻意不写默认分支</b>：新增交易场所必须在此登记，漏登记在第一次使用时抛错，而不是落到别的场所的数据上。
    /// </summary>
    public static string Of(TradingVenue venue) => venue switch
    {
        TradingVenue.Binance => Binance,
        TradingVenue.Okx => Okx,
        TradingVenue.Hyperliquid => Hyperliquid,
        _ => throw new ArgumentOutOfRangeException(nameof(venue), venue, "交易场所没有对应的行情场所名，请在 DerivativesVenues.Of 登记")
    };
}
