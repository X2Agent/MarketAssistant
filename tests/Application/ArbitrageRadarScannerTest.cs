using System.Net;
using System.Web;
using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Assets.Models;
using MarketAssistant.Applications.Favorites;
using MarketAssistant.Applications.Market;
using MarketAssistant.Applications.PriceAlert;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Core;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;

namespace TestMarketAssistant.Application;

/// <summary>
/// 套利雷达扫描的单元测试：所有数据来源共用一个按主机路由的 HTTP 桩，夹具取自各来源真实响应的字段形态。
/// 核心验收：某个来源不可用时雷达仍出结果，并在快照里标明是哪个来源、什么原因。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class ArbitrageRadarScannerTest
{
    private const string PepeAddress = "0x6982508145454Ce325dDbE47a25d4ec3d2311933";
    private const long NextFundingTime = 1_795_968_000_000;
    private const long LastSettlement8HoursEarlier = NextFundingTime - 28_800_000 + 5;

    private static readonly string BinanceBtcPremium = $$"""{"symbol":"BTCUSDT","markPrice":"58500.00","indexPrice":"58520.00","lastFundingRate":"0.00010000","interestRate":"0.00010000","nextFundingTime":{{NextFundingTime}},"time":1795946555000}""";
    private static readonly string BinancePepePremium = $$"""{"symbol":"1000PEPEUSDT","markPrice":"0.00329810","indexPrice":"0.00329950","lastFundingRate":"-0.00058761","interestRate":"0.00010000","nextFundingTime":{{NextFundingTime}},"time":1795946555000}""";

    // OKX 的结算周期由 fundingTime → nextFundingTime 给出（同为 8 小时），合约名不带千倍前缀
    private static readonly string OkxBtcFunding =
        $$"""{"code":"0","msg":"","data":[{"instId":"BTC-USDT-SWAP","fundingRate":"-0.00002598","fundingTime":"{{NextFundingTime - 28_800_000}}","nextFundingTime":"{{NextFundingTime}}","settFundingRate":"-0.00001234"}]}""";

    private static readonly string OkxPepeFunding =
        $$"""{"code":"0","msg":"","data":[{"instId":"PEPE-USDT-SWAP","fundingRate":"-0.00035803","fundingTime":"{{NextFundingTime - 28_800_000}}","nextFundingTime":"{{NextFundingTime}}","settFundingRate":"-0.00010710"}]}""";

    private const string OkxInstrumentNotFound = """{"code":"51001","msg":"Instrument ID does not exist","data":[]}""";

    private static readonly string OkxMarkPrices =
        $$"""{"code":"0","msg":"","data":[{"instId":"BTC-USDT-SWAP","instType":"SWAP","markPx":"58558.5","ts":"1796143771411"},{"instId":"PEPE-USDT-SWAP","instType":"SWAP","markPx":"0.0032983","ts":"1796143771411"}]}""";

    private static readonly string OkxOpenInterest =
        $$"""{"code":"0","msg":"","data":[{"instId":"BTC-USDT-SWAP","oi":"36237.2","oiCcy":"35.7","oiUsd":"2087348904.94","ts":"1796143771411"},{"instId":"PEPE-USDT-SWAP","oi":"123","oiCcy":"1000","oiUsd":"40859591.10","ts":"1796143771411"}]}""";

    // OKX 历史接口只能从最新往回取、7 天窗口在本地过滤：结算时间取相对现在的近几天，写死的绝对时间会随日子推移掉出窗口
    private static readonly string OkxSettled = $$"""
        {"code":"0","msg":"","data":[
          {"instId":"BTC-USDT-SWAP","fundingRate":"0.00002172","fundingTime":"{{DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds()}}"},
          {"instId":"BTC-USDT-SWAP","fundingRate":"-0.00000531","fundingTime":"{{DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds()}}"}]}
        """;

    private const string HyperliquidTable = """
        [
          {"universe":[{"name":"BTC","szDecimals":5},{"name":"kPEPE","szDecimals":0}]},
          [
            {"funding":"0.0000206","openInterest":"36237.20674","markPx":"58576.0"},
            {"funding":"-0.0000309701","openInterest":"4575359194.0","markPx":"0.003299"}
          ]
        ]
        """;

    private const string HyperliquidSettled = """
        [{"coin":"BTC","fundingRate":"0.0000125","premium":"-0.0002098907","time":1795345200049},
         {"coin":"BTC","fundingRate":"-0.0000039107","premium":"-0.0005312856","time":1795942800039},
         {"coin":"BTC","fundingRate":"-0.0000071222","premium":"-0.0005569777","time":1795946400032}]
        """;

    private const string SpotExchangeInfo = """
        {"symbols":[
          {"symbol":"BTCUSDT","status":"TRADING","baseAsset":"BTC","quoteAsset":"USDT"},
          {"symbol":"PEPEUSDT","status":"TRADING","baseAsset":"PEPE","quoteAsset":"USDT"},
          {"symbol":"USDCUSDT","status":"TRADING","baseAsset":"USDC","quoteAsset":"USDT"},
          {"symbol":"USDEUSDT","status":"TRADING","baseAsset":"USDE","quoteAsset":"USDT"}]}
        """;

    private const string SpotTickers = """
        [{"symbol":"BTCUSDT","lastPrice":"58500.00"},
         {"symbol":"PEPEUSDT","lastPrice":"0.00000330"},
         {"symbol":"USDCUSDT","lastPrice":"0.9999"},
         {"symbol":"USDEUSDT","lastPrice":"0.9915"}]
        """;

    private const string Stablecoins = """
        {"peggedAssets":[
          {"symbol":"USDC","name":"USD Coin","pegType":"peggedUSD","price":0.9998,"circulating":{"peggedUSD":70000000000}},
          {"symbol":"USDe","name":"Ethena USDe","pegType":"peggedUSD","price":0.992,"circulating":{"peggedUSD":6000000000}},
          {"symbol":"EURC","name":"Euro Coin","pegType":"peggedEUR","price":1.08,"circulating":{"peggedEUR":300000000}}]}
        """;

    /// <summary>
    /// 一个可调的“外部世界”：默认 BTC 与 PEPE 在三个场所都有合约、币安现货有报价、PEPE 在以太坊上有一个比 CEX 高 1% 的主池且审计通过。
    /// </summary>
    private sealed class RadarWorld : IDisposable
    {
        private readonly AlertRuleSymbolResolver _resolver;

        public RadarWorld(
            Func<HttpRequestMessage, HttpResponseMessage?>? overrides = null,
            string dexChain = "ethereum",
            string dexPriceUsd = "0.000003333",
            bool hasDexPool = true,
            string isHoneypot = "0",
            string sellTax = "0",
            IReadOnlyList<string>? favoriteCodes = null,
            IReadOnlyList<IVenueDerivativesSource>? extraSources = null,
            HedgeScope? hedgeScope = null)
        {
            var favorites = new Mock<IFavoriteService>();
            favorites.Setup(service => service.GetFavoritesCodesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync((favoriteCodes ?? []).Select(code => new FavoriteAsset { Code = code }).ToList());
            var services = new ServiceCollection();
            services.AddKeyedSingleton(MarketType.Crypto, favorites.Object);
            _resolver = new AlertRuleSymbolResolver(services.BuildServiceProvider(), NullLogger<AlertRuleSymbolResolver>.Instance);

            Handler = new StubHttpHandler(request => overrides?.Invoke(request) ?? Route(request, dexChain, dexPriceUsd, hasDexPool, isHoneypot, sellTax));
            var factory = Handler.CreateFactory(name => name switch
            {
                "BinanceFutures" => new Uri("https://fapi.binance.com"),
                "BinanceMarketData" => new Uri("https://data-api.binance.vision"),
                "Okx" => new Uri("https://www.okx.com/"),
                "Hyperliquid" => new Uri("https://api.hyperliquid.xyz/"),
                "DexScreener" => new Uri("https://api.dexscreener.com/"),
                "GoPlus" => new Uri("https://api.gopluslabs.io/"),
                "DefiLlama" => new Uri("https://api.llama.fi/"),
                _ => throw new InvalidOperationException(name)
            });

            var binance = new BinanceMarketDataService(
                factory, NullLogger<BinanceMarketDataService>.Instance, new MemoryCache(new MemoryCacheOptions()));
            var aggregator = new CryptoDerivativesAggregator(
                [
                    new BinanceDerivativesSource(binance),
                    new OkxDerivativesSource(new OkxClient(factory), new MemoryCache(new MemoryCacheOptions())),
                    new HyperliquidDerivativesSource(new HyperliquidClient(factory, new MemoryCache(new MemoryCacheOptions()))),
                    .. extraSources ?? []
                ],
                new MemoryCache(new MemoryCacheOptions()),
                NullLogger<CryptoDerivativesAggregator>.Instance);
            Scanner = new ArbitrageRadarScanner(
                _resolver,
                aggregator,
                binance,
                new DexScreenerClient(factory, NullLogger<DexScreenerClient>.Instance),
                new GoPlusSecurityClient(factory, NullLogger<GoPlusSecurityClient>.Instance),
                new DefiLlamaClient(factory, new MemoryCache(new MemoryCacheOptions())),
                new MemoryCache(new MemoryCacheOptions()),
                new FixedHedgeScope(hedgeScope ?? new HedgeScope(new HashSet<string>(), false)),
                NullLogger<ArbitrageRadarScanner>.Instance);
        }

        public ArbitrageRadarScanner Scanner { get; }

        public StubHttpHandler Handler { get; }

        public int RequestCount(string host) => Handler.RequestUrls.Count(url => new Uri(url).Host == host);

        public void Dispose() => _resolver.Dispose();
    }

    private sealed class FixedHedgeScope(HedgeScope scope) : IHedgeScopeProvider
    {
        public HedgeScope Current => scope;
    }

    /// <summary>
    /// 第 4 个场所的最小实现：证明新增场所只需要实现 <see cref="IVenueDerivativesSource"/> 并注册，
    /// 聚合器与雷达扫描不用改动。BTC 的年化资金费率（每 8 小时 0.05%）高于其余场所，会成为收取侧。
    /// </summary>
    private sealed class FakeVenueSource(bool unreachable = false) : IVenueDerivativesSource
    {
        public int SettledFundingRequests { get; private set; }

        public string Venue => "Bitget";

        public string SourceName => "Bitget 合约";

        public bool SupportsBatchOpenInterest => false;

        public Task<VenueDerivativesQuote?> GetPerpetualAsync(string baseAsset, CancellationToken cancellationToken) =>
            unreachable
                ? throw new HttpRequestException("No connection could be made")
                : Task.FromResult<VenueDerivativesQuote?>(
                    VenueQuoteBuilder.Build(Venue, $"{baseAsset}USDT_UMCBL", 0.0005m, 8, null, 1m, 1_000_000_000m));

        public Task<IReadOnlyDictionary<string, decimal>> GetOpenInterestByBaseSymbolAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SettledFunding>> GetSettledFundingAsync(
            string contract, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
        {
            SettledFundingRequests++;
            return Task.FromResult<IReadOnlyList<SettledFunding>>(
                [new(start.AddHours(8), 0.0005m), new(start.AddHours(16), 0.0005m), new(start.AddHours(24), 0.0005m)]);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        StubHttpHandler.Json(json, status);

    private static string Query(HttpRequestMessage request, string name) =>
        HttpUtility.ParseQueryString(request.RequestUri!.Query)[name]!;

    private static bool IsHost(HttpRequestMessage request, params string[] hosts) => hosts.Contains(request.RequestUri!.Host);

    private static HttpResponseMessage Route(
        HttpRequestMessage request, string dexChain, string dexPriceUsd, bool hasDexPool, string isHoneypot, string sellTax)
    {
        var path = request.RequestUri!.AbsolutePath;
        return request.RequestUri.Host switch
        {
            "fapi.binance.com" => BinanceFutures(request, path),
            "data-api.binance.vision" => Json(path == "/api/v3/exchangeInfo" ? SpotExchangeInfo : SpotTickers),
            "www.okx.com" => OkxResponse(request, path),
            "api.hyperliquid.xyz" => Json(request.Content!.ReadAsStringAsync().Result.Contains("fundingHistory") ? HyperliquidSettled : HyperliquidTable),
            "api.dexscreener.com" => Json(hasDexPool && Query(request, "q") == "PEPE" ? DexPepePool(dexChain, dexPriceUsd) : """{"pairs":[]}"""),
            "api.gopluslabs.io" => Json(GoPlusAudit(isHoneypot, sellTax)),
            "stablecoins.llama.fi" => Json(Stablecoins),
            var host => throw new InvalidOperationException(host)
        };
    }

    private static HttpResponseMessage BinanceFutures(HttpRequestMessage request, string path)
    {
        // fundingInfo 只列调整过结算周期的合约；夹具里没有，周期由结算时间推算
        if (path == "/fapi/v1/fundingInfo")
            return Json("[]");

        var symbol = Query(request, "symbol");
        if (symbol is not ("BTCUSDT" or "1000PEPEUSDT"))
            return Json("""{"code":-1121,"msg":"Invalid symbol."}""", HttpStatusCode.BadRequest);

        return path switch
        {
            "/fapi/v1/premiumIndex" => Json(symbol == "BTCUSDT" ? BinanceBtcPremium : BinancePepePremium),
            "/fapi/v1/fundingRate" => Json($$"""[{"symbol":"{{symbol}}","fundingRate":"0.00010000","fundingTime":{{LastSettlement8HoursEarlier}}}]"""),
            "/futures/data/openInterestHist" => Json($$"""[{"symbol":"{{symbol}}","sumOpenInterest":"90000.0","sumOpenInterestValue":"5265000000.0","timestamp":1795946400000}]"""),
            _ => throw new InvalidOperationException(path)
        };
    }

    /// <summary>
    /// OKX：资金费率只接受单个 instId；标记价与持仓量是一次取全市场的批量表。
    /// </summary>
    private static HttpResponseMessage OkxResponse(HttpRequestMessage request, string path)
    {
        if (path == "/api/v5/public/funding-rate-history")
            return Json(OkxSettled);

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

    // 夹具里连续的右大括号会和内插字符串的占位符冲突，所以这两处用占位符替换
    private static string DexPepePool(string chain, string priceUsd) => """
        {"pairs":[{"chainId":"{chain}","dexId":"uniswap","url":"https://dexscreener.com/{chain}/0xpool",
          "baseToken":{"address":"{address}","name":"Pepe","symbol":"PEPE"},
          "quoteToken":{"address":"0xweth","name":"Wrapped Ether","symbol":"WETH"},
          "priceUsd":"{price}","volume":{"h24":5000000},"liquidity":{"usd":2000000}}]}
        """.Replace("{chain}", chain).Replace("{address}", PepeAddress).Replace("{price}", priceUsd);

    private static string GoPlusAudit(string isHoneypot, string sellTax) => """
        {"code":1,"message":"OK","result":{"{address}":{"token_symbol":"PEPE","is_open_source":"1","is_honeypot":"{honeypot}","buy_tax":"0","sell_tax":"{sellTax}","holder_count":"300000"}}}
        """.Replace("{address}", PepeAddress).Replace("{honeypot}", isHoneypot).Replace("{sellTax}", sellTax);

    private static readonly ArbitrageRadarSetting DefaultSettings = new();

    private static ArbitrageOpportunity? Find(RadarSnapshot snapshot, ArbitrageKind kind, string symbol) =>
        snapshot.Opportunities.SingleOrDefault(item => item.Kind == kind && item.Symbol == symbol);

    private static RadarSourceStatus Source(RadarSnapshot snapshot, string name) => snapshot.Sources.Single(source => source.Name == name);

    [TestMethod]
    public async Task ScanAsync_AllSourcesHealthy_ProducesRankedOpportunitiesWithCostBreakdown()
    {
        using var world = new RadarWorld();

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.HasCount(7, snapshot.Sources);
        Assert.IsTrue(snapshot.Sources.All(source => source.IsAvailable));
        Assert.HasCount(10, snapshot.Symbols, "没有自选时是默认币种集合（桩没有持仓量数据，候选池为空）");
        Assert.AreSequenceEqual(
            ["CexDexSpread:PEPE", "FundingSpread:BTC", "FundingSpread:PEPE", "SpotPerpCarry:BTC"],
            snapshot.Opportunities.Select(item => $"{item.Kind}:{item.Symbol}").Order().ToList());
        Assert.AreSequenceEqual(
            snapshot.Opportunities
                .OrderBy(item => item.Verdict?.Level ?? ArbitrageVerdictLevel.Watchable)
                .ThenByDescending(item => item.Analysis.CapitalNetBps)
                .ToList(),
            snapshot.Opportunities.ToList(),
            "机会先按结论档位、再按投入本金回报（净盈亏 ÷ 占用资金）从高到低排序：期现与跨所的名义本金不同，不能按单腿名义的净值比");
        Assert.IsTrue(snapshot.Opportunities.All(item => item.Analysis.Costs.Count >= 2 && item.Analysis.Risks.Count >= 2), "每个机会都带成本分解与风险");

        var spread = Find(snapshot, ArbitrageKind.FundingSpread, "BTC")!;
        Assert.AreEqual("空 Hyperliquid / 多 OKX", spread.Structure);
        Assert.AreEqual(new OpportunityLeg("Hyperliquid", "BTC"), spread.IncomeLeg, "雷达战绩按这两条腿的场所与合约核对已结算费率，不解析结构文案");
        Assert.AreEqual(new OpportunityLeg("OKX", "BTC-USDT-SWAP"), spread.PayLeg);

        var pepeSpread = Find(snapshot, ArbitrageKind.FundingSpread, "PEPE")!;
        Assert.AreEqual(new OpportunityLeg("Hyperliquid", "kPEPE"), pepeSpread.IncomeLeg, "合约名是各场所自己的写法，不是统一的币种名");
        Assert.AreEqual(new OpportunityLeg("Binance", "1000PEPEUSDT"), pepeSpread.PayLeg);
        Assert.AreEqual(17.24m, spread.Analysis.NetAnnualizedPercent!.Value, 0.001m, "毛年化 20.89% 扣掉 30 bps 一次性成本折成的年化");
        Assert.AreEqual(5.24m, spread.Analysis.BreakEvenDays!.Value, 0.01m);
        Assert.IsTrue(
            spread.Analysis.Facts.Any(fact => fact.Contains("收取侧近 7 天累计") && fact.Contains("3 次结算，2 次为负") && fact.Contains("支付侧近 7 天累计 +0.002%")),
            "两侧近 7 天历史并列展示（收取侧 3 次结算 2 次为负，支付侧 OKX 累计 +0.002%）");
        Assert.IsTrue(
            spread.Analysis.Risks.Any(risk => risk.Contains("净利差") && risk.Contains("-0.001%") && risk.Contains("没有持续性")),
            "跨所看净利差：收取侧 +0.000147% − 支付侧 +0.001641% 为负，当前的费率差没有持续性");
        Assert.AreEqual(ArbitrageVerdictLevel.Watchable, spread.Verdict!.Level, "净利差累计不为正，不能判为值得做");
        Assert.Contains("净利差", spread.Verdict.ReasonText);
        Assert.IsTrue(
            spread.Analysis.Facts.Any(fact => fact.Contains("入场价差 +3 bps") && fact.Contains("未计入收益")),
            "做空侧 Hyperliquid 标记价 58576 高于做多侧 OKX 58558.5，价差有利：只列事实，不计入收益");
        Assert.AreEqual(spread.Analysis.NetBps, spread.Analysis.CapitalNetBps, 0.001m, "杠杆 2 时跨所每条腿的名义本金正好等于投入本金");

        var carry = Find(snapshot, ArbitrageKind.SpotPerpCarry, "BTC")!;
        Assert.AreEqual("现货 + 空 Hyperliquid", carry.Structure);
        Assert.AreEqual(new OpportunityLeg("Hyperliquid", "BTC"), carry.IncomeLeg);
        Assert.IsNull(carry.PayLeg, "期现结构的多头腿是现货，没有支付侧永续腿");
        Assert.AreEqual(39m, carry.Analysis.CostBps, "现货腿 10 bps + 永续腿 5.5 bps 各开平一次，加 4 次滑点");
        Assert.IsTrue(carry.Analysis.HasCapitalGap, "期现的永续名义本金小于占用资金");
        Assert.AreEqual(carry.Analysis.NetBps * 2m / 3m, carry.Analysis.CapitalNetBps, 0.001m, "杠杆 2 时期现的永续名义本金只占投入本金的 2/3，按本金算的回报比按单腿名义算的少三分之一");
        Assert.IsTrue(carry.HasCapitalRoe);
        Assert.Contains("按投入本金约 $10,000 计", carry.CapitalRoeText);
        Assert.IsTrue(carry.Analysis.Facts.Any(fact => fact.Contains("资金费只作用在这条腿上")));
        Assert.IsTrue(carry.Analysis.Facts.Any(fact => fact.Contains("基差 +0.13%")));
        Assert.AreSequenceEqual(["币安现货", "Hyperliquid"], carry.Sources.ToList());

        var cexDex = Find(snapshot, ArbitrageKind.CexDexSpread, "PEPE")!;
        Assert.AreEqual("买 Binance / 卖 ethereum DEX", cexDex.Structure);
        Assert.IsNull(cexDex.IncomeLeg, "CEX-DEX 没有永续腿，不进雷达机会战绩");
        Assert.IsNull(cexDex.PayLeg);
        Assert.AreEqual(100m, cexDex.Analysis.GrossBps, 0.01m);
        Assert.AreEqual(155m, cexDex.Analysis.CostBps, 0.01m, "含 CEX 价差冲击与提币费");
        Assert.IsNotNull(cexDex.Analysis.WhyNotDirectly, "净值为负的机会也列出来，用来说明为什么不能直接套");
        Assert.AreSequenceEqual(["Binance 现货", "DexScreener", "GoPlus"], cexDex.Sources.ToList());

        Assert.AreSequenceEqual(["USDe", "USDC"], snapshot.Stablecoins.Select(coin => coin.Symbol).ToList(), "按偏离从大到小；非美元锚定的 EURC 不参与");
        Assert.IsTrue(snapshot.Stablecoins[0].IsDepegged);
        Assert.AreEqual(0.9915m, snapshot.Stablecoins[0].VenuePrice);
        Assert.IsFalse(snapshot.Stablecoins[1].IsDepegged);
    }

    [TestMethod]
    public async Task ScanAsync_OkxAndHyperliquidUnreachable_StillWorksAndLabelsTheSources()
    {
        using var world = new RadarWorld(request =>
            IsHost(request, "www.okx.com", "api.hyperliquid.xyz") ? throw new HttpRequestException("No connection could be made") : null);

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.IsFalse(Source(snapshot, "OKX").IsAvailable);
        Assert.Contains("10/10 个币种请求失败", Source(snapshot, "OKX").Error!);
        Assert.IsFalse(Source(snapshot, "Hyperliquid").IsAvailable);
        Assert.Contains("10/10 个币种请求失败", Source(snapshot, "Hyperliquid").Error!);
        Assert.IsTrue(Source(snapshot, "Binance 合约").IsAvailable);
        Assert.IsTrue(Source(snapshot, "DefiLlama").IsAvailable);

        // 只剩币安一个场所：没有跨所费率差，但现货 + 永续与 CEX-DEX 仍然给出
        Assert.IsFalse(snapshot.Opportunities.Any(item => item.Kind == ArbitrageKind.FundingSpread));
        var carry = Find(snapshot, ArbitrageKind.SpotPerpCarry, "BTC")!;
        Assert.AreEqual("现货 + 空 Binance", carry.Structure);
        Assert.AreEqual(new OpportunityLeg("Binance", "BTCUSDT"), carry.IncomeLeg);
        Assert.IsNotNull(Find(snapshot, ArbitrageKind.CexDexSpread, "PEPE"));
        Assert.HasCount(2, snapshot.Stablecoins);
    }

    [TestMethod]
    public async Task ScanAsync_RegisteredFourthVenue_IsComparedWithoutScannerChanges()
    {
        var fourth = new FakeVenueSource();
        using var world = new RadarWorld(extraSources: [fourth]);

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.HasCount(8, snapshot.Sources, "新场所的数据来源状态由注册表生成，不在雷达里写死");
        Assert.IsTrue(Source(snapshot, "Bitget 合约").IsAvailable);

        var spread = Find(snapshot, ArbitrageKind.FundingSpread, "BTC")!;
        Assert.AreEqual("空 Bitget / 多 OKX", spread.Structure, "收取侧与支付侧从所有场所里取极值，而不是固定在原来的三个场所");
        Assert.AreEqual(new OpportunityLeg("Bitget", "BTCUSDT_UMCBL"), spread.IncomeLeg);
        Assert.AreEqual(new OpportunityLeg("OKX", "BTC-USDT-SWAP"), spread.PayLeg);

        var carry = Find(snapshot, ArbitrageKind.SpotPerpCarry, "BTC")!;
        Assert.AreEqual(new OpportunityLeg("Bitget", "BTCUSDT_UMCBL"), carry.IncomeLeg);
        Assert.IsGreaterThan(0, fourth.SettledFundingRequests, "近 7 天已结算历史也走新场所自己的实现");
    }

    [TestMethod]
    public async Task ScanAsync_FourthVenueUnreachable_IsIsolatedAndLabelledByItsOwnSourceName()
    {
        using var world = new RadarWorld(extraSources: [new FakeVenueSource(unreachable: true)]);

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.IsFalse(Source(snapshot, "Bitget 合约").IsAvailable);
        Assert.Contains("10/10 个币种请求失败", Source(snapshot, "Bitget 合约").Error!);
        Assert.IsTrue(Source(snapshot, "Hyperliquid").IsAvailable, "一个场所故障不影响其余场所");
        Assert.AreEqual("空 Hyperliquid / 多 OKX", Find(snapshot, ArbitrageKind.FundingSpread, "BTC")!.Structure);
    }

    [TestMethod]
    public async Task ScanAsync_WhenTheBestPairNeedsAnUnconfiguredVenue_ShouldAlsoOfferTheBestExecutablePair()
    {
        using var world = new RadarWorld(hedgeScope: new HedgeScope(new HashSet<string> { "Binance", "OKX" }, true));

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.AreSequenceEqual(
            ["FundingSpread:BTC", "SpotPerpCarry:BTC"],
            snapshot.ExecutableAlternatives.Select(item => $"{item.Kind}:{item.Symbol}").Order().ToList(),
            "BTC 的理论最优对要用 Hyperliquid，用户没有配置它；PEPE 的币安合约是千倍合约，不做单位换算所以不给替代");
        var spread = snapshot.ExecutableAlternatives.Single(item => item.Kind == ArbitrageKind.FundingSpread);
        Assert.AreEqual("空 Binance / 多 OKX", spread.Structure);
        Assert.AreEqual(new OpportunityLeg("Binance", "BTCUSDT"), spread.IncomeLeg);
        Assert.AreEqual(new OpportunityLeg("OKX", "BTC-USDT-SWAP"), spread.PayLeg);
        var carry = snapshot.ExecutableAlternatives.Single(item => item.Kind == ArbitrageKind.SpotPerpCarry);
        Assert.AreEqual("现货 + 空 Binance", carry.Structure);
        Assert.IsTrue(snapshot.ExecutableAlternatives.All(item => item.IsNetPositive), "替代只收扣费后为正的");

        Assert.IsFalse(
            snapshot.Opportunities.Any(item => item.Structure is "空 Binance / 多 OKX" or "现货 + 空 Binance" && item.Symbol == "BTC"),
            "替代不进 Opportunities：告警与机会战绩只认理论最优对，键与口径保持不变");
        Assert.AreEqual("空 Hyperliquid / 多 OKX", Find(snapshot, ArbitrageKind.FundingSpread, "BTC")!.Structure, "理论最优对照常展示");
    }

    [TestMethod]
    public async Task ScanAsync_WhenTheBestPairIsAlreadyExecutable_ShouldNotOfferAlternatives()
    {
        using var world = new RadarWorld(hedgeScope: new HedgeScope(new HashSet<string> { "Binance", "OKX", "Hyperliquid" }, true));

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.IsEmpty(snapshot.ExecutableAlternatives);
    }

    [TestMethod]
    public async Task ScanAsync_WithoutAnyConfiguredEnvironment_ShouldOfferNoAlternatives()
    {
        using var world = new RadarWorld();

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.IsEmpty(snapshot.ExecutableAlternatives);
    }
    [TestMethod]
    public async Task ScanAsync_DexScreenerDown_DropsOnlyCexDexAndNeverCallsGoPlus()
    {
        using var world = new RadarWorld(request =>
            IsHost(request, "api.dexscreener.com") ? Json("{}", HttpStatusCode.InternalServerError) : null);

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.IsFalse(Source(snapshot, "DexScreener").IsAvailable);
        Assert.Contains("搜索链上交易对失败", Source(snapshot, "DexScreener").Error!);
        Assert.IsFalse(snapshot.Opportunities.Any(item => item.Kind == ArbitrageKind.CexDexSpread));
        Assert.HasCount(3, snapshot.Opportunities);
        Assert.HasCount(2, snapshot.Stablecoins);
        Assert.AreEqual(0, world.RequestCount("api.gopluslabs.io"), "没有主池就不需要审计");
    }

    [TestMethod]
    public async Task ScanAsync_DefiLlamaDown_HasNoStablecoinsButOpportunitiesRemain()
    {
        using var world = new RadarWorld(request =>
            IsHost(request, "stablecoins.llama.fi") ? Json("{}", HttpStatusCode.ServiceUnavailable) : null);

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.IsFalse(Source(snapshot, "DefiLlama").IsAvailable);
        Assert.HasCount(0, snapshot.Stablecoins);
        Assert.HasCount(4, snapshot.Opportunities);
    }

    [TestMethod]
    public async Task ScanAsync_BinanceSpotDown_DropsSpotDependentSignalsOnly()
    {
        using var world = new RadarWorld(request =>
            IsHost(request, "data-api.binance.vision") ? Json("{}", HttpStatusCode.InternalServerError) : null);

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.IsFalse(Source(snapshot, "Binance 现货").IsAvailable);
        Assert.IsTrue(snapshot.Opportunities.All(item => item.Kind == ArbitrageKind.FundingSpread), "期现基差与 CEX-DEX 都依赖币安现货价");
        Assert.HasCount(2, snapshot.Opportunities);
        Assert.IsTrue(snapshot.Stablecoins.Single(coin => coin.Symbol == "USDe").IsDepegged, "脱锚以 DefiLlama 价格为准，不依赖币安报价");
        Assert.IsNull(snapshot.Stablecoins.Single(coin => coin.Symbol == "USDe").VenuePrice);
    }

    [TestMethod]
    public async Task ScanAsync_HoneypotMainPool_IsExcludedAfterAudit()
    {
        using var world = new RadarWorld(isHoneypot: "1");

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.AreEqual(1, world.RequestCount("api.gopluslabs.io"), "确实审计过，是审计结果把它排除的");
        Assert.IsNull(Find(snapshot, ArbitrageKind.CexDexSpread, "PEPE"));
        Assert.IsTrue(Source(snapshot, "GoPlus").IsAvailable);
    }

    [TestMethod]
    public async Task ScanAsync_TaxAboveLimitIsExcluded_AndModerateTaxIsCostedIn()
    {
        using var heavy = new RadarWorld(sellTax: "0.2");
        using var moderate = new RadarWorld(sellTax: "0.01");

        var heavySnapshot = await heavy.Scanner.ScanAsync(DefaultSettings);
        var moderateSnapshot = await moderate.Scanner.ScanAsync(DefaultSettings);

        Assert.IsNull(Find(heavySnapshot, ArbitrageKind.CexDexSpread, "PEPE"), "卖出税 20% 超过 3% 上限");
        var tax = Find(moderateSnapshot, ArbitrageKind.CexDexSpread, "PEPE")!.Analysis.Costs.Single(line => line.Label == "代币买卖税");
        Assert.AreEqual(100m, tax.Bps, "在 DEX 卖出，适用 1% 卖出税 = 100 bps");
    }

    [TestMethod]
    public async Task ScanAsync_ChainGoPlusCannotAudit_IsNotIncludedAndNeverCallsGoPlus()
    {
        using var world = new RadarWorld(dexChain: "sui");

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.IsNull(Find(snapshot, ArbitrageKind.CexDexSpread, "PEPE"), "无法审计就不能确认不是蜜罐，不纳入");
        Assert.AreEqual(0, world.RequestCount("api.gopluslabs.io"));
    }

    [TestMethod]
    public async Task ScanAsync_NoComparablePool_YieldsNoCexDexOpportunity()
    {
        using var noPool = new RadarWorld(hasDexPool: false);
        using var impostor = new RadarWorld(dexPriceUsd: "0.000015");

        var noPoolSnapshot = await noPool.Scanner.ScanAsync(DefaultSettings);
        var impostorSnapshot = await impostor.Scanner.ScanAsync(DefaultSettings);

        Assert.IsNull(Find(noPoolSnapshot, ArbitrageKind.CexDexSpread, "PEPE"));
        Assert.IsNull(Find(impostorSnapshot, ArbitrageKind.CexDexSpread, "PEPE"), "价格是 CEX 的 4.5 倍的同名代币不是同一资产");
        Assert.AreEqual(0, impostor.RequestCount("api.gopluslabs.io"));
        Assert.IsTrue(noPoolSnapshot.Sources.All(source => source.IsAvailable), "没有主池不是来源故障");
    }

    [TestMethod]
    public async Task ScanAsync_TokenAuditIsCachedAcrossScans()
    {
        using var world = new RadarWorld();

        await world.Scanner.ScanAsync(DefaultSettings);
        await world.Scanner.ScanAsync(DefaultSettings);

        Assert.AreEqual(1, world.RequestCount("api.gopluslabs.io"), "同一代币的审计结果缓存，不能每 5 分钟请求一次");
    }

    [TestMethod]
    public async Task ScanAsync_FavoritesJoinDefaultSymbolsWithoutDuplicates()
    {
        using var world = new RadarWorld(favoriteCodes: ["BTCUSDT", "TRUMPUSDT"]);

        var snapshot = await world.Scanner.ScanAsync(DefaultSettings);

        Assert.AreEqual("BTC", snapshot.Symbols[0]);
        Assert.AreEqual("TRUMP", snapshot.Symbols[1]);
        Assert.HasCount(11, snapshot.Symbols);
    }

    [TestMethod]
    public async Task ScanAsync_Cancelled_PropagatesInsteadOfBecomingSourceFailure()
    {
        using var world = new RadarWorld();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => world.Scanner.ScanAsync(DefaultSettings, cancellation.Token));
    }
}
