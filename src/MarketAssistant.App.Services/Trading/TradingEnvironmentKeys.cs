using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 交易环境的持久化 key（internal，仅供本程序集交易持久化管线使用）。
/// 每个「场所 × 模式」各自独立的环境 key，确保不同场所、不同模式的
/// 策略、交易记录、持仓、风控配置互不混淆。
/// </summary>
/// <remarks>
/// <b>币安四个键的字符串不可变更</b>——它们已经落盘到既有用户的数据里，
/// 由 <c>TradingEnvironmentContractTest</c> 以金标断言锁定。
/// 新增场所追加新键，不改旧键。
/// </remarks>
internal static class TradingEnvironmentKeys
{
    internal const string LiveSpot = "crypto-live-spot";
    internal const string LiveFutures = "crypto-live-futures";
    internal const string FuturesTestnet = "crypto-binance-futures-testnet";
    internal const string SpotDemo = "crypto-binance-spot-demo";

    // OKX 只有合约：实盘与模拟盘各一个分区。字符串里带场所名，绝不与币安的键冲突
    internal const string OkxLiveFutures = "crypto-okx-live-futures";
    internal const string OkxSimulatedFutures = "crypto-okx-simulated-futures";

    // Hyperliquid 只有永续：主网（实盘）与测试网（模拟）各一个分区（docs/trading.md 2.2）
    internal const string HyperliquidLiveFutures = "crypto-hyperliquid-live-futures";
    internal const string HyperliquidFuturesTestnet = "crypto-hyperliquid-futures-testnet";

    /// <summary>交易环境 → 环境 key 的唯一映射（仓储与影子账本共用，避免两处漂移）。</summary>
    /// <remarks>
    /// <b>刻意不写默认分支。</b>此前是 <c>_ => LiveSpot</c>，任何未覆盖的组合（例如新增的
    /// OKX 合约）都会静默落进「币安实盘现货」分区——策略、持仓、交易记录全部写错地方，
    /// 而且没有任何报错。未知组合必须抛错，让漏配在第一次读写时就暴露。
    /// </remarks>
    internal static string From(TradingEnvironment environment) => environment switch
    {
        { Venue: TradingVenue.Binance, Mode: TradingMode.LiveSpot } => LiveSpot,
        { Venue: TradingVenue.Binance, Mode: TradingMode.LiveFutures } => LiveFutures,
        { Venue: TradingVenue.Binance, Mode: TradingMode.FuturesTestnet } => FuturesTestnet,
        { Venue: TradingVenue.Binance, Mode: TradingMode.SpotDemo } => SpotDemo,
        { Venue: TradingVenue.Okx, Mode: TradingMode.LiveFutures } => OkxLiveFutures,
        { Venue: TradingVenue.Okx, Mode: TradingMode.FuturesTestnet } => OkxSimulatedFutures,
        { Venue: TradingVenue.Hyperliquid, Mode: TradingMode.LiveFutures } => HyperliquidLiveFutures,
        { Venue: TradingVenue.Hyperliquid, Mode: TradingMode.FuturesTestnet } => HyperliquidFuturesTestnet,
        _ => throw new InvalidOperationException(
            $"交易环境 {environment.Venue}/{environment.Mode} 没有对应的环境分区键：" +
            "新增场所或模式时必须在此登记，不得回退到默认分区。")
    };

    /// <summary>该「场所 × 模式」组合是否被应用支持（决定它能否出现在环境选择里）。</summary>
    internal static bool IsSupported(TradingEnvironment environment) =>
        IsSupported(environment.Venue, environment.Mode);

    /// <summary>场所与模式的组合是否被应用支持。</summary>
    internal static bool IsSupported(TradingVenue venue, TradingMode mode) => (venue, mode) switch
    {
        // 币安：现货与合约的实盘 / 测试网 / Demo 都支持
        (TradingVenue.Binance, _) => mode is TradingMode.LiveSpot or TradingMode.LiveFutures
            or TradingMode.FuturesTestnet or TradingMode.SpotDemo,
        // OKX：只做合约（docs/trading.md 第九节）。模拟合约走模拟盘请求头，仍是合约模式。
        (TradingVenue.Okx, _) => mode is TradingMode.LiveFutures or TradingMode.FuturesTestnet,
        // Hyperliquid：只做永续。主网对应实盘，测试网对应模拟
        (TradingVenue.Hyperliquid, _) => mode is TradingMode.LiveFutures or TradingMode.FuturesTestnet,
        _ => false
    };
}
