using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.ViewModels;

namespace TestMarketAssistant.Application;

/// <summary>
/// 资产总览行的展示口径：美元计价与折算后的金额、占比、未估值原因，以及汇率缺失时不凭空折算。
/// </summary>
[TestClass]
public sealed class PortfolioRowsTest
{
    private const string PepeKey = "ethereum:0x6982508145454ce325ddbe47a25d4ec3d2311933";
    private static readonly DateTime CapturedAt = new(2026, 11, 29, 8, 0, 0, DateTimeKind.Utc);

    private static PortfolioHolding Btc() => new(
        PortfolioSourceKind.Exchange, "现货实盘", MarketType.Crypto, "BTC", "BTC",
        0.5m, 60000m, null);

    private static PortfolioHolding Eth() => new(
        PortfolioSourceKind.WatchAddress, "Ethereum 0x1111…1111", MarketType.Crypto, "ETH", "ETH",
        5m, 2000m, null);

    private static PortfolioSnapshot Snapshot(PortfolioCurrency baseCurrency, decimal? usdToCny, params PortfolioHolding[] holdings) =>
        new(holdings, [], baseCurrency, usdToCny, usdToCny is null ? "汇率服务不可用" : null, CapturedAt);

    [TestMethod]
    [TestCategory("Unit")]
    public void UsdHoldingInCnyBase_ShouldShowNativeAndBaseValueAndShare()
    {
        var snapshot = Snapshot(PortfolioCurrency.Cny, 7.2m, Btc(), Eth());
        var row = new HoldingRow(Btc(), snapshot, snapshot.TotalInBase);

        Assert.AreEqual("BTC", row.Name);
        Assert.AreEqual("交易所", row.Subtitle, "代码与名称相同时只显示类别");
        Assert.AreEqual("现货实盘", row.SourceName);
        Assert.AreEqual("0.5", row.QuantityText);
        Assert.AreEqual("$60,000.00", row.PriceText);
        Assert.AreEqual("$30,000.00", row.ValueText);
        Assert.AreEqual("≈ ¥216,000.00", row.BaseValueText);
        Assert.AreEqual("75.0%", row.ShareText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void UsdHoldingInUsdBase_ShouldOmitBaseValue()
    {
        var snapshot = Snapshot(PortfolioCurrency.Usd, 7.2m, Btc(), Eth());
        var row = new HoldingRow(Eth(), snapshot, snapshot.TotalInBase);

        Assert.AreEqual("链上", row.Subtitle);
        Assert.AreEqual("$2,000.00", row.PriceText);
        Assert.AreEqual("$10,000.00", row.ValueText);
        Assert.AreEqual(string.Empty, row.BaseValueText, "与基准币种相同时不重复显示折算值");
        Assert.AreEqual("25.0%", row.ShareText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void MissingFxRate_ShouldNotConvertToCny()
    {
        var snapshot = Snapshot(PortfolioCurrency.Cny, usdToCny: null, Btc(), Eth());
        var btcRow = new HoldingRow(Btc(), snapshot, snapshot.TotalInBase);

        Assert.IsNull(snapshot.TotalInBase);
        Assert.AreEqual("$30,000.00", btcRow.ValueText, "美元金额照常显示");
        Assert.AreEqual(string.Empty, btcRow.BaseValueText, "没有汇率就不折算");
        Assert.AreEqual(string.Empty, btcRow.ShareText, "总额无法合并时没有占比");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void UnvaluedHolding_ShouldKeepReasonAndLeaveAmountsEmpty()
    {
        var holding = new PortfolioHolding(
            PortfolioSourceKind.WatchAddress, "Ethereum 0x1111…1111", MarketType.Crypto, PepeKey, "0x6982…1933",
            1_000_000m, null, "没有可用的 DEX 交易对（可能是空投垃圾币，或流动性已撤出）");
        var snapshot = Snapshot(PortfolioCurrency.Cny, 7.2m, holding);

        var row = new HoldingRow(holding, snapshot, snapshot.TotalInBase);

        Assert.AreEqual("1,000,000", row.QuantityText);
        Assert.Contains("没有可用的 DEX 交易对", row.UnvaluedReason);
        Assert.AreEqual(string.Empty, row.PriceText);
        Assert.AreEqual(string.Empty, row.ValueText);
        Assert.AreEqual(string.Empty, row.ShareText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ChainTokenHolding_ShouldShowAbbreviatedAddressWithOnChainCategory()
    {
        var holding = new PortfolioHolding(
            PortfolioSourceKind.WatchAddress, "Ethereum 0x1111…1111", MarketType.Crypto, PepeKey, "PEPE",
            5_000_000m, 0.000003413m, null);
        var snapshot = Snapshot(PortfolioCurrency.Usd, 7.2m, holding);

        var row = new HoldingRow(holding, snapshot, snapshot.TotalInBase);

        Assert.AreEqual("PEPE", row.Name);
        Assert.AreEqual("0x6982…1933 · 链上", row.Subtitle);
        Assert.AreEqual("$0.000003413", row.PriceText, "极小价格按有效数字显示，不能被截成 0.000003");
        Assert.AreEqual("$17.07", row.ValueText);
        Assert.AreEqual("100.0%", row.ShareText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SourceRow_ShouldMapStateText()
    {
        var ok = new SourceRow(
            new PortfolioSourceStatus(PortfolioSourceKind.WatchAddress, "Ethereum 0x1111…1111", PortfolioSourceState.Ok, "3 项资产", WatchAddressId: 9),
            "¥1,000.00");
        var failed = new SourceRow(
            new PortfolioSourceStatus(PortfolioSourceKind.WatchAddress, "Solana 9WzD…WWWM", PortfolioSourceState.Failed, "超时", WatchAddressId: 10),
            string.Empty);
        var skipped = new SourceRow(
            new PortfolioSourceStatus(PortfolioSourceKind.Exchange, "现货模拟", PortfolioSourceState.Skipped, "虚拟资金账户，不计入净值"),
            string.Empty);

        Assert.AreEqual("监控地址", ok.KindText);
        Assert.AreEqual("已读取", ok.StateText);
        Assert.IsTrue(ok.IsOk);
        Assert.AreEqual("¥1,000.00", ok.ValueText);

        Assert.AreEqual("读取失败", failed.StateText);
        Assert.IsTrue(failed.IsFailed);
        Assert.AreEqual("超时", failed.Message);

        Assert.AreEqual("交易所", skipped.KindText);
        Assert.AreEqual("未参与", skipped.StateText);
        Assert.IsFalse(skipped.IsOk);
        Assert.IsFalse(skipped.IsFailed);
    }
}
