using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Infrastructure.Core;

namespace TestMarketAssistant.Application;

/// <summary>
/// 资产总览快照的计算口径：持仓（交易所账户、链上地址）一律按美元计价，只有基准为人民币时才需要汇率；
/// 汇率缺失时总额为空而不是用假定汇率顶替。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class PortfolioSnapshotTest
{
    private const string Pepe = "ethereum:0x6982508145454ce325ddbe47a25d4ec3d2311933";

    private static PortfolioHolding Crypto(
        string assetKey, decimal? price, decimal quantity = 1m, PortfolioSourceKind kind = PortfolioSourceKind.Exchange) =>
        new(kind, "来源", MarketType.Crypto, assetKey, assetKey, quantity, price, price is null ? "无行情" : null);

    private static PortfolioSnapshot Snapshot(PortfolioCurrency baseCurrency, decimal? usdToCny, params PortfolioHolding[] holdings) =>
        new(holdings, [], baseCurrency, usdToCny, usdToCny is null ? "汇率不可用" : null, DateTime.UtcNow);

    [TestMethod]
    public void TotalInBase_CnyBase_ConvertsUsdHoldingsWithTheRate()
    {
        var snapshot = Snapshot(PortfolioCurrency.Cny, 7m, Crypto("BTC", 50m, quantity: 2m), Crypto("ETH", 10m, quantity: 5m));

        Assert.AreEqual(150m, snapshot.TotalUsd);
        Assert.AreEqual(1050m, snapshot.TotalInBase);
    }

    [TestMethod]
    public void TotalInBase_UsdBase_NeedsNoRate()
    {
        var snapshot = Snapshot(PortfolioCurrency.Usd, null, Crypto("BTC", 50m, quantity: 2m));

        Assert.AreEqual(100m, snapshot.TotalInBase, "资产本来就按美元计价，美元基准不需要汇率");
    }

    [TestMethod]
    public void TotalInBase_CnyBaseWithoutRate_IsNullAndNothingIsConvertedImplicitly()
    {
        var coin = Crypto("BTC", 50m, quantity: 2m);
        var snapshot = Snapshot(PortfolioCurrency.Cny, null, coin);

        Assert.IsNull(snapshot.TotalInBase);
        Assert.AreEqual(100m, snapshot.TotalUsd, "美元合计仍可单独显示");
        Assert.IsNull(snapshot.ValueInBase(coin));
    }

    [TestMethod]
    public void TotalInBase_UnvaluedHoldingsAreExcludedAndListedSeparately()
    {
        var unvalued = Crypto("RUG", null, quantity: 1_000_000m);
        var snapshot = Snapshot(PortfolioCurrency.Usd, 7m, Crypto("BTC", 50m), unvalued);

        Assert.AreEqual(50m, snapshot.TotalInBase);
        Assert.AreSame(unvalued, snapshot.UnvaluedHoldings.Single());
        Assert.HasCount(1, snapshot.ValuedHoldings.ToList());
    }

    [TestMethod]
    public void TotalInBase_CnyBaseWithoutRateAndNothingValued_IsZeroNotNull()
    {
        var snapshot = Snapshot(PortfolioCurrency.Cny, null, Crypto("RUG", null));

        Assert.AreEqual(0m, snapshot.TotalInBase, "没有任何已估值持仓，不需要汇率");
    }

    [TestMethod]
    public void Value_IsPriceTimesQuantityAndNullWithoutPrice()
    {
        Assert.AreEqual(240m, Crypto("BTC", 120m, quantity: 2m).Value);
        Assert.IsNull(Crypto("BTC", null, quantity: 2m).Value);
    }

    [TestMethod]
    public void Category_SeparatesWhoHoldsTheAsset()
    {
        Assert.AreEqual(PortfolioCategory.CryptoExchange, Crypto("BTC", 1m).Category);
        Assert.AreEqual(PortfolioCategory.OnChain, Crypto("BTC", 1m, kind: PortfolioSourceKind.WatchAddress).Category, "监控地址上的资产是链上自托管");
        Assert.AreEqual(PortfolioCategory.OnChain, Crypto(Pepe, 1m, kind: PortfolioSourceKind.WatchAddress).Category);
    }

    [TestMethod]
    public void DisplayCode_AbbreviatesChainTokenAddress()
    {
        Assert.AreEqual("BTC", Crypto("BTC", 1m).DisplayCode);
        Assert.DoesNotContain("6982508145454ce325ddbe47a25d4ec3d2311933", Crypto(Pepe, 1m).DisplayCode);
    }
}
