using System.Globalization;
using System.Net;
using System.Text.Json;
using MarketAssistant.Applications.Assets.Models;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.Applications.Favorites;
using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Applications.Settings;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Application;

/// <summary>
/// 资产总览测试夹具：假网络（按请求主机路由，没配置响应的主机一旦被请求立刻报错）+ 临时数据库 +
/// 各数据来源的测试替身，组装出真实的估值器与总览服务。每个夹具互相独立，不碰本机 market.db 与系统钥匙串。
/// </summary>
internal sealed class PortfolioWorld : IDisposable
{
    public const string EvmHolder = "0x1111111111111111111111111111111111111111";
    public const string SolanaHolder = "9WzDXwBbmkg8ZTbNMqUxvQRAyrZzDsGYdLVL9zYtAWWM";
    public const string BitcoinHolder = "bc1qar0srrr7xfkvy5l643lydnw9re59gtzzwf5mdq";
    public const string BinanceHost = "api.binance.com";
    public const string DexScreenerHost = "api.dexscreener.com";
    public const string EthereumRpcHost = "ethereum-rpc.publicnode.com";
    public const string SolanaRpcHost = "api.mainnet-beta.solana.com";
    public const string BitcoinHost = "blockstream.info";
    public const string FxHost = "open.er-api.com";
    public const string HyperliquidHost = "api.hyperliquid.xyz";

    private readonly TemporaryDirectory _directory = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly IHttpClientFactory _factory;
    /// <summary>按交易对累积的行情价：<see cref="StubExchangeAccount"/> 与 <see cref="StubBinanceTickers"/> 都往这里写。</summary>
    private readonly Dictionary<string, decimal> _tickers = new(StringComparer.OrdinalIgnoreCase);

    public PortfolioWorld(TradingMode mode = TradingMode.SpotDemo)
    {
        Setting = new UserSetting { CryptoTradingMode = mode };
        var settings = SettingService;
        settings.SetupGet(service => service.CurrentSetting).Returns(Setting);
        // 总览页与服务的写入路径走 UpdateSetting( Action )：夹具把它落到 Setting 上，读回才与真实服务一致
        settings.Setup(service => service.UpdateSetting(It.IsAny<Action<UserSetting>>()))
            .Callback<Action<UserSetting>>(mutate => mutate(Setting));

        Http = new StubHttpHandler(Route);
        var factory = _factory = Http.CreateFactory(ClientBaseAddress);

        Favorites.Setup(favorites => favorites.GetFavoritesCodesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => FavoriteAssets);
        Exchange = new Mock<IExchangeClient>();
        Exchange.Setup(client => client.ExchangeName).Returns("Binance");
        ExchangeClients = new Dictionary<TradingEnvironment, IExchangeClient>
        {
            [new TradingEnvironment(TradingVenue.Binance, TradingMode.LiveSpot)] = Exchange.Object
        };

        Store = new PortfolioStore(NullLogger<PortfolioStore>.Instance, Path.Combine(_directory.Path, "market.db"));
        var chainTokens = new ChainTokenMarketService(
            new DexScreenerClient(factory, NullLogger<DexScreenerClient>.Instance),
            new GeckoTerminalClient(factory, NullLogger<GeckoTerminalClient>.Instance),
            _cache);
        Valuer = new PortfolioValuer(
            new BinanceMarketDataService(factory, NullLogger<BinanceMarketDataService>.Instance, _cache),
            chainTokens,
            NullLogger<PortfolioValuer>.Instance);
        var reader = new WatchAddressBalanceReader(
            new EvmRpcClient(factory, NullLogger<EvmRpcClient>.Instance),
            new SolanaRpcClient(factory, NullLogger<SolanaRpcClient>.Instance),
            new BitcoinAddressClient(factory, NullLogger<BitcoinAddressClient>.Instance));
        Service = new PortfolioService(
            Store,
            reader,
            Valuer,
            new FxRateService(factory, _cache),
            ExchangeClients,
            CreateFactories(),
            settings.Object,
            Favorites.Object,
            NullLogger<PortfolioService>.Instance);
    }

