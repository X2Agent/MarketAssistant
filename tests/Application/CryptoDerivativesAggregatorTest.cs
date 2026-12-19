using System.Globalization;
using System.Net;
using System.Web;
using MarketAssistant.Agents.Tools.Crypto;
using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.Market;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using TestMarketAssistant.DataProviders;

namespace TestMarketAssistant.Application;

/// <summary>
/// 跨场所永续合约汇总与情绪工具入口的单元测试：三个场所共用一个按主机路由的 HTTP 桩，
/// 夹具取自各场所真实响应的字段形态与已实测的口径（见 DataProviders/AGENTS.md）。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class CryptoDerivativesAggregatorTest
{
    private const long NextFundingTime = 1_795_968_000_000;

    // Binance 的 fundingTime 带毫秒级抖动，结算周期按“下次结算 - 最近结算”取整到小时
    private const long LastSettlement8HoursEarlier = NextFundingTime - 28_800_000 + 5;
    private const long LastSettlement4HoursEarlier = NextFundingTime - 14_400_000 + 5;

    private static readonly string BinanceBtcPremium = $$"""{"symbol":"BTCUSDT","markPrice":"58500.00","indexPrice":"58520.00","lastFundingRate":"0.00010000","interestRate":"0.00010000","nextFundingTime":{{NextFundingTime}},"time":1795946555000}""";
    private static readonly string BinancePepePremium = $$"""{"symbol":"1000PEPEUSDT","markPrice":"0.00329810","indexPrice":"0.00329950","lastFundingRate":"-0.00058761","interestRate":"0.00010000","nextFundingTime":{{NextFundingTime}},"time":1795946555000}""";

    // OKX 的结算周期由 fundingTime → nextFundingTime 的差值给出（这里同为 8 小时），合约名不带千倍前缀
    private static readonly string OkxBtcFunding =
        $$"""{"code":"0","msg":"","data":[{"instId":"BTC-USDT-SWAP","fundingRate":"-0.00002598","fundingTime":"{{NextFundingTime - 28_800_000}}","nextFundingTime":"{{NextFundingTime}}","settFundingRate":"-0.00001234"}]}""";

    private static readonly string OkxPepeFunding =
        $$"""{"code":"0","msg":"","data":[{"instId":"PEPE-USDT-SWAP","fundingRate":"-0.00035803","fundingTime":"{{NextFundingTime - 28_800_000}}","nextFundingTime":"{{NextFundingTime}}","settFundingRate":"-0.00010710"}]}""";

    // 合约不存在：OKX 用 51001，HTTP 仍是 200
    private const string OkxInstrumentNotFound = """{"code":"51001","msg":"Instrument ID does not exist","data":[]}""";

    private static readonly string OkxMarkPrices =
        $$"""{"code":"0","msg":"","data":[{"instId":"BTC-USDT-SWAP","instType":"SWAP","markPx":"58558.5","ts":"1796143771411"},{"instId":"PEPE-USDT-SWAP","instType":"SWAP","markPx":"0.0032983","ts":"1796143771411"}]}""";

    private static readonly string OkxOpenInterest =
        $$"""{"code":"0","msg":"","data":[{"instId":"BTC-USDT-SWAP","oi":"36237.2","oiCcy":"35.7","oiUsd":"2087348904.94","ts":"1796143771411"},{"instId":"PEPE-USDT-SWAP","oi":"123","oiCcy":"1000","oiUsd":"40859591.10","ts":"1796143771411"}]}""";

    private const string HyperliquidTable = """
        [
          {"universe":[{"name":"BTC","szDecimals":5},{"name":"kPEPE","szDecimals":0}]},
          [
            {"funding":"0.0000206","openInterest":"36237.20674","markPx":"58576.0"},
            {"funding":"-0.0000309701","openInterest":"4575359194.0","markPx":"0.003299"}
          ]
        ]
        """;

    // 汇总结果按展示精度取整：持仓名义值取整数美元，年化费率取两位小数
    private static readonly decimal HyperliquidBtcOpenInterestUsd = Math.Round(36237.20674m * 58576.0m);

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        StubHttpHandler.Json(json, status);

    private static string Query(HttpRequestMessage request, string key) =>
        HttpUtility.ParseQueryString(request.RequestUri!.Query)[key] ?? string.Empty;

    private static HttpResponseMessage BinanceResponse(HttpRequestMessage request, long lastSettlement)
    {
        var symbol = Query(request, "symbol");
        var path = request.RequestUri!.AbsolutePath;

        // 默认没有任何合约调整过结算周期（fundingInfo 只列调整过的合约），周期由结算时间推算
        if (path == "/fapi/v1/fundingInfo")
            return Json("[]");

        if (symbol is not ("BTCUSDT" or "1000PEPEUSDT"))
            return Json("""{"code":-1121,"msg":"Invalid symbol."}""", HttpStatusCode.BadRequest);

        return path switch
        {
            "/fapi/v1/premiumIndex" => Json(symbol == "BTCUSDT" ? BinanceBtcPremium : BinancePepePremium),
            "/fapi/v1/fundingRate" => Json($$"""[{"symbol":"{{symbol}}","fundingRate":"0.00010000","fundingTime":{{lastSettlement}}}]"""),
            "/futures/data/openInterestHist" => Json($$"""[{"symbol":"{{symbol}}","sumOpenInterest":"90000.0","sumOpenInterestValue":"5265000000.0","timestamp":1795946400000}]"""),
            _ => throw new InvalidOperationException(path)
        };
    }

    /// <summary>
    /// OKX 的资金费率只接受单个 instId；标记价与持仓量是一次取全市场的批量表。
    /// </summary>
    private static HttpResponseMessage OkxResponse(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        return path switch
        {
            "/api/v5/public/funding-rate" => Query(request, "instId") switch
            {
                "BTC-USDT-SWAP" => Json(OkxBtcFunding),
                "PEPE-USDT-SWAP" => Json(OkxPepeFunding),
                _ => Json(OkxInstrumentNotFound)
            },
            "/api/v5/public/mark-price" => Json(OkxMarkPrices),
            "/api/v5/public/open-interest" => Json(OkxOpenInterest),
            _ => throw new InvalidOperationException(path)
        };
    }

    /// <summary>
    /// 默认场景：BTC 三个场所都有数据，Binance 周期 8 小时；overrides 按主机替换某个场所的响应。
    /// </summary>
    private static (CryptoDerivativesAggregator Aggregator, StubHttpHandler Handler, BinanceMarketDataService Binance) CreateAggregator(
        Func<HttpRequestMessage, HttpResponseMessage?>? overrides = null,
        long binanceLastSettlement = LastSettlement8HoursEarlier)
    {
        var handler = new StubHttpHandler(request =>
            overrides?.Invoke(request)
            ?? request.RequestUri!.Host switch
            {
                "fapi.binance.com" => BinanceResponse(request, binanceLastSettlement),
                "www.okx.com" => OkxResponse(request),
                "api.hyperliquid.xyz" => Json(HyperliquidTable),
                var host => throw new InvalidOperationException(host)
            });
        var factory = handler.CreateFactory(name => name switch
        {
            "BinanceFutures" => new Uri("https://fapi.binance.com"),
            "Okx" => new Uri("https://www.okx.com/"),
            "Hyperliquid" => new Uri("https://api.hyperliquid.xyz/"),
            _ => throw new InvalidOperationException(name)
        });

        var binance = new BinanceMarketDataService(
            factory, NullLogger<BinanceMarketDataService>.Instance, new MemoryCache(new MemoryCacheOptions()));
        var aggregator = new CryptoDerivativesAggregator(
            [
                new BinanceDerivativesSource(binance),
                new OkxDerivativesSource(new OkxClient(factory), new MemoryCache(new MemoryCacheOptions())),
                new HyperliquidDerivativesSource(new HyperliquidClient(factory, new MemoryCache(new MemoryCacheOptions())))
            ],
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<CryptoDerivativesAggregator>.Instance);
        return (aggregator, handler, binance);
    }

    private static bool IsHost(HttpRequestMessage request, string host) => request.RequestUri!.Host == host;

    [TestMethod]
    public async Task GetAsync_AllVenuesListed_AnnualizesOnSameBasisAndReportsSpread()
    {
        var (aggregator, _, _) = CreateAggregator();

        var result = await aggregator.GetAsync("BTC");

        Assert.AreEqual("BTC", result.Symbol);
        Assert.AreSequenceEqual(["Binance", "OKX", "Hyperliquid"], result.Venues.Select(v => v.Venue).ToList());
        Assert.IsTrue(result.Venues.All(v => v.Status == VenueDataStatus.Available));

        var (binance, okx, hyperliquid) = (result.Venues[0], result.Venues[1], result.Venues[2]);
        Assert.AreEqual(8, binance.FundingIntervalHours);
        Assert.AreEqual(0.01m, binance.FundingRatePercent);
        Assert.AreEqual(10.95m, binance.AnnualizedFundingPercent);
        Assert.AreEqual(8, okx.FundingIntervalHours, "OKX 的周期由 nextFundingTime − fundingTime 得出");
        Assert.AreEqual(-0.002598m, okx.FundingRatePercent);
        Assert.AreEqual(-2.84m, okx.AnnualizedFundingPercent);
        Assert.AreEqual(1, hyperliquid.FundingIntervalHours);
        Assert.AreEqual(0.00206m, hyperliquid.FundingRatePercent);
        Assert.AreEqual(18.05m, hyperliquid.AnnualizedFundingPercent, "每小时结算的费率必须按 8760 小时年化，才能与 8 小时周期的场所同口径比较");

        Assert.AreEqual("Hyperliquid", result.HighestFundingVenue);
        Assert.AreEqual("OKX", result.LowestFundingVenue);
        Assert.AreEqual(20.89m, result.AnnualizedFundingSpreadPercent);

        Assert.AreEqual(5265000000m, binance.OpenInterestUsd);
        Assert.AreEqual(2087348905m, okx.OpenInterestUsd, "OKX 取 oiUsd（已是单边名义美元），不是合约张数");
        Assert.AreEqual(HyperliquidBtcOpenInterestUsd, hyperliquid.OpenInterestUsd);
        Assert.AreEqual(5265000000m + 2087348905m + HyperliquidBtcOpenInterestUsd, result.TotalOpenInterestUsd);
    }

    [TestMethod]
    public async Task GetAsync_BinanceSettlementIntervalFollowsLastSettlementTime()
    {
        var (aggregator, _, _) = CreateAggregator(binanceLastSettlement: LastSettlement4HoursEarlier);

        var binance = (await aggregator.GetAsync("BTC")).Venues[0];

        Assert.AreEqual(4, binance.FundingIntervalHours);
        Assert.AreEqual(21.9m, binance.AnnualizedFundingPercent);
    }

    [TestMethod]
    public async Task GetAsync_BinanceListedInFundingInfo_UsesTheAuthoritativeIntervalInsteadOfInferringIt()
    {
        // 结算时刻前后最近一次记录可能还没写入：推算会得到 16 小时（2 倍周期），年化被折半；fundingInfo 给的 4 小时才是真实周期
        var (aggregator, handler, _) = CreateAggregator(
            request => request.RequestUri!.AbsolutePath == "/fapi/v1/fundingInfo"
                ? Json("""[{"symbol":"BTCUSDT","adjustedFundingRateCap":"0.02500000","adjustedFundingRateFloor":"-0.02500000","fundingIntervalHours":4,"disclaimer":false}]""")
                : null,
            binanceLastSettlement: NextFundingTime - 57_600_000 + 5);

        var binance = (await aggregator.GetAsync("BTC")).Venues[0];

        Assert.AreEqual(4, binance.FundingIntervalHours);
        Assert.AreEqual(21.9m, binance.AnnualizedFundingPercent, "0.01% × 8760 ÷ 4 小时");
        Assert.HasCount(1, handler.RequestUrls.Where(url => url.Contains("/fapi/v1/fundingInfo")).ToList());
    }

    [TestMethod]
    public async Task GetAsync_BinanceNotListedInFundingInfo_FallsBackToTheSettlementTimeDifference()
    {
        var (aggregator, _, _) = CreateAggregator(
            request => request.RequestUri!.AbsolutePath == "/fapi/v1/fundingInfo"
                ? Json("""[{"symbol":"ETHUSDT","fundingIntervalHours":1}]""")
                : null,
            binanceLastSettlement: LastSettlement4HoursEarlier);

        var binance = (await aggregator.GetAsync("BTC")).Venues[0];

        Assert.AreEqual(4, binance.FundingIntervalHours, "BTCUSDT 不在列表里：用下次结算 − 最近一次已结算推算");
    }

    [TestMethod]
    public async Task GetAsync_BinanceIntervalInferredAsZero_ReportsUnknownIntervalInsteadOfFailingTheVenue()
    {
        // 最近一次结算记录晚到下次结算前 10 分钟：取整到 0 小时。年化不能除以 0，周期按未知处理
        var (aggregator, _, _) = CreateAggregator(binanceLastSettlement: NextFundingTime - 600_000);

        var binance = (await aggregator.GetAsync("BTC")).Venues[0];

        Assert.AreEqual(VenueDataStatus.Available, binance.Status);
        Assert.IsNull(binance.FundingIntervalHours);
        Assert.IsNull(binance.AnnualizedFundingPercent);
        Assert.AreEqual(0.01m, binance.FundingRatePercent, "单期费率仍然可用");
    }

    [TestMethod]
    public async Task GetAsync_ThousandMultiplierContracts_AreFoundByVenueNamingAndPriceIsPerCoin()
    {
        var (aggregator, handler, _) = CreateAggregator();

        var result = await aggregator.GetAsync("PEPE");

        Assert.AreSequenceEqual(
            ["1000PEPEUSDT", "PEPE-USDT-SWAP", "kPEPE"],
            result.Venues.Select(v => v.Contract).ToList());
        Assert.IsTrue(result.Venues.All(v => v.Status == VenueDataStatus.Available));
        Assert.AreEqual(0.00329810m / 1000, result.Venues[0].MarkPrice, "Binance 千倍合约的标记价要折算回每 1 个币");
        Assert.AreEqual(0.0032983m, result.Venues[1].MarkPrice, "OKX 的合约名不带千倍前缀，标记价本身就是每 1 个币");
        Assert.AreEqual(0.003299m / 1000, result.Venues[2].MarkPrice, "Hyperliquid 的 kPEPE 标记价以千枚为单位");
        Assert.AreEqual(Math.Round(4575359194.0m * 0.003299m), result.Venues[2].OpenInterestUsd, "千倍合约的持仓名义值按合约单位 × 合约标记价，不需要再换算");
        Assert.Contains("https://fapi.binance.com/fapi/v1/premiumIndex?symbol=PEPEUSDT", handler.RequestUrls, "应先按常规命名探测，再回退千倍合约");
    }

    [TestMethod]
    public async Task GetAsync_VenueWithoutContract_IsNotListedAndOthersAreStillCompared()
    {
        var (aggregator, _, _) = CreateAggregator(request => IsHost(request, "www.okx.com") ? Json(OkxInstrumentNotFound) : null);

        var result = await aggregator.GetAsync("BTC");

        var okx = result.Venues[1];
        Assert.AreEqual(VenueDataStatus.NotListed, okx.Status);
        Assert.IsNull(okx.FundingRatePercent);
        Assert.IsNull(okx.Error);
        Assert.AreEqual("Hyperliquid", result.HighestFundingVenue);
        Assert.AreEqual("Binance", result.LowestFundingVenue);
        Assert.AreEqual(18.05m - 10.95m, result.AnnualizedFundingSpreadPercent);
        Assert.AreEqual(5265000000m + HyperliquidBtcOpenInterestUsd, result.TotalOpenInterestUsd);
    }

    [TestMethod]
    public async Task GetAsync_ContractListedNowhere_ReturnsAllNotListedWithoutSpread()
    {
        var (aggregator, _, _) = CreateAggregator();

        var result = await aggregator.GetAsync("NOPE");

        Assert.IsTrue(result.Venues.All(v => v.Status == VenueDataStatus.NotListed));
        Assert.IsNull(result.AnnualizedFundingSpreadPercent);
        Assert.AreEqual(0m, result.TotalOpenInterestUsd);
    }

    [TestMethod]
    public async Task GetAsync_OneVenueRegionBlocked_IsIsolatedAndMarkedFailedWithShortReason()
    {
        var (aggregator, _, _) = CreateAggregator(request => IsHost(request, "fapi.binance.com")
            ? Json("""{"code":0,"msg":"Service unavailable from a restricted location"}""", HttpStatusCode.UnavailableForLegalReasons)
            : null);

        var result = await aggregator.GetAsync("BTC");

        var binance = result.Venues[0];
        Assert.AreEqual(VenueDataStatus.Failed, binance.Status);
        Assert.AreEqual("币安服务在当前地区不可用", binance.Error, "多行的地区限制提示只保留首行原因");
        Assert.IsNull(binance.FundingRatePercent, "失败场所的数据未知，不能填 0");
        Assert.AreEqual(VenueDataStatus.Available, result.Venues[1].Status);
        Assert.AreEqual(VenueDataStatus.Available, result.Venues[2].Status);
        Assert.AreEqual("Hyperliquid", result.HighestFundingVenue);
        Assert.AreEqual("OKX", result.LowestFundingVenue);
        Assert.AreEqual(2087348905m + HyperliquidBtcOpenInterestUsd, result.TotalOpenInterestUsd);
    }

    [TestMethod]
    public async Task GetAsync_ServerError_IsFailedNotConfusedWithMissingContract()
    {
        var (aggregator, _, _) = CreateAggregator(request => IsHost(request, "www.okx.com")
            ? Json("""{"code":"50011","msg":"Rate limit reached","data":[]}""")
            : null);

        var okx = (await aggregator.GetAsync("BTC")).Venues[1];

        Assert.AreEqual(VenueDataStatus.Failed, okx.Status);
        Assert.IsFalse(string.IsNullOrWhiteSpace(okx.Error));
    }

    [TestMethod]
    public async Task GetAsync_SingleAvailableVenue_HasNoSpread()
    {
        var (aggregator, _, _) = CreateAggregator(request =>
            IsHost(request, "www.okx.com") ? Json(OkxInstrumentNotFound)
            : IsHost(request, "api.hyperliquid.xyz") ? Json("""[{"universe":[]},[]]""")
            : null);

        var result = await aggregator.GetAsync("BTC");

        Assert.AreEqual(VenueDataStatus.Available, result.Venues[0].Status);
        Assert.IsNull(result.AnnualizedFundingSpreadPercent);
        Assert.IsNull(result.HighestFundingVenue);
        Assert.IsNull(result.LowestFundingVenue);
    }

    [TestMethod]
    [DataRow("BTC")]
    [DataRow("btcusdt")]
    [DataRow("BTC/USDT")]
    [DataRow("crypto.BTC")]
    public async Task GetAsync_AcceptsCommonSymbolForms(string input)
    {
        var (aggregator, _, _) = CreateAggregator();

        var result = await aggregator.GetAsync(input);

        Assert.AreEqual("BTC", result.Symbol);
        Assert.IsTrue(result.Venues.All(v => v.Status == VenueDataStatus.Available));
    }

    [TestMethod]
    public async Task GetAsync_Cancelled_PropagatesInsteadOfBecomingFailedVenue()
    {
        var (aggregator, _, _) = CreateAggregator(_ => throw new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(() => aggregator.GetAsync("BTC"));
    }

    // 近 7 天已结算：Binance 三次（其中一次为负）
    private const string BinanceBtcSettled = """
        [{"symbol":"BTCUSDT","fundingRate":"0.00010000","fundingTime":1795910400000},
         {"symbol":"BTCUSDT","fundingRate":"-0.00005000","fundingTime":1795939200000},
         {"symbol":"BTCUSDT","fundingRate":"0.00020000","fundingTime":1795968000000}]
        """;

    // OKX 历史：两次结算，其中一次为负。OKX 历史接口只能从某点起取回、7 天窗口在本地过滤，
    // 所以结算时间取相对现在的近几天，不能写死绝对时间（写死的时间会随日子推移掉出窗口）
    private static readonly DateTimeOffset OkxFirstSettlement =
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds());

    private static readonly DateTimeOffset OkxSecondSettlement =
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds());

    private static readonly string OkxBtcSettled = $$"""
        {"code":"0","msg":"","data":[
          {"instId":"BTC-USDT-SWAP","fundingRate":"0.00002172","fundingTime":"{{OkxFirstSettlement.ToUnixTimeMilliseconds()}}"},
          {"instId":"BTC-USDT-SWAP","fundingRate":"-0.00000531","fundingTime":"{{OkxSecondSettlement.ToUnixTimeMilliseconds()}}"}]}
        """;

    private const string HyperliquidBtcSettled = """
        [{"coin":"BTC","fundingRate":"0.0000125","premium":"-0.0002098907","time":1795345200049},
         {"coin":"BTC","fundingRate":"-0.0000039107","premium":"-0.0005312856","time":1795942800039},
         {"coin":"BTC","fundingRate":"-0.0000071222","premium":"-0.0005569777","time":1795946400032}]
        """;

    // Binance 的结算周期探测也读 fundingRate（limit=1），只有 7 天窗口查询（limit=1000）才换成已结算历史
    private static HttpResponseMessage? SettledHistoryOverrides(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/fapi/v1/fundingRate" && Query(request, "limit") == "1000")
            return Json(BinanceBtcSettled);
        if (path == "/api/v5/public/funding-rate-history")
            return Json(OkxBtcSettled);

        return IsHost(request, "api.hyperliquid.xyz") && request.Content!.ReadAsStringAsync().Result.Contains("fundingHistory")
            ? Json(HyperliquidBtcSettled)
            : null;
    }

    [TestMethod]
    public async Task GetFundingHistoryAsync_Binance_SumsSettledRatesAndCountsNegativeSettlements()
    {
        var (aggregator, handler, _) = CreateAggregator(SettledHistoryOverrides);
        var quote = (await aggregator.GetAsync("BTC")).Venues[0];

        var history = await aggregator.GetFundingHistoryAsync(quote);

        Assert.AreEqual(new FundingHistorySummary(0.025m, 3, 1), history);
        Assert.IsTrue(
            handler.RequestUrls.Any(url => url.Contains("/fapi/v1/fundingRate?symbol=BTCUSDT") && url.Contains("startTime=")),
            "必须带 startTime 限定在近 7 天窗口内");
    }

    [TestMethod]
    public async Task GetFundingHistoryAsync_Okx_SumsSettledRatesAndCountsNegativeSettlements()
    {
        var (aggregator, handler, _) = CreateAggregator(SettledHistoryOverrides);
        var quote = (await aggregator.GetAsync("BTC")).Venues[1];

        var history = await aggregator.GetFundingHistoryAsync(quote);

        Assert.AreEqual(new FundingHistorySummary(0.001641m, 2, 1), history);
        var url = handler.RequestUrls.Single(u => u.Contains("/api/v5/public/funding-rate-history"));
        Assert.Contains("instId=BTC-USDT-SWAP", url);
        Assert.Contains("limit=100", url);
    }

    [TestMethod]
    public async Task GetFundingHistoryAsync_Hyperliquid_UsesPerpNameAndHourlyRecords()
    {
        var (aggregator, handler, _) = CreateAggregator(SettledHistoryOverrides);
        var quote = (await aggregator.GetAsync("BTC")).Venues[2];

        var history = await aggregator.GetFundingHistoryAsync(quote);

        Assert.AreEqual(new FundingHistorySummary(0.000147m, 3, 2), history);
        var body = handler.RequestBodies.Single(b => b.Contains("fundingHistory"));
        Assert.Contains("\"coin\":\"BTC\"", body);
        Assert.Contains("\"startTime\":", body);
    }

    [TestMethod]
    public async Task GetFundingHistoryAsync_SecondCallForSameContract_IsServedFromCache()
    {
        var (aggregator, handler, _) = CreateAggregator(SettledHistoryOverrides);
        var quote = (await aggregator.GetAsync("BTC")).Venues[1];

        await aggregator.GetFundingHistoryAsync(quote);
        await aggregator.GetFundingHistoryAsync(quote);

        Assert.HasCount(1, handler.RequestUrls.Where(u => u.Contains("/api/v5/public/funding-rate-history")).ToList());
    }

    [TestMethod]
    public async Task GetFundingHistoryAsync_VenueFailure_PropagatesInsteadOfLooksLikeNoHistory()
    {
        var (aggregator, _, _) = CreateAggregator(request =>
            request.RequestUri!.AbsolutePath == "/api/v5/public/funding-rate-history"
                ? Json("""{"code":"50011","msg":"Too many requests","data":[]}""")
                : null);
        var quote = (await aggregator.GetAsync("BTC")).Venues[1];

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => aggregator.GetFundingHistoryAsync(quote));
    }

    private static readonly DateTimeOffset WindowStart = DateTimeOffset.FromUnixTimeMilliseconds(1_795_900_000_000);

    private static readonly DateTimeOffset WindowEnd = DateTimeOffset.FromUnixTimeMilliseconds(1_795_970_000_000);

    private static SettledFunding Settled(long milliseconds, decimal rate) =>
        new(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds), rate);

    [TestMethod]
    public async Task GetSettledFundingAsync_Binance_RequestsTheGivenWindowAndKeepsSettlementTimes()
    {
        var (aggregator, handler, _) = CreateAggregator(SettledHistoryOverrides);

        var settled = await aggregator.GetSettledFundingAsync("Binance", "BTCUSDT", WindowStart, WindowEnd);

        Assert.AreSequenceEqual(
            [Settled(1_795_910_400_000, 0.0001m), Settled(1_795_939_200_000, -0.00005m), Settled(1_795_968_000_000, 0.0002m)],
            settled);
        var url = handler.RequestUrls.Single(u => u.Contains("/fapi/v1/fundingRate"));
        Assert.Contains("startTime=1795900000000", url, "窗口起点由调用方给定，不是固定的近 7 天");
        Assert.Contains("endTime=1795970000000", url);
        Assert.Contains("limit=1000", url);
    }

    [TestMethod]
    public async Task GetSettledFundingAsync_Okx_FiltersToTheGivenWindowLocally()
    {
        var (aggregator, _, _) = CreateAggregator(SettledHistoryOverrides);

        var settled = await aggregator.GetSettledFundingAsync(
            "OKX", "BTC-USDT-SWAP", OkxFirstSettlement.AddHours(-1), OkxSecondSettlement.AddHours(1));

        Assert.AreSequenceEqual(
            [new SettledFunding(OkxFirstSettlement, 0.00002172m), new SettledFunding(OkxSecondSettlement, -0.00000531m)],
            settled.OrderBy(record => record.SettledAt).ToList());
    }

    [TestMethod]
    public async Task GetSettledFundingAsync_Okx_DropsRecordsOutsideTheWindow()
    {
        var (aggregator, _) = (CreateAggregator(SettledHistoryOverrides).Aggregator, 0);

        var end = OkxFirstSettlement.AddHours(1);
        var settled = await aggregator.GetSettledFundingAsync(
            "OKX", "BTC-USDT-SWAP", OkxFirstSettlement.AddHours(-1), end);

        Assert.AreEqual(1, settled.Count, "OKX 不保证窗口边界，终点之后的记录必须在本地剔除");
        Assert.IsTrue(settled.All(record => record.SettledAt <= end));
    }

    [TestMethod]
    public async Task GetSettledFundingAsync_Hyperliquid_SendsStartAndDropsRecordsAfterEnd()
    {
        var (aggregator, handler, _) = CreateAggregator(SettledHistoryOverrides);
        var end = DateTimeOffset.FromUnixTimeMilliseconds(1_795_944_000_000);

        var settled = await aggregator.GetSettledFundingAsync("Hyperliquid", "BTC", WindowStart, end);

        Assert.IsFalse(settled.Any(record => record.SettledAt > end), "Hyperliquid 接口只有起点，终点之后的记录必须在本地剔除");
        Assert.AreEqual(1_795_942_800_039, settled.Max(record => record.SettledAt.ToUnixTimeMilliseconds()));
        var body = handler.RequestBodies.Single(b => b.Contains("fundingHistory"));
        Assert.Contains("\"coin\":\"BTC\"", body);
        Assert.Contains("\"startTime\":1795900000000", body);
    }

    [TestMethod]
    public async Task GetSettledFundingAsync_RemovedVenue_ThrowsInsteadOfLookingLikeNoSettlements()
    {
        var (aggregator, _, _) = CreateAggregator();

        // Bybit 已移除：历史记录里仍可能出现该场所名，取数必须明确失败而不是当成"没有结算"
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(
            () => aggregator.GetSettledFundingAsync("Bybit", "BTCUSDT", WindowStart, WindowEnd));
    }

    [TestMethod]
    public async Task Tool_PartialFailure_StillReturnsResult()
    {
        var (aggregator, _, binance) = CreateAggregator(request => IsHost(request, "www.okx.com")
            ? Json("""{"code":"50011","msg":"Rate limit reached","data":[]}""")
            : null);
        var tools = new CryptoSentimentTools(NullLogger<CryptoSentimentTools>.Instance, binance, aggregator);

        var result = await tools.GetCrossVenueDerivativesAsync("BTC");

        Assert.AreEqual(VenueDataStatus.Failed, result.Venues[1].Status);
        Assert.AreEqual(VenueDataStatus.Available, result.Venues[0].Status);
    }

    [TestMethod]
    public async Task Tool_AllVenuesFail_ThrowsFriendlyExceptionWithEveryReason()
    {
        var (aggregator, _, binance) = CreateAggregator(_ => Json("{}", HttpStatusCode.InternalServerError));
        var tools = new CryptoSentimentTools(NullLogger<CryptoSentimentTools>.Instance, binance, aggregator);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(() => tools.GetCrossVenueDerivativesAsync("BTC"));

        Assert.Contains("Binance:", exception.Message);
        Assert.Contains("OKX:", exception.Message);
        Assert.Contains("Hyperliquid:", exception.Message);
    }

    [TestMethod]
    public void Tool_GetFunctions_ExposesCrossVenueToolAlongsideExistingOnes()
    {
        var (aggregator, _, binance) = CreateAggregator();
        var tools = new CryptoSentimentTools(NullLogger<CryptoSentimentTools>.Instance, binance, aggregator);

        var names = tools.GetFunctions().Select(f => f.Name).ToList();

        Assert.AreSequenceEqual(
        [
            "GetFundingRate",
            "GetCrossVenueDerivatives",
            "GetGlobalLongShortRatio",
            "GetTopTraderAccountRatio",
            "GetTopTraderPositionRatio",
            "GetOpenInterest"
        ], names);
    }
}
