using MarketAssistant.Applications.Assets.Models;
using MarketAssistant.Applications.Cache;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using static MarketAssistant.Infrastructure.Core.CryptoSymbolConverter;

namespace MarketAssistant.Applications.Assets;

/// <summary>
/// 虚拟币资产信息服务实现（基于币安API + CoinGecko市值数据；链上代币键 <c>chain:address</c> 走 DEX 行情）
/// </summary>
public class CryptoAssetInfoService(
    BinanceMarketDataService binanceService,
    CoinGeckoApiService coinGeckoService,
    ChainTokenMarketService chainTokenMarketService,
    ICryptoAliasRegistry aliasRegistry,
    ILogger<CryptoAssetInfoService> logger,
    IMemoryCache memoryCache) : IAssetInfoService
{
    /// <summary>首页热门资产展示条数（2 列 × 5 行）</summary>
    private const int HotAssetCount = 10;

    /// <summary>币安批量 24hr ticker 单次请求的最大交易对数（API 上限 100）</summary>
    private const int BinanceTickerBatchSize = 100;

    private readonly BinanceMarketDataService _binanceService = binanceService;
    private readonly CoinGeckoApiService _coinGeckoService = coinGeckoService;
    private readonly ChainTokenMarketService _chainTokenMarketService = chainTokenMarketService;
    private readonly ICryptoAliasRegistry _aliasRegistry = aliasRegistry;
    private readonly ILogger<CryptoAssetInfoService> _logger = logger;
    private readonly IMemoryCache _memoryCache = memoryCache;

    /// <summary>币安交易对在前，其后追加最多 8 条主流链上的链上代币（名称形如 <c>PEPE · Ethereum</c>，代码为 <c>chain:address</c>）。</summary>
    public async Task<List<(string Name, string Code)>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return [];
        }

        // 合约地址的大小写（Solana base58）有意义，链上搜索必须用原始输入；交易所按基础币种大写匹配
        keyword = keyword.Trim();
        var upperKeyword = keyword.ToUpperInvariant();

        var symbols = await GetSymbolsAsync(cancellationToken);

        var results = symbols
            .Where(s => s.BaseAsset.Contains(upperKeyword))
            .Select(s => (Name: s.BaseAsset, Code: s.Symbol))
            .Take(20)
            .ToList();

        results.AddRange(await SearchChainTokensAsync(keyword, cancellationToken));

        _logger.LogInformation("虚拟币搜索: {Keyword}, 返回 {Count} 条结果", upperKeyword, results.Count);
        return results;
    }

    public async Task<AssetInfo> GetAssetInfoAsync(string code, string market = "", CancellationToken cancellationToken = default)
    {
        if (CryptoAssetRef.IsChainToken(code))
        {
            var asset = CryptoAssetRef.Parse(code);
            var quotes = await _chainTokenMarketService.GetQuotesAsync([asset.Key], cancellationToken);
            return quotes.TryGetValue(asset.Key, out var quote)
                ? ToAssetInfo(quote)
                : throw new FriendlyException("未找到该链上代币的可用交易对，可能代币不存在或流动性已撤出");
        }

        string symbol = ToBinanceFormat(code);

        var ticker = await _binanceService.Get24hrTickerAsync(symbol, cancellationToken);

        if (ticker == null)
        {
            throw new FriendlyException("获取币安行情数据失败");
        }

        var assetInfo = new AssetInfo
        {
            Code = symbol,
            Name = ExtractBaseCurrency(ticker.Symbol),
            MarketType = MarketType.Crypto,
            Market = "Binance",
            CurrentPrice = PriceFormatter.Format(ticker.LastPrice, MarketType.Crypto),
            ChangePercentage = FormatPercentage(ticker.PriceChangePercent),
            Volume24h = FormatVolume(ticker.Volume),
            MarketCap = await FetchMarketCapAsync(ExtractBaseCurrency(ticker.Symbol), cancellationToken)
        };

        _logger.LogInformation("成功获取虚拟币详情: {Symbol}", symbol);
        return assetInfo;
    }

    /// <summary>
    /// 批量获取收藏资产行情：交易所标的仅用一次（按 100 个一组）币安批量 24hr ticker 请求，
    /// 链上代币另走 DEX 批量行情（失败时只让这些项走兜底展示）。
    /// 市值字段留空——收藏列表不展示市值，逐个调用 CoinGecko 会触发限流并拖慢首屏；
    /// 详情页 <see cref="GetAssetInfoAsync"/> 仍按需获取市值。
    /// </summary>
    public async Task<List<AssetInfo?>> GetAssetInfosAsync(
        IReadOnlyList<FavoriteAsset> favorites, CancellationToken cancellationToken = default)
    {
        if (favorites.Count == 0)
        {
            return [];
        }

        var chainQuotes = await GetChainTokenQuotesAsync(favorites, cancellationToken);

        var symbols = favorites
            .Where(favorite => !CryptoAssetRef.IsChainToken(favorite.Code))
            .Select(favorite => ToBinanceFormat(favorite.Code))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var tickers = new Dictionary<string, Binance24hrTicker>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in symbols.Chunk(BinanceTickerBatchSize))
        {
            try
            {
                foreach (var ticker in await _binanceService.Get24hrTickersAsync([.. chunk], cancellationToken))
                {
                    tickers[ticker.Symbol] = ticker;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 批量接口逐项隔离：单分片失败不拖垮整批，缺失项走下方兜底展示
                _logger.LogWarning(ex, "批量行情分片请求失败，跳过 {Count} 个符号", chunk.Length);
            }
        }

        return [.. favorites.Select(favorite =>
        {
            if (CryptoAssetRef.IsChainToken(favorite.Code))
            {
                return (AssetInfo?)(chainQuotes.TryGetValue(CryptoAssetRef.Parse(favorite.Code).Key, out var chainQuote)
                    ? ToAssetInfo(chainQuote)
                    : CreateFallbackAssetInfo(favorite));
            }

            var symbol = ToBinanceFormat(favorite.Code);
            if (!tickers.TryGetValue(symbol, out var ticker))
            {
                _logger.LogWarning("批量行情未返回 {Symbol}，使用兜底信息展示", symbol);
                return (AssetInfo?)CreateFallbackAssetInfo(favorite);
            }

            return (AssetInfo?)new AssetInfo
            {
                Code = symbol,
                Name = ExtractBaseCurrency(ticker.Symbol),
                MarketType = MarketType.Crypto,
                Market = "Binance",
                CurrentPrice = PriceFormatter.Format(ticker.LastPrice, MarketType.Crypto),
                // 批量接口使用 type=MINI，不返回 priceChangePercent，需回退按 openPrice/lastPrice 计算
                ChangePercentage = ticker.PriceChangePercent.HasValue
                    ? FormatPercentage(ticker.PriceChangePercent)
                    : FormatOpenClosePercentage(ticker.OpenPrice, ticker.LastPrice),
                Volume24h = FormatVolume(ticker.Volume)
            };
        })];
    }

    public async Task<List<HotAsset>> GetHotAssetsAsync()
    {
        var tickers = await _binanceService.GetAll24hrTickersAsync();

        if (tickers == null || tickers.Count == 0)
        {
            _logger.LogWarning("币安API返回数据为空");
            return [];
        }

        // 稳定币列表（用于过滤稳定币互换交易对）
        var stablecoins = new[] { "USDT", "USDC", "BUSD", "FDUSD", "DAI", "TUSD", "USDP" };

        var hotAssets = tickers
            .Where(t => t.Symbol.EndsWith("USDT", StringComparison.Ordinal) && t.Symbol != "USDT")
            .Where(t =>
            {
                var baseCurrency = ExtractBaseCurrency(t.Symbol);
                var isStablecoin = stablecoins.Contains(baseCurrency);
                var isPriceNearOne = t.LastPrice >= 0.95m && t.LastPrice <= 1.05m;

                return !(isStablecoin && isPriceNearOne);
            })
            .OrderByDescending(t => t.QuoteVolume)
            .Take(HotAssetCount)
            .Select(t => new HotAsset
            {
                Name = ExtractBaseCurrency(t.Symbol),
                Code = t.Symbol,
                Market = "Binance",
                CurrentPrice = PriceFormatter.Format(t.LastPrice, MarketType.Crypto),
                ChangePercentage = FormatOpenClosePercentage(t.OpenPrice, t.LastPrice),
                MarketType = MarketType.Crypto,
                MetricLabel = "交易量",
                MetricValue = FormatVolume(t.QuoteVolume),
                SectorName = "加密货币"
            })
            .ToList();

        _logger.LogInformation("成功获取热门虚拟币: {Count} 个", hotAssets.Count);
        return hotAssets;
    }

    private async Task<string> FetchMarketCapAsync(string baseCurrency, CancellationToken cancellationToken)
    {
        try
        {
            var idMap = await _aliasRegistry.GetCoinGeckoIdMapAsync(cancellationToken);
            var coinId = idMap.TryGetValue(baseCurrency.ToUpperInvariant(), out var id)
                ? id
                : ToCoinGeckoId(baseCurrency);
            var marketData = await _coinGeckoService.GetCoinMarketDataAsync(coinId, cancellationToken: cancellationToken);

            if (marketData is { Count: > 0 } && marketData[0] is System.Text.Json.Nodes.JsonObject data)
            {
                var marketCap = data["market_cap"]?.GetValue<decimal?>();
                if (marketCap.HasValue && marketCap.Value > 0)
                {
                    return FormatVolume(marketCap.Value);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "从CoinGecko获取市值失败: {BaseCurrency}，将显示为N/A", baseCurrency);
        }

        return "N/A";
    }

    #region 辅助方法

    /// <summary>
    /// 行情缺失时的兜底 AssetInfo：以基础币种名称展示，等待实时行情推送补齐；
    /// 链上代币无名称可用，展示「链名 + 缩写地址」。
    /// </summary>
    private static AssetInfo CreateFallbackAssetInfo(FavoriteAsset favorite)
    {
        if (!CryptoAssetRef.IsChainToken(favorite.Code))
        {
            return new AssetInfo
            {
                Code = ToBinanceFormat(favorite.Code),
                Name = ExtractBaseCurrency(favorite.Code),
                MarketType = MarketType.Crypto,
                Market = "Binance"
            };
        }

        var asset = CryptoAssetRef.Parse(favorite.Code);
        var chainName = ChainRegistry.ToDisplayName(asset.Chain!);
        return new AssetInfo
        {
            Code = asset.Key,
            Name = $"{chainName} {asset.DisplayCode}",
            MarketType = MarketType.Crypto,
            Market = chainName
        };
    }

    /// <summary>链上代币搜索是附加数据源：其故障不得拖垮原有的币安搜索，记录警告后只返回交易所结果。</summary>
    private async Task<List<(string Name, string Code)>> SearchChainTokensAsync(string query, CancellationToken cancellationToken)
    {
        try
        {
            var quotes = await _chainTokenMarketService.SearchAsync(query, cancellationToken);
            return [.. quotes.Select(quote => (Name: quote.DisplayName, Code: quote.Asset.Key))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "链上代币搜索失败，仅返回交易所结果: {Query}", query);
            return [];
        }
    }

    /// <summary>批量取收藏里链上代币的行情；与币安分片一致，失败只让这些项走兜底展示，不拖垮交易所部分。</summary>
    private async Task<Dictionary<string, ChainTokenQuote>> GetChainTokenQuotesAsync(
        IReadOnlyList<FavoriteAsset> favorites, CancellationToken cancellationToken)
    {
        var keys = favorites
            .Where(favorite => CryptoAssetRef.IsChainToken(favorite.Code))
            .Select(favorite => CryptoAssetRef.Parse(favorite.Code).Key)
            .Distinct()
            .ToList();
        if (keys.Count == 0)
        {
            return [];
        }

        try
        {
            return await _chainTokenMarketService.GetQuotesAsync(keys, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "链上代币批量行情失败，使用兜底信息展示 {Count} 个代币", keys.Count);
            return [];
        }
    }

    private AssetInfo ToAssetInfo(ChainTokenQuote quote) => new()
    {
        Code = quote.Asset.Key,
        Name = quote.DisplayName,
        MarketType = MarketType.Crypto,
        Market = ChainRegistry.ToDisplayName(quote.Asset.Chain!),
        CurrentPrice = PriceFormatter.Format(quote.PriceUsd, MarketType.Crypto),
        ChangePercentage = FormatPercentage(quote.ChangePercent24h),
        Volume24h = quote.Volume24hUsd is { } volume ? FormatVolume(volume) : null,
        MarketCap = (quote.MarketCap ?? quote.Fdv) is { } marketCap ? FormatVolume(marketCap) : null
    };

    /// <summary>
    /// 获取所有交易对信息（使用 IMemoryCache 缓存，只获取 TRADING 状态）
    /// </summary>
    private async Task<List<BinanceSymbolInfo>> GetSymbolsAsync(CancellationToken cancellationToken)
    {
        if (_memoryCache.TryGetValue(CacheKeys.CryptoSymbols, out List<BinanceSymbolInfo>? cachedSymbols) && cachedSymbols != null)
        {
            return cachedSymbols;
        }

        var exchangeInfo = await _binanceService.GetExchangeInfoAsync(cancellationToken);

        var tradingSymbols = exchangeInfo?.Symbols ?? [];

        var cacheOptions = new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1)
        };
        _memoryCache.Set(CacheKeys.CryptoSymbols, tradingSymbols, cacheOptions);

        _logger.LogInformation("已缓存 {Count} 个 TRADING 状态的交易对", tradingSymbols.Count);
        return tradingSymbols;
    }

    private string FormatPercentage(decimal? percent)
    {
        if (!percent.HasValue)
        {
            return "0.00%";
        }

        return $"{percent.Value:F2}%";
    }

    /// <summary>
    /// 根据开盘价和收盘价计算涨跌幅（用于MINI数据）
    /// </summary>
    private string FormatOpenClosePercentage(decimal openPrice, decimal lastPrice)
    {
        if (openPrice == 0)
        {
            return "0.00%";
        }

        var changePercent = ((lastPrice - openPrice) / openPrice) * 100;
        return $"{changePercent:F2}%";
    }

    private string FormatVolume(decimal volume)
    {
        if (volume >= 1_000_000_000)
        {
            return $"{(volume / 1_000_000_000):N2}B";
        }
        else if (volume >= 1_000_000)
        {
            return $"{(volume / 1_000_000):N2}M";
        }
        else if (volume >= 1_000)
        {
            return $"{(volume / 1_000):N2}K";
        }
        else
        {
            return $"{volume:N2}";
        }
    }

    #endregion
}