    /// <summary>
    /// 各场所的工厂替身：凭证判定委托给 <see cref="Credentials"/>，与生产里「只有工厂知道凭证存放在哪里」一致，
    /// 所以币安 / OKX / Hyperliquid 共用同一套测试开关，而总览服务不需要认识具体场所。
    /// 延迟枚举：用例会在构造之后往 <see cref="ExchangeClients"/> 里补别的场所的客户端。
    /// </summary>
    private IEnumerable<IExchangeClientFactory> CreateFactories()
    {
        foreach (var venue in ExchangeClients.Keys.Select(environment => environment.Venue).Distinct().ToList())
        {
            var factory = new Mock<IExchangeClientFactory>();
            factory.SetupGet(candidate => candidate.Venue).Returns(venue);
            factory.Setup(candidate => candidate.IsConfigured(It.IsAny<TradingMode>()))
                .Returns<TradingMode>(mode => Credentials.Object.IsConfigured(venue, mode));
            yield return factory.Object;
        }
    }

    /// <summary>按主机名（小写）登记的响应函数；估值与读取过程中请求了未登记的主机会直接抛错，暴露意料之外的网络访问。</summary>
    public Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> Hosts { get; } = [];

    public StubHttpHandler Http { get; }

    public UserSetting Setting { get; }

    public Mock<IUserSettingService> SettingService { get; } = new();

    public Mock<IExchangeClient> Exchange { get; }

    /// <summary>Hyperliquid 实盘账户的客户端替身；由 <see cref="StubHyperliquidAccount"/> 登记进 <see cref="ExchangeClients"/>。</summary>
    public Mock<IExchangeClient> Hyperliquid { get; } = new();

    /// <summary>「环境 → 客户端」字典：总览会遍历其中已配置实盘凭证的每个账户。</summary>
    public Dictionary<TradingEnvironment, IExchangeClient> ExchangeClients { get; }

    public Mock<ITradingCredentialStore> Credentials { get; } = new();

    public Mock<IFavoriteService> Favorites { get; } = new();

    public List<FavoriteAsset> FavoriteAssets { get; } = [];

    public PortfolioStore Store { get; }

    public PortfolioValuer Valuer { get; }

    public PortfolioService Service { get; }

    /// <summary>实盘凭证已配置：总览会遍历到该账户并读取余额。</summary>
    public void ConfigureLiveCredentials()
    {
        Credentials.Setup(store => store.IsConfigured(TradingVenue.Binance, TradingMode.LiveSpot)).Returns(true);
        Credentials.Setup(store => store.GetCredentials(TradingVenue.Binance, TradingMode.LiveSpot)).Returns(("test-api-key", "test-secret-key"));
    }

    public void StubFx(decimal usdToCny) =>
        Hosts[FxHost] = _ => StubHttpHandler.Json(JsonSerializer.Serialize(new { result = "success", rates = new { CNY = usdToCny } }));

