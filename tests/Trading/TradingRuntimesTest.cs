using System.Collections.Concurrent;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Settings;
using MarketAssistant.DataProviders;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 真实装配的 <see cref="TradingRuntimes"/>：多个环境同时存在、并行运行时互不串数据。
/// 其余测试都是单环境加 Mock 依赖，防不住「某个对象被两个环境共用」这类接线错误
/// （健康度、账本、风控配置、确认请求的环境归属），这里用真实仓储与真实风控把整条链拼起来验证。
/// 场所工厂与交易所客户端是假的：新增场所只需注册它的工厂，运行时代码不用改。
/// </summary>
[TestClass]
public sealed class TradingRuntimesTest
{
    private const string Symbol = "BTCUSDT";
    private const string OtherSymbol = "ETHUSDT";

    private static readonly TradingEnvironment BinanceLive = new(TradingVenue.Binance, TradingMode.LiveSpot);
    private static readonly TradingEnvironment BinanceDemo = new(TradingVenue.Binance, TradingMode.SpotDemo);
    private static readonly TradingEnvironment OkxLive = new(TradingVenue.Okx, TradingMode.LiveFutures);
    private static readonly TradingEnvironment OkxDemo = new(TradingVenue.Okx, TradingMode.FuturesTestnet);

    private Rig? _rig;

    [TestCleanup]
    public void Cleanup() => _rig?.Dispose();

    private Rig CreateRig(TradingHaltState? haltState = null) =>
        _rig = new Rig(haltState ?? TradingRuntimeTestKit.CreateHaltState());

    /// <summary>放开单笔金额与次数限制的风控配置：测试只关心订单落在哪个环境，不关心阈值。</summary>
    private static Task SaveOpenRiskConfigAsync(
        TradingVenueRuntime runtime, bool requireConfirmation = false, int apiFailureThreshold = 5) =>
        runtime.DataService.SaveRiskConfigAsync(new RiskConfig
        {
            MaxSingleOrderPercent = 50,
            MaxDailyTrades = 100,
            MinOrderAmount = 0,
            MaxSlippagePercent = 0,
            RequireConfirmation = requireConfirmation,
            ConfirmationThreshold = 1m,
            ApiFailureThreshold = apiFailureThreshold
        });

    private static Task<TradeResult> BuyAsync(TradingVenueRuntime runtime, string symbol) =>
        runtime.Executor.ExecuteOrderAsync(symbol, OrderSide.Buy, OrderType.Market, 0.5m, 100m);

    private static void VerifyOrdersPlaced(Mock<IExchangeClient> client, string symbol, Times times) =>
        client.Verify(c => c.PlaceOrderAsync(
            symbol, It.IsAny<OrderSide>(), It.IsAny<OrderType>(), It.IsAny<decimal>(),
            It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(),
            It.IsAny<decimal?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), times);

