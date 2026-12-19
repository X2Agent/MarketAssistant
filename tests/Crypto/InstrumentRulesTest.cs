using MarketAssistant.Applications.Crypto;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// 各场所的下单规则（<see cref="MarketAssistant.Trading.Abstractions.IInstrumentRules"/>）：统一成「币数口径」的数量步长、最小数量与最小名义，
/// 对冲据此把两条腿的数量对齐到同一个数。三个场所的原始口径差别很大——币安是交易所过滤器、OKX 是合约张数、Hyperliquid 是合约小数位。
/// </summary>
[TestClass]
public sealed class InstrumentRulesTest
{
    private const string SpotExchangeInfo = """
        {"symbols":[{"symbol":"BTCUSDT","status":"TRADING","filters":[
          {"filterType":"PRICE_FILTER","minPrice":"0.01000000","maxPrice":"1000000.00000000","tickSize":"0.01000000"},
          {"filterType":"LOT_SIZE","minQty":"0.00005000","maxQty":"9000.00000000","stepSize":"0.00001000"},
          {"filterType":"NOTIONAL","minNotional":"5.00000000","applyMinToMarket":true,"maxNotional":"9000000.00000000"}]}]}
        """;

    private const string FuturesExchangeInfo = """
        {"symbols":[{"symbol":"BTCUSDT","status":"TRADING","filters":[
          {"filterType":"PRICE_FILTER","minPrice":"556.80","maxPrice":"4529764","tickSize":"0.10"},
          {"filterType":"LOT_SIZE","minQty":"0.001","maxQty":"1000","stepSize":"0.001"},
          {"filterType":"MIN_NOTIONAL","notional":"100"}]}]}
        """;

    private static IHttpClientFactory Factory(string exchangeInfo) =>
        new StubHttpHandler(_ => StubHttpHandler.Json(exchangeInfo)).CreateFactory(_ => new Uri("https://binance.test"));

    private static IBinanceAuthService Auth() => Mock.Of<IBinanceAuthService>();

    // 过滤器缓存是进程内静态的、按 HttpClient 名称隔离：每个用例用独立的名称，互不污染
    private static string UniqueClientName(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Binance_Spot_ShouldReadStepMinimumQuantityAndNotionalFromTheNotionalFilter()
    {
        var service = new BinanceSpotAccountService(
            Factory(SpotExchangeInfo), NullLogger<BinanceSpotAccountService>.Instance, Auth(), UniqueClientName("spot"), string.Empty);

        var rules = await service.GetInstrumentRulesAsync("BTCUSDT");

        Assert.AreEqual(0.00001m, rules.QuantityStep);
        Assert.AreEqual(0.00005m, rules.MinQuantity);
        Assert.AreEqual(5m, rules.MinNotionalUsd);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Binance_Futures_ShouldReadTheMinNotionalFilterShape()
    {
        var service = new BinanceFuturesAccountService(
            Factory(FuturesExchangeInfo), NullLogger<BinanceFuturesAccountService>.Instance, Auth(), UniqueClientName("futures"), string.Empty);

        var rules = await service.GetInstrumentRulesAsync("BTCUSDT");

        Assert.AreEqual(0.001m, rules.QuantityStep);
        Assert.AreEqual(0.001m, rules.MinQuantity);
        Assert.AreEqual(100m, rules.MinNotionalUsd, "合约的最小名义在 MIN_NOTIONAL.notional，现货在 NOTIONAL.minNotional，两种形态都要认");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Binance_WhenTheSymbolHasNoFilters_ShouldThrowInsteadOfGuessingAStep()
    {
        var service = new BinanceSpotAccountService(
            Factory("""{"symbols":[]}"""), NullLogger<BinanceSpotAccountService>.Instance, Auth(), UniqueClientName("missing"), string.Empty);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => service.GetInstrumentRulesAsync("BTCUSDT"));

        StringAssert.Contains(exception.Message, "下单规则");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Okx_ShouldConvertContractLotAndMinimumSizeIntoCoins()
    {
        var host = new OkxTestHost();

        var btc = await host.Client.GetInstrumentRulesAsync("BTCUSDT", default);
        var pepe = await host.Client.GetInstrumentRulesAsync("PEPEUSDT", default);

        // BTC 一张 0.01 币、步长 0.01 张、最小 0.1 张：步长 0.0001 币、最小 0.001 币
        Assert.AreEqual(0.0001m, btc.QuantityStep);
        Assert.AreEqual(0.001m, btc.MinQuantity);
        Assert.AreEqual(0m, btc.MinNotionalUsd, "OKX 永续没有最小名义限制");
        // PEPE 一张 1000 万币、步长 1 张、没有单独的最小量：回落到步长
        Assert.AreEqual(10_000_000m, pepe.QuantityStep);
        Assert.AreEqual(10_000_000m, pepe.MinQuantity);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Okx_ForAContractThatDoesNotExist_ShouldThrow()
    {
        var host = new OkxTestHost();

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => host.Client.GetInstrumentRulesAsync("NOSUCHUSDT", default));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Hyperliquid_ShouldDeriveTheStepFromTheContractsSizeDecimalsAndApplyTheTenDollarMinimum()
    {
        using var host = new HyperliquidTestHost();

        var btc = await host.Client.GetInstrumentRulesAsync("BTCUSDT", default);
        var eth = await host.Client.GetInstrumentRulesAsync("ETHUSDT", default);

        Assert.AreEqual(0.00001m, btc.QuantityStep, "szDecimals 5 → 步长 10^-5");
        Assert.AreEqual(0.00001m, btc.MinQuantity);
        Assert.AreEqual(10m, btc.MinNotionalUsd, "Hyperliquid 每笔订单至少 10 USDC 名义");
        Assert.AreEqual(0.0001m, eth.QuantityStep, "szDecimals 4 → 步长 10^-4");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Hyperliquid_ForADelistedContract_ShouldThrow()
    {
        using var host = new HyperliquidTestHost();

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => host.Client.GetInstrumentRulesAsync("OLDCOINUSDT", default));
    }
}