    /// <summary>DexScreener 交易对列表（<c>token-pairs/v1/{chain}/{address}</c>）：按代币给出交易对 JSON，没登记的代币没有池。</summary>
    public void StubDexPools(params (string Chain, string Address, string PairJson)[] pools) =>
        Hosts[DexScreenerHost] = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var matches = pools.Where(pool => path.Equals($"/token-pairs/v1/{pool.Chain}/{pool.Address}", StringComparison.Ordinal));
            return StubHttpHandler.Json("[" + string.Join(',', matches.Select(pool => pool.PairJson)) + "]");
        };

    /// <summary>
    /// 实盘交易所账户的余额：每项给出可用、冻结与账户自带的美元估值（没有 USDT 交易对的资产填 0）。
    /// 估值环节统一按币安 <c>{币}USDT</c> 取价，所以这里把「估值 ÷ 数量」折算成行情登记进去——
    /// 账户自报的估值仍然决定价格，与改造前一致；USDT 由估值层按 1 美元直接处理。
    /// </summary>
    public void StubExchangeAccount(params (string Asset, decimal Free, decimal Locked, decimal ValueUsdt)[] assets)
    {
        ConfigureLiveCredentials();
        Exchange.Setup(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeAccountInfo
            {
                CanTrade = true,
                Balances = [.. assets.Select(asset => new ExchangeBalance { Asset = asset.Asset, Free = asset.Free, Locked = asset.Locked })]
            });

        foreach (var asset in assets)
        {
            var quantity = asset.Free + asset.Locked;
            if (quantity > 0 && asset.ValueUsdt > 0)
                _tickers[asset.Asset.ToUpperInvariant() + "USDT"] = asset.ValueUsdt / quantity;
        }

        Hosts[BinanceHost] = RouteBinance;
    }

    /// <summary>币安现货全市场行情：只回答最新价；与 <see cref="StubExchangeAccount"/> 派生的价格合并。</summary>
    public void StubBinanceTickers(params (string Symbol, decimal Price)[] tickers)
    {
        foreach (var ticker in tickers)
            _tickers[ticker.Symbol.ToUpperInvariant()] = ticker.Price;

        Hosts[BinanceHost] = RouteBinance;
    }

    /// <summary>
    /// Hyperliquid 实盘账户（Agent 钱包凭证已配置）：账户只有一条 USDT 余额，
    /// 与真实适配器的口径一致——永续以 USDC 结算，适配器按 1:1 标注为 USDT。
    /// 凭证判定仍走工厂，所以这里只需要让 <see cref="Credentials"/> 认可该环境。
    /// </summary>
    public void StubHyperliquidAccount(decimal free, decimal locked = 0m)
    {
        Hyperliquid.Setup(client => client.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeAccountInfo
            {
                CanTrade = true,
                Balances = [new ExchangeBalance { Asset = "USDT", Free = free, Locked = locked }]
            });

        ExchangeClients[new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.LiveFutures)] = Hyperliquid.Object;
        Credentials.Setup(store => store.IsConfigured(TradingVenue.Hyperliquid, TradingMode.LiveFutures)).Returns(true);
    }

    public int RequestsTo(string host) =>
        Http.RequestUrls.Count(url => new Uri(url).Host.Equals(host, StringComparison.OrdinalIgnoreCase));

    private HttpResponseMessage Route(HttpRequestMessage request) =>
        Hosts.TryGetValue(request.RequestUri!.Host, out var handler)
            ? handler(request)
            : throw new InvalidOperationException($"测试没有为主机 {request.RequestUri.Host} 配置响应，却发出了请求：{request.RequestUri}");

    private HttpResponseMessage RouteBinance(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        "/api/v3/time" => StubHttpHandler.Json(JsonSerializer.Serialize(new { serverTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() })),
        _ => StubHttpHandler.Json(JsonSerializer.Serialize(
            _tickers.Select(ticker => new { symbol = ticker.Key, lastPrice = ticker.Value.ToString(CultureInfo.InvariantCulture) })))
    };

    private static Uri ClientBaseAddress(string clientName) => clientName switch
    {
        "Binance" or "BinanceMarketData" => new Uri($"https://{BinanceHost}/"),
        "SolanaRpc" => new Uri($"https://{SolanaRpcHost}/"),
        "Blockstream" => new Uri($"https://{BitcoinHost}/api/"),
        "ExchangeRate" => new Uri($"https://{FxHost}/"),
        "Hyperliquid" => new Uri($"https://{HyperliquidHost}/"),
        _ => new Uri($"https://{DexScreenerHost}/")
    };

    public void Dispose()
    {
        _directory.Dispose();
        _cache.Dispose();
    }

    /// <summary>构造一个网络失败的响应（502），验证来源隔离。</summary>
    public static HttpResponseMessage BadGateway() => StubHttpHandler.Json("{}", HttpStatusCode.BadGateway);
}
