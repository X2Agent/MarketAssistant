using CryptoExchange.Net;
using CryptoExchange.Net.Objects;
using HyperLiquid.Net.Clients;
using MarketAssistant.DataProviders;

namespace MarketAssistant.Services.Trading.Exchanges.Hyperliquid;

/// <summary>
/// 一个已通过白名单的 Hyperliquid 永续合约，附带下单所需的精度规则。
/// </summary>
internal sealed record HyperliquidMarket(string Coin, int QuantityDecimals, int MaxLeverage, decimal ReferencePrice)
{
    public decimal RoundQuantity(decimal quantity) => ExchangeHelpers.RoundDown(quantity, QuantityDecimals);

    /// <summary>价格规则：最多 5 位有效数字，且小数位不超过 6 − szDecimals（整数价总是合法）。</summary>
    public decimal RoundPrice(decimal price) =>
        ExchangeHelpers.RoundDown(
            ExchangeHelpers.RoundToSignificantDigits(price, 5, RoundingType.Closest),
            6 - QuantityDecimals);
}

/// <summary>
/// 应用的 BTCUSDT 与 Hyperliquid 的 BTC 之间的符号映射与白名单（fail-closed）。
/// </summary>
/// <remarks>
/// <para>
/// 策略与止损触发价都来自币安行情，Hyperliquid 侧必须是同一资产：
/// 币种名相同、合约未下架，且中间价与币安标记价相差不超过 <see cref="MaxPriceDeviation"/>。
/// 不做 1000X ↔ kX 一类的单位自动换算——放行单位错位的合约会按错误的价格与数量下单。
/// 下单与设杠杆（改动账户状态）都先过这一关。
/// </para>
/// <para>
/// 两个例外：只减仓订单只取精度与参考价、不核对币安——它只能减少 Hyperliquid 上已有的这个币的仓位，认错标的的代价有限，
/// 而币安不可达、两所短时价差拉大或合约已下架时挡住平仓才是真正的资金风险（离场通道必须始终可达）；
/// 测试网（<paramref name="verifyAgainstBinance"/> 为 false）价格与主网天然不同、也没有真实资金，不做币安价差核对。
/// </para>
/// </remarks>
internal sealed class HyperliquidMarkets(
    HyperLiquidRestClient client, BinanceMarketDataService binanceMarketData, bool verifyAgainstBinance)
{
    public const string QuoteAsset = "USDT";

    /// <summary>Hyperliquid 中间价与币安标记价允许的最大偏差，超出视为「同名不同物 / 单位不同」。</summary>
    private const decimal MaxPriceDeviation = 0.02m;

    /// <summary>BTC → BTCUSDT。</summary>
    public static string ToInstrumentSymbol(string coin) => coin + QuoteAsset;

    /// <summary>BTCUSDT → BTC。</summary>
    public static string ToCoin(string instrumentSymbol) =>
        instrumentSymbol.EndsWith(QuoteAsset, StringComparison.OrdinalIgnoreCase)
            ? instrumentSymbol[..^QuoteAsset.Length]
            : throw new FriendlyException($"Hyperliquid 只支持 {QuoteAsset} 计价的永续合约，收到的是 {instrumentSymbol}");

    /// <summary>当前网络未下架的永续合约币名。</summary>
    public async Task<IReadOnlyList<string>> GetTradableCoinsAsync(CancellationToken cancellationToken)
    {
        var info = (await client.FuturesApi.ExchangeData.GetExchangeInfoAndTickersAsync(cancellationToken)
            .ConfigureAwait(false)).Unwrap("查询合约信息");
        return [.. info.ExchangeInfo.Symbols
            .Where(symbol => !symbol.IsDelisted)
            .Select(symbol => symbol.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(coin => coin, StringComparer.OrdinalIgnoreCase)];
    }

    /// <param name="reduceOnly">只减仓订单：不核对币安、也不排除已下架的合约（是否还能成交由交易所裁决）。</param>
    public async Task<HyperliquidMarket> ResolveAsync(string instrumentSymbol, bool reduceOnly, CancellationToken cancellationToken)
    {
        var coin = ToCoin(instrumentSymbol);
        var info = (await client.FuturesApi.ExchangeData.GetExchangeInfoAndTickersAsync(cancellationToken)
            .ConfigureAwait(false)).Unwrap("查询合约信息");

        // 行情数组与合约数组按下标一一对应
        var index = Array.FindIndex(info.ExchangeInfo.Symbols, symbol => symbol.Name == coin && (reduceOnly || !symbol.IsDelisted));
        if (index < 0)
            throw new FriendlyException($"Hyperliquid 没有可交易的 {coin} 永续合约（已下架，或名称与币安不同而未被映射），已拒绝");

        var ticker = info.Tickers[index];
        var referencePrice = ticker.MidPrice ?? ticker.MarkPrice;

        if (verifyAgainstBinance && !reduceOnly)
        {
            BinancePremiumIndexResponse? premiumIndex;
            try
            {
                premiumIndex = await binanceMarketData.GetPremiumIndexAsync(instrumentSymbol, cancellationToken).ConfigureAwait(false);
            }
            catch (BinanceInvalidSymbolException)
            {
                // 币安没有这个合约 = 不在白名单内；不能让它以 HttpRequestException 的形状逃出去，
                // 否则执行链会把「订单从未发出」当成「结果未知」而冻结策略
                throw new FriendlyException($"币安没有 {instrumentSymbol} 永续合约，无法核对标的身份，已拒绝");
            }

            var binanceMarkPrice = premiumIndex?.MarkPrice
                ?? throw new FriendlyException($"取不到币安 {instrumentSymbol} 的标记价，无法核对标的身份，已拒绝");
            var deviation = Math.Abs(referencePrice - binanceMarkPrice) / binanceMarkPrice;
            if (deviation > MaxPriceDeviation)
                throw new FriendlyException(
                    $"Hyperliquid {coin} 价格 {referencePrice} 与币安 {binanceMarkPrice} 相差 {deviation:P1}，超出 {MaxPriceDeviation:P0}：" +
                    "疑似不是同一标的（单位换算不同），已拒绝");
        }

        var symbol = info.ExchangeInfo.Symbols[index];
        return new HyperliquidMarket(coin, symbol.QuantityDecimals, symbol.MaxLeverage, referencePrice);
    }
}
