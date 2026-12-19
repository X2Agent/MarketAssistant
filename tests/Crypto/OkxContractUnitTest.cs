using System.Globalization;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Trading.Models;

namespace TestMarketAssistant.Crypto;

/// <summary>
/// OKX 的数量单位是"张"，应用全程按币数记账：下单的 <c>sz</c>、持仓的 <c>pos</c>、成交的 <c>accFillSz</c> 都要在适配器边界换算。
/// 一张 = 面值 × 乘数 个币（BTC-USDT-SWAP 为 0.01 币，PEPE-USDT-SWAP 为 1000 万币）。
/// 漏掉换算时 BTC 的数量差 100 倍、PEPE 差 1000 万倍，风控与对账全部失真，却不会有任何报错。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class OkxContractUnitTest
{
    private const string OrderPath = "/api/v5/trade/order";

    private static OkxSwapInstrument Spec(decimal contractValue, decimal lotSize, decimal multiplier = 1) => new()
    {
        InstrumentId = "X-USDT-SWAP",
        State = "live",
        ContractValue = contractValue,
        ContractMultiplier = multiplier,
        LotSize = lotSize
    };

    private static decimal Parse(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    // ---------- 纯换算 ----------

    [TestMethod]
    [DataRow("0.0123", "1.23", DisplayName = "BTC：0.0123 币 = 1.23 张，恰好是步长的整数倍")]
    [DataRow("0.01239", "1.23", DisplayName = "多出来的零头向下取整到步长，宁可少下不可超量")]
    [DataRow("0.00009", "0", DisplayName = "不足一个步长折成 0 张")]
    [DataRow("1", "100", DisplayName = "1 BTC = 100 张")]
    public void ToContracts_Btc_ShouldConvertAndFloorToTheLotStep(string coins, string expectedContracts)
    {
        var contracts = OkxAccountService.ToContracts(Spec(contractValue: 0.01m, lotSize: 0.01m), Parse(coins));

        Assert.AreEqual(Parse(expectedContracts), contracts);
    }

    [TestMethod]
    [DataRow("25000000", "2", DisplayName = "PEPE：2500 万币 = 2.5 张，向下取整到 2 张")]
    [DataRow("10000000", "1")]
    [DataRow("5000000", "0", DisplayName = "不足 1 张折成 0")]
    public void ToContracts_Pepe_ShouldConvertAndFloorToWholeContracts(string coins, string expectedContracts)
    {
        var contracts = OkxAccountService.ToContracts(Spec(contractValue: 10_000_000m, lotSize: 1m), Parse(coins));

        Assert.AreEqual(Parse(expectedContracts), contracts);
    }

    [TestMethod]
    public void CoinsPerContract_ShouldIncludeTheContractMultiplier()
    {
        var instrument = Spec(contractValue: 0.1m, lotSize: 1m, multiplier: 10m);

        Assert.AreEqual(1m, OkxAccountService.CoinsPerContract(instrument));
        Assert.AreEqual(3m, OkxAccountService.ToContracts(instrument, 3.7m));
    }

    // ---------- 出站：下单 ----------

    [TestMethod]
    [DataRow("BTCUSDT", "0.0123", "BTC-USDT-SWAP", "1.23", "0.0123")]
    [DataRow("PEPEUSDT", "25000000", "PEPE-USDT-SWAP", "2", "20000000")]
    public async Task PlaceOrder_ShouldSendContractsAndReportFilledCoins(
        string symbol, string coins, string instrumentId, string expectedSize, string expectedFilledCoins)
    {
        var host = new OkxTestHost();
        host.On("POST", OrderPath, OkxTestHost.Data("""{"ordId":"7001","clOrdId":"MC1S","sCode":"0","sMsg":""}"""));
        host.On("GET", OrderPath, OkxTestHost.Data(
            OkxTestHost.OrderJson(instrumentId, "7001", "filled", expectedSize, expectedSize, averagePrice: "60000", clientOrderId: "MC1S")));

        var result = await host.Client.PlaceOrderAsync(symbol, OrderSide.Buy, OrderType.Market, Parse(coins), clientOrderId: "MC1S");

        var body = host.Single("POST", OrderPath).Json;
        Assert.AreEqual(expectedSize, body.GetProperty("sz").GetString(), "sz 必须是张数，不是币数");
        Assert.AreEqual(Parse(expectedFilledCoins), result.RequestedQty, "回报给应用的数量是币数");
        Assert.AreEqual(Parse(expectedFilledCoins), result.ExecutedQty);
        Assert.AreEqual("FILLED", result.Status);
    }

    [TestMethod]
    public async Task PlaceOrder_BelowOneLot_ShouldRejectWithoutSendingAnything()
    {
        var host = new OkxTestHost();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => host.Client.PlaceOrderAsync(
            "PEPEUSDT", OrderSide.Buy, OrderType.Market, 5_000_000m));

        StringAssert.Contains(exception.Message, "最小下单量");
        Assert.AreEqual(0, host.CountOf("POST", OrderPath), "折算后是 0 张的单不发出去，也不留给交易所报晦涩的错");
    }

    [TestMethod]
    public async Task PlaceOrder_UnknownInstrument_ShouldRejectWithoutSendingAnything()
    {
        var host = new OkxTestHost();

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => host.Client.PlaceOrderAsync(
            "NOSUCHUSDT", OrderSide.Buy, OrderType.Market, 1m));

        StringAssert.Contains(exception.Message, "没有合约");
        Assert.AreEqual(0, host.CountOf("POST", OrderPath));
    }

    // ---------- 入站：查单、挂单、持仓 ----------

    [TestMethod]
    public async Task GetOrder_ShouldReportQuantitiesInCoins()
    {
        var host = new OkxTestHost();
        host.On("GET", OrderPath, OkxTestHost.Data(OkxTestHost.OrderJson("BTC-USDT-SWAP", "7001", "partially_filled", "150", "50")));

        var result = await host.Client.GetOrderAsync("BTCUSDT", "7001");

        Assert.AreEqual(1.5m, result.RequestedQty, "150 张 × 0.01 = 1.5 BTC，不是 150");
        Assert.AreEqual(0.5m, result.ExecutedQty, "50 张 × 0.01 = 0.5 BTC，不是 50");
        Assert.AreEqual("PARTIALLY_FILLED", result.Status);
    }

    [TestMethod]
    public async Task GetPositions_ShouldReportSignedQuantityInCoinsAndSkipFlatContracts()
    {
        var host = new OkxTestHost();
        host.On("GET", "/api/v5/account/positions", OkxTestHost.Data(
            """{"instId":"BTC-USDT-SWAP","posSide":"net","pos":"-12","avgPx":"60000","markPx":"59000","upl":"12","lever":"5","mgnMode":"isolated","liqPx":"70000"}""",
            """{"instId":"PEPE-USDT-SWAP","posSide":"net","pos":"3","avgPx":"0.001","markPx":"0.0011","upl":"1","lever":"3","mgnMode":"isolated","liqPx":""}""",
            """{"instId":"BTC-USDT-SWAP","posSide":"net","pos":"0","avgPx":"","markPx":"59000","upl":"0","lever":"5","mgnMode":"isolated","liqPx":""}"""));

        var positions = await host.Client.GetPositionsAsync();

        Assert.HasCount(2, positions, "pos 为 0 的合约不是持仓");
        var btc = positions.Single(position => position.Symbol == "BTCUSDT");
        Assert.AreEqual(-0.12m, btc.PositionAmt, "空头 12 张 × 0.01 = -0.12 BTC，符号保留");
        Assert.AreEqual(0.12m, btc.MaxQty);
        Assert.AreEqual(70000m, btc.LiquidationPrice);
        var pepe = positions.Single(position => position.Symbol == "PEPEUSDT");
        Assert.AreEqual(30_000_000m, pepe.PositionAmt, "3 张 × 1000 万 = 3000 万 PEPE");
        Assert.AreEqual(0m, pepe.LiquidationPrice, "强平价为空按 0 处理");
    }

    [TestMethod]
    public async Task GetPositions_WhenNothingIsHeld_ShouldNotFetchInstrumentSpecs()
    {
        var host = new OkxTestHost();

        var positions = await host.Client.GetPositionsAsync();

        Assert.IsEmpty(positions);
        Assert.AreEqual(0, host.CountOf("GET", "/api/v5/public/instruments"));
    }

    [TestMethod]
    public async Task InstrumentSpecs_ShouldBeCachedAcrossCalls()
    {
        var host = new OkxTestHost();
        host.On("GET", OrderPath, OkxTestHost.Data(OkxTestHost.OrderJson("BTC-USDT-SWAP", "7001", "live", "100", "0")));

        await host.Client.GetOrderAsync("BTCUSDT", "7001");
        await host.Client.GetOrderAsync("BTCUSDT", "7001");
        await host.Client.GetOrderAsync("BTCUSDT", "7001");

        Assert.AreEqual(1, host.CountOf("GET", "/api/v5/public/instruments"), "合约规格几乎不变，下单热路径不能每次都请求");
    }
}
