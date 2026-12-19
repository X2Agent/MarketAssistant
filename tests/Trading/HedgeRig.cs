using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Market;
using MarketAssistant.Applications.Settings;
using MarketAssistant.DataProviders;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Trading;

/// <summary>一笔发到假场所的订单。</summary>
internal sealed record PlacedOrder(
    TradingEnvironment Environment, string Symbol, OrderSide Side, OrderType Type, decimal Quantity, bool ReduceOnly, string? ClientOrderId);

/// <summary>
/// 假场所：一个交易环境对应的假交易所客户端。默认全部成交、按成交更新自己的合约持仓；
/// 测试通过 <see cref="OnPlace"/> 改写某笔订单的结果（拒绝、部分成交、状态未知），不必碰运行时的真实装配。
/// </summary>
internal sealed class FakeVenue
{
    private int _orderId;

    public FakeVenue(TradingEnvironment environment, InstrumentRules rules, int orderIdBase, bool fundingIncome = true)
    {
        Environment = environment;
        Rules = rules;
        _orderId = orderIdBase;

        Client = new Mock<IExchangeClient>();
        Client.SetupGet(c => c.ExchangeName).Returns(environment.Venue.ToString());
        Client.SetupGet(c => c.IsFutures).Returns(environment.IsFutures);
        Client.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ExchangeAccountInfo
            {
                CanTrade = true,
                Balances = [new ExchangeBalance { Asset = "USDT", Free = 10_000m }]
            });
        Client.Setup(c => c.GetPositionsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [.. Positions
                .Where(pair => pair.Value != 0)
                .Select(pair => new ExchangePosition { Symbol = pair.Key, PositionSide = "BOTH", PositionAmt = pair.Value, EntryPrice = FillPrice, MarkPrice = MarkPrice ?? FillPrice, LiquidationPrice = LiquidationPrices.GetValueOrDefault(pair.Key) })]);
        Client.Setup(c => c.GetOpenOrdersAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        // 下单请求抛出非业务拒绝的异常后，执行器会按客户端订单 ID 回查；查不到即「状态未知」
        Client.Setup(c => c.GetOrderByClientOrderIdAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("cannot confirm the order"));
        Client.Setup(c => c.PlaceOrderAsync(
                It.IsAny<string>(), It.IsAny<OrderSide>(), It.IsAny<OrderType>(), It.IsAny<decimal>(),
                It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<decimal?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .Returns((string symbol, OrderSide side, OrderType type, decimal quantity, decimal? price, string? clientOrderId,
                bool reduceOnly, string? positionSide, decimal? stopPrice, int? trailingDelta, CancellationToken ct) =>
                Task.FromResult(Place(new PlacedOrder(Environment, symbol, side, type, quantity, reduceOnly, clientOrderId))));

        Client.As<IInstrumentRules>()
            .Setup(c => c.GetInstrumentRulesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Rules);

        // 只有合约环境有资金费流水，与真实客户端一致（现货客户端没有这项能力）；fundingIncome 为 false 时模拟还没实现这项能力的新场所
        if (environment.IsFutures && fundingIncome)
        {
            Client.As<IFundingIncomeSource>()
                .Setup(c => c.GetFundingIncomeAsync(It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
                .Returns((string symbol, DateTimeOffset since, CancellationToken ct) =>
                {
                    FundingQueryCount++;
                    return FundingFailure is { } failure
                        ? Task.FromException<IReadOnlyList<FundingPayment>>(failure)
                        : Task.FromResult<IReadOnlyList<FundingPayment>>(
                            [.. FundingLedger.Where(payment => payment.SettledAt >= since).OrderBy(payment => payment.SettledAt)]);
                });
        }
    }

    public TradingEnvironment Environment { get; }

    public Mock<IExchangeClient> Client { get; }

    public InstrumentRules Rules { get; set; }

    /// <summary>每笔成交的成交价。</summary>
    public decimal FillPrice { get; set; } = 50_000m;

    /// <summary>每笔成交的手续费（USDT）。</summary>
    public decimal FeePerFill { get; set; } = 0.5m;

    /// <summary>持仓上报的标记价；不设时取成交价。</summary>
    public decimal? MarkPrice { get; set; }

    /// <summary>合约持仓的强平价：交易对 → 强平价；没有就是 0（交易所没返回）。</summary>
    public Dictionary<string, decimal> LiquidationPrices { get; } = [];

    /// <summary>账户的资金费流水（收取为正）。查询按「结算时间不早于 since」返回，与真实接口一样含边界本身。</summary>
    public List<FundingPayment> FundingLedger { get; } = [];

    /// <summary>非空时资金费流水查询失败。</summary>
    public Exception? FundingFailure { get; set; }

    public int FundingQueryCount { get; private set; }

    public List<PlacedOrder> Placed { get; } = [];

    /// <summary>合约持仓：交易对 → 净持仓量（正多负空）。</summary>
    public Dictionary<string, decimal> Positions { get; } = [];

    /// <summary>
    /// 改写订单结果：返回 null 走默认的全部成交；返回自己构造的结果，或直接抛异常模拟交易所拒绝（FriendlyException）与网络故障（HttpRequestException）。
    /// 调用时订单已记入 <see cref="Placed"/>。
    /// </summary>
    public Func<PlacedOrder, ExchangeOrderResult?>? OnPlace { get; set; }

    public IEnumerable<PlacedOrder> Closes => Placed.Where(order => order.ReduceOnly);

    public ExchangeOrderResult Filled(PlacedOrder order, decimal quantity, string status = "FILLED")
    {
        ApplyToPosition(order, quantity);
        return new ExchangeOrderResult
        {
            Symbol = order.Symbol,
            OrderId = (++_orderId).ToString(CultureInfo.InvariantCulture),
            ClientOrderId = order.ClientOrderId ?? string.Empty,
            Status = status,
            Side = order.Side.ToString().ToUpperInvariant(),
            Type = "MARKET",
            RequestedQty = order.Quantity,
            ExecutedQty = quantity,
            Price = FillPrice,
            AveragePrice = FillPrice,
            CumulativeQuoteQty = quantity * FillPrice,
            FillCommission = FeePerFill,
            CommissionAsset = "USDT"
        };
    }

    private ExchangeOrderResult Place(PlacedOrder order)
    {
        Placed.Add(order);
        return OnPlace?.Invoke(order) ?? Filled(order, order.Quantity);
    }

    private void ApplyToPosition(PlacedOrder order, decimal quantity)
    {
        if (!Environment.IsFutures)
            return;

        var signed = order.Side == OrderSide.Buy ? quantity : -quantity;
        Positions[order.Symbol] = Positions.GetValueOrDefault(order.Symbol) + signed;
    }
}

/// <summary>假的永续合约数据来源：资金费率、标记价与持仓量由测试直接设定。</summary>
internal sealed class FakeDerivativesSource(string venue) : IVenueDerivativesSource
{
    /// <summary>一个结算周期（8 小时）的资金费率，小数。</summary>
    public decimal FundingRate { get; set; }

    public decimal MarkPrice { get; set; } = 50_000m;

    public decimal OpenInterestUsd { get; set; } = 100_000_000m;

    /// <summary>为 true 时请求失败，聚合器会把该场所标成 Failed（数据未知）。</summary>
    public bool Fail { get; set; }

    public string Venue => venue;

    public string SourceName => venue;

    public bool SupportsBatchOpenInterest => false;

    public Task<VenueDerivativesQuote?> GetPerpetualAsync(string baseAsset, CancellationToken cancellationToken) =>
        Fail
            ? Task.FromException<VenueDerivativesQuote?>(new HttpRequestException($"{venue} unreachable"))
            : Task.FromResult<VenueDerivativesQuote?>(
                VenueQuoteBuilder.Build(venue, $"{baseAsset}USDT", FundingRate, 8, null, MarkPrice, OpenInterestUsd));

    public Task<IReadOnlyDictionary<string, decimal>> GetOpenInterestByBaseSymbolAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<SettledFunding>> GetSettledFundingAsync(
        string contract, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

/// <summary>
/// 对冲服务测试的整套装配：真实的 <see cref="TradingRuntimes"/>（真实风控、执行器、仓储、SQLite）与真实的 <see cref="HedgeGroupService"/>，
/// 只有交易所客户端、资金费数据来源与现货行情是假的。三个环境：币安合约、OKX 合约、币安现货（都是实盘：对冲的两条腿必须同为实盘或同为测试环境）。
/// 默认世界：OKX 的资金费年化 54.75%、币安 10.95%，所以「空 OKX / 多币安」的跨所价差净年化约 40%；
/// OKX 的持仓量较小，会先开 OKX 腿；币安步长 0.001、OKX 步长 0.01，对齐后数量取 0.01 的整数倍。
/// </summary>
internal sealed class HedgeRig : IDisposable
{
    public static readonly TradingEnvironment BinanceFuturesEnvironment = new(TradingVenue.Binance, TradingMode.LiveFutures);
    public static readonly TradingEnvironment OkxFuturesEnvironment = new(TradingVenue.Okx, TradingMode.LiveFutures);
    public static readonly TradingEnvironment BinanceSpotEnvironment = new(TradingVenue.Binance, TradingMode.LiveSpot);

    private readonly TemporaryDirectory _directory = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public HedgeRig(
        TradingHaltState? haltState = null, bool subscribeConfirmation = true, bool okxConfigured = true, bool okxFundingIncome = true)
    {
        Binance = new FakeVenue(BinanceFuturesEnvironment, new InstrumentRules(0.001m, 0.001m, 5m), 1000);
        Okx = new FakeVenue(OkxFuturesEnvironment, new InstrumentRules(0.01m, 0.01m, 0m), 2000, okxFundingIncome);
        Spot = new FakeVenue(BinanceSpotEnvironment, new InstrumentRules(0.001m, 0.001m, 5m), 3000);

        BinanceSource = new FakeDerivativesSource("Binance") { FundingRate = 0.0001m, OpenInterestUsd = 500_000_000m };
        OkxSource = new FakeDerivativesSource("OKX") { FundingRate = 0.0005m, OpenInterestUsd = 100_000_000m };

        // 单个交易对（symbol=）应答对象；账户估值用的批量接口（symbols=["BTCUSDT",...]）应答数组。任何一个交易对没上市整个请求都按 400 / -1121 拒绝，与币安一致
        var http = new StubHttpHandler(request =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var isBatch = query["symbols"] is not null;
            var symbols = isBatch
                ? System.Text.Json.JsonSerializer.Deserialize<string[]>(query["symbols"]!)!
                : [query["symbol"] ?? "BTCUSDT"];
            if (symbols.Any(UnlistedOnBinanceSpot.Contains))
                return StubHttpHandler.Json("""{"code":-1121,"msg":"Invalid symbol."}""", HttpStatusCode.BadRequest);

            var price = SpotPrice.ToString(CultureInfo.InvariantCulture);
            var tickers = symbols.Select(symbol => $$"""{"symbol":"{{symbol}}","lastPrice":"{{price}}"}""").ToList();
            return StubHttpHandler.Json(isBatch ? $"[{string.Join(',', tickers)}]" : tickers[0]);
        });
        var marketData = new BinanceMarketDataService(
            http.CreateFactory(_ => new Uri("https://data-api.binance.vision")),
            NullLogger<BinanceMarketDataService>.Instance,
            _cache);

        var binanceFactory = CreateFactory(TradingVenue.Binance, [TradingMode.LiveSpot, TradingMode.LiveFutures], _ => true);
        var okxFactory = CreateFactory(TradingVenue.Okx, [TradingMode.LiveFutures], _ => okxConfigured);
        var settings = new Mock<IUserSettingService>();
        settings.SetupGet(service => service.CurrentSetting).Returns(new UserSetting());
        var alertCenter = new Mock<IAlertCenterService>();
        alertCenter.Setup(service => service.RaiseAlertAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AlertEvent, CancellationToken>((alert, _) => Alerts.Enqueue(alert))
            .Returns(Task.CompletedTask);
        alertCenter.Setup(service => service.RaiseAlertClearedAsync(
                It.IsAny<AlertSource>(), It.IsAny<MarketType>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<AlertSource, MarketType, string, string, string, CancellationToken>(
                (_, _, _, title, scope, _) => Cleared.Enqueue((title, scope)))
            .Returns(Task.CompletedTask);

        DatabasePath = Path.Combine(_directory.Path, "trading.db");
        var schema = new TradingSchemaInitializer(NullLogger.Instance, DatabasePath);
        var halt = haltState ?? TradingRuntimeTestKit.CreateHaltState();
        var clients = new Dictionary<TradingEnvironment, IExchangeClient>
        {
            [BinanceFuturesEnvironment] = Binance.Client.Object,
            [OkxFuturesEnvironment] = Okx.Client.Object,
            [BinanceSpotEnvironment] = Spot.Client.Object
        };
        Runtimes = new TradingRuntimes(
            [binanceFactory.Object, okxFactory.Object],
            clients,
            schema,
            halt,
            _cache,
            marketData,
            [],
            Mock.Of<ITradingAgentFactory>(),
            new AnalysisReportCache(new MarketContext(settings.Object, Mock.Of<IServiceProvider>())),
            new SignalAlertEvaluator(alertCenter.Object, NullLogger<SignalAlertEvaluator>.Instance),
            alertCenter.Object,
            Gate,
            NullLoggerFactory.Instance);

        Derivatives = new CryptoDerivativesAggregator(
            [BinanceSource, OkxSource], _cache, NullLogger<CryptoDerivativesAggregator>.Instance);
        Service = new HedgeGroupService(
            schema,
            Runtimes,
            halt,
            Derivatives,
            marketData,
            settings.Object,
            alertCenter.Object,
            Gate,
            NullLoggerFactory.Instance,
            closeRetryDelay: TimeSpan.Zero);

        if (subscribeConfirmation)
        {
            Service.ConfirmationRequested += request =>
            {
                Confirmations.Add(request);
                return Task.FromResult(Approve);
            };
        }

        // 放开单笔金额与次数限制，测试只关心对冲链路本身；对冲上限与杠杆沿用默认值（30% / 10x）
        foreach (var environment in clients.Keys.Where(environment => environment != OkxFuturesEnvironment || okxConfigured))
        {
            Runtimes.GetRuntime(environment).DataService.SaveRiskConfigAsync(new RiskConfig
            {
                MaxSingleOrderPercent = 50,
                MaxDailyTrades = 100,
                MinOrderAmount = 0,
                MaxSlippagePercent = 0,
                RequireConfirmation = false
            }).GetAwaiter().GetResult();
        }
    }

    public FakeVenue Binance { get; }

    public FakeVenue Okx { get; }

    public FakeVenue Spot { get; }

    public FakeDerivativesSource BinanceSource { get; }

    public FakeDerivativesSource OkxSource { get; }

    public TradingRuntimes Runtimes { get; }

    public HedgeGroupService Service { get; }

    public CryptoDerivativesAggregator Derivatives { get; }

    public AlertGate Gate { get; } = new();

    public string DatabasePath { get; }

    /// <summary>币安现货价（期现重估与平仓参考价都取它）。</summary>
    public decimal SpotPrice { get; set; } = 50_000m;

    /// <summary>币安现货没有上市的交易对（如只在 OKX、Hyperliquid 上市的币）：查行情时按 400 / -1121 应答。</summary>
    public HashSet<string> UnlistedOnBinanceSpot { get; } = [];

    /// <summary>用户在确认框里的选择。</summary>
    public bool Approve { get; set; } = true;

    /// <summary>告警中心收到的全部告警（运行时的后台评估器也可能上报，断言对冲告警请用 <see cref="HedgeAlerts"/>）。</summary>
    public ConcurrentQueue<AlertEvent> Alerts { get; } = [];

    /// <summary>对冲服务上报的告警（标题以「对冲」开头）。</summary>
    public IReadOnlyList<AlertEvent> HedgeAlerts => [.. Alerts.Where(alert => alert.Title.StartsWith("对冲", StringComparison.Ordinal))];

    /// <summary>告警中心收到的「条件已解除」声明：（标题, 作用域）。</summary>
    public ConcurrentQueue<(string Title, string Scope)> Cleared { get; } = [];

    public List<HedgeConfirmationRequest> Confirmations { get; } = [];

    /// <summary>跨所资金费价差：空 OKX、多币安合约。</summary>
    public HedgePlan FundingSpreadPlan(decimal notionalUsd = 2_000m, string baseAsset = "BTC") => new(
        HedgeKind.FundingSpread, baseAsset,
        new HedgeLegPlan(BinanceFuturesEnvironment, baseAsset + "USDT"),
        new HedgeLegPlan(OkxFuturesEnvironment, baseAsset + "USDT"),
        notionalUsd, "FundingSpread:" + baseAsset, 38.5m);

    /// <summary>期现套利：多币安现货、空 OKX 永续。</summary>
    public HedgePlan SpotPerpPlan(decimal notionalUsd = 2_000m, string baseAsset = "BTC") => new(
        HedgeKind.SpotPerpCarry, baseAsset,
        new HedgeLegPlan(BinanceSpotEnvironment, baseAsset + "USDT"),
        new HedgeLegPlan(OkxFuturesEnvironment, baseAsset + "USDT"),
        notionalUsd, "SpotPerpCarry:" + baseAsset, 45m);

    /// <summary>
    /// 直接把某个状态的组写进库（模拟崩溃或人工处理后留下的现场），不经过预检与下单。
    /// 第 0 条腿是 OKX 空头、第 1 条是币安多头；持有或已平的腿带 0.04 的成交，待开仓或失败的腿没有成交。
    /// 交易所一侧的持仓由测试自己设定（<see cref="FakeVenue.Positions"/>）。
    /// </summary>
    public async Task<HedgeGroup> InsertGroupAsync(
        HedgeState state, HedgeLegStatus okxLeg, HedgeLegStatus binanceLeg, string? exitReason = null, string baseAsset = "BTC")
    {
        var id = Guid.NewGuid().ToString("N");
        HedgeLeg Leg(int index, TradingEnvironment environment, OrderSide side, HedgeLegStatus status, decimal price)
        {
            var filled = status is HedgeLegStatus.Open or HedgeLegStatus.Closed ? 0.04m : 0m;
            return new HedgeLeg
            {
                GroupId = id,
                Index = index,
                Environment = environment,
                Symbol = baseAsset + "USDT",
                OpenSide = side,
                TargetQuantity = 0.04m,
                FilledQuantity = filled,
                AveragePrice = filled > 0 ? price : 0m,
                ClosePrice = status == HedgeLegStatus.Closed ? price : null,
                Fee = filled > 0 ? 0.5m : 0m,
                Status = status
            };
        }

        var group = new HedgeGroup
        {
            Id = id,
            Kind = HedgeKind.FundingSpread,
            BaseAsset = baseAsset,
            NotionalUsd = 2_000m,
            State = state,
            OpenedAt = DateTimeOffset.UtcNow.AddDays(-1),
            ExitReason = exitReason,
            Legs =
            [
                Leg(0, OkxFuturesEnvironment, OrderSide.Sell, okxLeg, 50_100m),
                Leg(1, BinanceFuturesEnvironment, OrderSide.Buy, binanceLeg, 50_000m)
            ]
        };
        await Service.Repository.InsertAsync(group);
        return group;
    }

    /// <summary>
    /// 打开各环境的逐单人工确认（默认世界为了只测对冲链路把它关了）：阈值取很低，任何订单都会超过。
    /// 执行器没有确认订阅者，所以被要求确认的订单会直接被拒——正好用来证明某条路径不会触发确认。
    /// </summary>
    public async Task RequirePerOrderConfirmationAsync(decimal threshold = 1m)
    {
        foreach (var environment in Runtimes.ConfiguredEnvironments)
        {
            var dataService = Runtimes.GetRuntime(environment).DataService;
            var config = await dataService.LoadRiskConfigAsync();
            config.RequireConfirmation = true;
            config.ConfirmationThreshold = threshold;
            await dataService.SaveRiskConfigAsync(config);
        }
    }

    /// <summary>把对冲组的开仓时间改到过去，用于验证持有天数相关的结算。</summary>
    public async Task BackdateGroupAsync(string groupId, TimeSpan age)
    {
        await using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE hedge_groups SET opened_at = $openedAt WHERE id = $id";
        command.Parameters.AddWithValue("$openedAt", (DateTimeOffset.UtcNow - age).ToString("O"));
        command.Parameters.AddWithValue("$id", groupId);
        await command.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        Runtimes.Dispose();
        _cache.Dispose();

        // 不能用 SqliteConnection.ClearAllPools()：它是进程级的，并行运行的其他测试正在使用的连接会被一并释放（偶发 ObjectDisposedException）；
        // 本夹具的数据库连接池由 TemporaryDirectory.Dispose 按文件清理
        _directory.Dispose();
    }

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
}