    [TestMethod]
    [TestCategory("Unit")]
    public void GetRuntime_ShouldShareOneRuntimePerEnvironmentAndNothingAcrossEnvironments()
    {
        var rig = CreateRig();

        var live = rig.Runtimes.GetRuntime(BinanceLive);
        var demo = rig.Runtimes.GetRuntime(BinanceDemo);

        Assert.AreSame(live, rig.Runtimes.GetRuntime(BinanceLive), "同一环境反复取必须是同一个运行时（监控器、定时器只能有一份）");
        Assert.AreNotSame(live, demo);
        Assert.AreEqual(BinanceLive, live.Environment);
        Assert.AreEqual(BinanceLive, live.DataService.Environment);
        Assert.AreEqual(BinanceDemo, demo.DataService.Environment);

        // 风控、执行器、监控器任何一个被两个环境共用，都意味着一个环境的状态会左右另一个
        Assert.AreNotSame(live.RiskManager, demo.RiskManager);
        Assert.AreNotSame(live.Executor, demo.Executor);
        Assert.AreNotSame(live.Monitor, demo.Monitor);
        Assert.AreNotSame(live.ExchangeClient, demo.ExchangeClient);

        // 价格源按环境各取各的：实盘与模拟盘的行情不能混在一条推送上
        rig.BinanceFactory.Verify(f => f.CreatePriceFeed(TradingMode.LiveSpot), Times.Once);
        rig.BinanceFactory.Verify(f => f.CreatePriceFeed(TradingMode.SpotDemo), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Environments_ShouldComeFromTheRegisteredFactoriesAndTheirCredentialChecks()
    {
        var rig = CreateRig();

        CollectionAssert.AreEqual(
            new[] { BinanceLive, BinanceDemo, OkxLive, OkxDemo }, rig.Runtimes.SupportedEnvironments.ToArray());
        CollectionAssert.AreEqual(
            new[] { BinanceLive, BinanceDemo, OkxDemo }, rig.Runtimes.ConfiguredEnvironments.ToArray(),
            "只有工厂确认已配置凭证的环境才算已配置：OKX 实盘没有密钥，不得出现在可运行环境里");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void GetConfiguredRuntimes_ShouldNotBuildRuntimesForEnvironmentsWithoutCredentials()
    {
        var rig = CreateRig();

        var runtimes = rig.Runtimes.GetConfiguredRuntimes();

        CollectionAssert.AreEqual(
            new[] { BinanceLive, BinanceDemo, OkxDemo }, runtimes.Select(runtime => runtime.Environment).ToArray());
        // 没有凭证的环境不建运行时：否则会为它连行情、起定时器
        rig.OkxFactory.Verify(f => f.CreatePriceFeed(TradingMode.LiveFutures), Times.Never);
        rig.OkxFactory.Verify(f => f.CreatePriceFeed(TradingMode.FuturesTestnet), Times.Once);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void GetRuntime_ForAnEnvironmentOutsideTheSupportMatrix_ShouldThrow()
    {
        var rig = CreateRig();

        Assert.ThrowsExactly<KeyNotFoundException>(
            () => rig.Runtimes.GetRuntime(new TradingEnvironment(TradingVenue.Okx, TradingMode.LiveSpot)));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task StrategiesAndRiskConfigs_ShouldBePartitionedPerEnvironment()
    {
        var rig = CreateRig();
        var live = rig.Runtimes.GetRuntime(BinanceLive);
        var demo = rig.Runtimes.GetRuntime(BinanceDemo);

        await live.DataService.SaveStrategyAsync(new TradingStrategy
        {
            Id = "live-1",
            Symbol = Symbol,
            Type = StrategyType.StopLoss,
            Status = StrategyStatus.Active,
            Quantity = 1m
        });
        await demo.DataService.SaveStrategyAsync(new TradingStrategy
        {
            Id = "demo-1",
            Symbol = OtherSymbol,
            Type = StrategyType.StopLoss,
            Status = StrategyStatus.Active,
            Quantity = 1m
        });
        await live.DataService.SaveRiskConfigAsync(new RiskConfig { MaxDailyTrades = 7 });
        await demo.DataService.SaveRiskConfigAsync(new RiskConfig { MaxDailyTrades = 9 });

        var liveStrategy = (await live.DataService.GetAllStrategiesAsync()).Single();
        var demoStrategy = (await demo.DataService.GetAllStrategiesAsync()).Single();
        Assert.AreEqual("live-1", liveStrategy.Id);
        Assert.AreEqual(BinanceLive, liveStrategy.Environment);
        Assert.AreEqual("demo-1", demoStrategy.Id);
        Assert.AreEqual(BinanceDemo, demoStrategy.Environment);
        Assert.AreEqual(7, (await live.DataService.LoadRiskConfigAsync()).MaxDailyTrades);
        Assert.AreEqual(9, (await demo.DataService.LoadRiskConfigAsync()).MaxDailyTrades);
        Assert.IsEmpty(await rig.Runtimes.GetRuntime(OkxDemo).DataService.GetAllStrategiesAsync(),
            "第三个环境没有保存过任何策略，不能读到别的环境的数据");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Orders_ExecutedInTwoEnvironmentsAtTheSameTime_ShouldReachOnlyTheirOwnExchangeAndLedger()
    {
        var rig = CreateRig();
        var live = rig.Runtimes.GetRuntime(BinanceLive);
        var demo = rig.Runtimes.GetRuntime(BinanceDemo);
        await SaveOpenRiskConfigAsync(live);
        await SaveOpenRiskConfigAsync(demo);

        var results = await Task.WhenAll(BuyAsync(live, Symbol), BuyAsync(demo, OtherSymbol));

        Assert.IsTrue(results[0].Success, results[0].ErrorMessage);
        Assert.IsTrue(results[1].Success, results[1].ErrorMessage);
        VerifyOrdersPlaced(rig.Clients[BinanceLive], Symbol, Times.Once());
        VerifyOrdersPlaced(rig.Clients[BinanceLive], OtherSymbol, Times.Never());
        VerifyOrdersPlaced(rig.Clients[BinanceDemo], OtherSymbol, Times.Once());
        VerifyOrdersPlaced(rig.Clients[BinanceDemo], Symbol, Times.Never());

        // 账本也只记自己环境的订单：实盘账本里出现模拟盘的成交，比下错单更难发现
        Assert.AreEqual(Symbol, (await live.DataService.GetTradeRecordsAsync()).Single().Symbol);
        Assert.AreEqual(OtherSymbol, (await demo.DataService.GetTradeRecordsAsync()).Single().Symbol);
        Assert.AreEqual(Symbol, (await live.DataService.GetOpenPositionsAsync()).Single().Symbol);
        Assert.AreEqual(OtherSymbol, (await demo.DataService.GetOpenPositionsAsync()).Single().Symbol);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ConfirmationRequests_ShouldCarryTheEnvironmentOfTheirOwnOrder()
    {
        var rig = CreateRig();
        var live = rig.Runtimes.GetRuntime(BinanceLive);
        var demo = rig.Runtimes.GetRuntime(BinanceDemo);
        await SaveOpenRiskConfigAsync(live, requireConfirmation: true);
        await SaveOpenRiskConfigAsync(demo, requireConfirmation: true);
        var requests = new ConcurrentBag<TradeConfirmationRequest>();
        rig.Runtimes.ConfirmationRequested += request =>
        {
            requests.Add(request);
            return Task.FromResult(true);
        };

        var results = await Task.WhenAll(BuyAsync(live, Symbol), BuyAsync(demo, OtherSymbol));

        Assert.IsTrue(results[0].Success, results[0].ErrorMessage);
        Assert.IsTrue(results[1].Success, results[1].ErrorMessage);
        Assert.HasCount(2, requests);
        // 批准框要展示这笔订单将动用真实还是虚拟资金：环境必须跟着订单走，而不是取用户选中的默认环境
        Assert.AreEqual(Symbol, requests.Single(request => request.Environment == BinanceLive).Symbol);
        Assert.AreEqual(OtherSymbol, requests.Single(request => request.Environment == BinanceDemo).Symbol);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ConfirmationRequests_WithoutAnySubscriber_ShouldRejectInsteadOfBypassingApproval()
    {
        var rig = CreateRig();
        var live = rig.Runtimes.GetRuntime(BinanceLive);
        await SaveOpenRiskConfigAsync(live, requireConfirmation: true);

        var result = await BuyAsync(live, Symbol);

        Assert.IsFalse(result.Success);
        Assert.AreEqual(TradeFailureCategory.Rejected, result.FailureCategory);
        StringAssert.StartsWith(result.ErrorMessage ?? string.Empty, "用户拒绝交易");
        VerifyOrdersPlaced(rig.Clients[BinanceLive], Symbol, Times.Never());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AlertGate_ScopedToOneEnvironment_ShouldOnlyForceConfirmationInThatEnvironment()
    {
        var rig = CreateRig();
        var live = rig.Runtimes.GetRuntime(BinanceLive);
        var demo = rig.Runtimes.GetRuntime(BinanceDemo);
        await SaveOpenRiskConfigAsync(live);
        await SaveOpenRiskConfigAsync(demo);
        var requests = new ConcurrentBag<TradeConfirmationRequest>();
        rig.Runtimes.ConfirmationRequested += request =>
        {
            requests.Add(request);
            return Task.FromResult(true);
        };
        // 实盘环境的确认级告警（如强平预警）只拦实盘的开仓，模拟盘同一标的不受影响
        rig.Gate.Activate(MarketType.Crypto, Symbol, live.DataService.EnvironmentKey);

        var results = await Task.WhenAll(BuyAsync(live, Symbol), BuyAsync(demo, Symbol));

        Assert.IsTrue(results[0].Success, results[0].ErrorMessage);
        Assert.IsTrue(results[1].Success, results[1].ErrorMessage);
        Assert.AreEqual(BinanceLive, requests.Single().Environment);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ApiFailuresInOneEnvironment_ShouldTripOnlyThatEnvironmentsRiskGate()
    {
        var rig = CreateRig();
        var live = rig.Runtimes.GetRuntime(BinanceLive);
        var demo = rig.Runtimes.GetRuntime(BinanceDemo);
        await SaveOpenRiskConfigAsync(live, apiFailureThreshold: 3);
        await SaveOpenRiskConfigAsync(demo, apiFailureThreshold: 3);
        rig.Clients[BinanceLive]
            .Setup(c => c.GetOpenOrdersAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network down"));
        for (var attempt = 0; attempt < 3; attempt++)
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => live.ExchangeClient.GetOpenOrdersAsync());

        var liveResult = await BuyAsync(live, Symbol);
        var demoResult = await BuyAsync(demo, Symbol);

        Assert.IsFalse(liveResult.Success, "实盘 API 连续失败，账户与持仓数据不可信，开仓必须被熔断");
        StringAssert.Contains(liveResult.ErrorMessage ?? string.Empty, "连续失败");
        Assert.IsTrue(demoResult.Success, "另一个环境的健康度独立：不得被实盘的网络故障误熔断。" + demoResult.ErrorMessage);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GlobalHalt_ShouldRejectOrdersInEveryEnvironment()
    {
        var rig = CreateRig(TradingRuntimeTestKit.CreateHaltState(halted: true, reason: "极端行情"));
        var live = rig.Runtimes.GetRuntime(BinanceLive);
        var demo = rig.Runtimes.GetRuntime(BinanceDemo);
        await SaveOpenRiskConfigAsync(live);
        await SaveOpenRiskConfigAsync(demo);

        var results = await Task.WhenAll(BuyAsync(live, Symbol), BuyAsync(demo, Symbol));

        foreach (var result in results)
        {
            Assert.IsFalse(result.Success);
            StringAssert.Contains(result.ErrorMessage ?? string.Empty, "紧急停止");
        }

        VerifyOrdersPlaced(rig.Clients[BinanceLive], Symbol, Times.Never());
        VerifyOrdersPlaced(rig.Clients[BinanceDemo], Symbol, Times.Never());
    }

    /// <summary>两个假场所（Binance 现货、OKX 合约）、四个环境的真实运行时装配，数据库在临时目录。</summary>
    private sealed class Rig : IDisposable
    {
        private readonly TemporaryDirectory _directory = new();
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());

        public Rig(TradingHaltState haltState)
        {
            BinanceFactory = CreateFactory(
                TradingVenue.Binance, [TradingMode.LiveSpot, TradingMode.SpotDemo], _ => true);
            OkxFactory = CreateFactory(
                TradingVenue.Okx, [TradingMode.LiveFutures, TradingMode.FuturesTestnet],
                mode => mode == TradingMode.FuturesTestnet);

            var orderId = 1000;
            foreach (var environment in new[] { BinanceLive, BinanceDemo, OkxLive, OkxDemo })
                Clients[environment] = CreateClient(environment, orderId += 1000);

            var http = new StubHttpHandler(_ => StubHttpHandler.Json("{}"));
            var settings = new Mock<IUserSettingService>();
            settings.SetupGet(service => service.CurrentSetting).Returns(new UserSetting());
            var alertCenter = Mock.Of<IAlertCenterService>();

            Runtimes = new TradingRuntimes(
                [BinanceFactory.Object, OkxFactory.Object],
                Clients.ToDictionary(pair => pair.Key, pair => pair.Value.Object),
                new TradingSchemaInitializer(NullLogger.Instance, Path.Combine(_directory.Path, "trading.db")),
                haltState,
                _cache,
                new BinanceMarketDataService(
                    http.CreateFactory(_ => new Uri("https://fapi.binance.com")),
                    NullLogger<BinanceMarketDataService>.Instance,
                    _cache),
                [],
                Mock.Of<ITradingAgentFactory>(),
                new AnalysisReportCache(new MarketContext(settings.Object, Mock.Of<IServiceProvider>())),
                new SignalAlertEvaluator(alertCenter, NullLogger<SignalAlertEvaluator>.Instance),
                alertCenter,
                Gate,
                NullLoggerFactory.Instance);
        }

        public TradingRuntimes Runtimes { get; }

        public Dictionary<TradingEnvironment, Mock<IExchangeClient>> Clients { get; } = [];

        public Mock<IExchangeClientFactory> BinanceFactory { get; }

        public Mock<IExchangeClientFactory> OkxFactory { get; }

        public AlertGate Gate { get; } = new();

        private static Mock<IExchangeClientFactory> CreateFactory(
            TradingVenue venue, TradingMode[] modes, Func<TradingMode, bool> isConfigured)
        {
            var factory = new Mock<IExchangeClientFactory>();
            factory.SetupGet(f => f.Venue).Returns(venue);
            factory.SetupGet(f => f.SupportedModes).Returns(modes);
            factory.Setup(f => f.IsConfigured(It.IsAny<TradingMode>())).Returns(isConfigured);
            factory.Setup(f => f.CreatePriceFeed(It.IsAny<TradingMode>()))
                .Returns((TradingMode mode) =>
                {
                    var feed = new Mock<IVenuePriceFeed>();
                    feed.SetupGet(f => f.Environment).Returns(new TradingEnvironment(venue, mode));
                    return feed.Object;
                });
            return factory;
        }

        private static Mock<IExchangeClient> CreateClient(TradingEnvironment environment, int orderId)
        {
            var client = new Mock<IExchangeClient>();
            client.SetupGet(c => c.ExchangeName).Returns(environment.Venue.ToString());
            client.SetupGet(c => c.IsFutures).Returns(environment.IsFutures);
            client.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new ExchangeAccountInfo
                {
                    CanTrade = true,
                    Balances = [new ExchangeBalance { Asset = "USDT", Free = 10_000m }]
                });
            client.Setup(c => c.GetPositionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            client.Setup(c => c.GetOpenOrdersAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            client.Setup(c => c.PlaceOrderAsync(
                    It.IsAny<string>(), It.IsAny<OrderSide>(), It.IsAny<OrderType>(), It.IsAny<decimal>(),
                    It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                    It.IsAny<decimal?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new ExchangeOrderResult
                {
                    OrderId = orderId.ToString(),
                    Status = "FILLED",
                    RequestedQty = 0.5m,
                    ExecutedQty = 0.5m,
                    Price = 100m
                });
            return client;
        }

        public void Dispose()
        {
            Runtimes.Dispose();
            _cache.Dispose();
            _directory.Dispose();
        }
    }
}
