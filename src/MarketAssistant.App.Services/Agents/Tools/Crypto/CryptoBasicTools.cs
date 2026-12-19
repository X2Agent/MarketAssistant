using MarketAssistant.Agents.Tools.Abstractions;
using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Factories;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System.ComponentModel;
using static MarketAssistant.Infrastructure.Core.CryptoSymbolConverter;

namespace MarketAssistant.Agents.Tools.Crypto;

/// <summary>
/// 虚拟币基础数据工具实现（使用服务层获取数据）。
/// 标的是链上代币（<c>chain:address</c> 键）时分叉：行情取 DEX 主池，项目信息按合约查 CoinGecko。
/// </summary>
public sealed class CryptoBasicTools(
    ILogger<CryptoBasicTools> logger,
    BinanceMarketDataService binanceService,
    CoinGeckoApiService coinGeckoService,
    DexScreenerClient dexScreenerClient,
    ChainTokenMarketService chainTokenMarketService) : IBasicDataTools
{
    private const string NoCoinGeckoCoverage = "CoinGecko 无收录：只有 DEX 链上数据，项目简介、供应量与赛道标签数据不足，不要凭记忆补充。";

    private readonly ILogger<CryptoBasicTools> _logger = logger;
    private readonly BinanceMarketDataService _binanceService = binanceService;
    private readonly CoinGeckoApiService _coinGeckoService = coinGeckoService;
    private readonly DexScreenerClient _dexScreenerClient = dexScreenerClient;
    private readonly ChainTokenMarketService _chainTokenMarketService = chainTokenMarketService;

    /// <summary>
    /// 根据资产代码获取基本数据（使用币安 API 获取 24 小时行情统计）
    /// </summary>
    /// <param name="assetSymbol">虚拟币代码（如 BTC、ETH、BNB）</param>
    /// <returns>包含价格、涨跌幅、成交量等行情信息的虚拟币报价数据</returns>
    [Description("根据虚拟币代码获取基本数据，包括实时行情、价格变动、成交量等信息。symbol格式不区分大小写，如BTC或BTCUSDT；DEX 链上代币传 chain:address 键，行情取流动性最大的主池，只有价格、24 小时涨跌与成交额。")]
    public async Task<CryptoQuoteInfo> GetAssetInfoAsync([Description("虚拟币代码（如BTC、ETH；DEX 链上代币为 chain:address）")] string assetSymbol, CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync("获取虚拟币行情", assetSymbol, _logger, async _ =>
        {
            if (CryptoAssetRef.IsChainToken(assetSymbol))
            {
                return await GetChainTokenQuoteAsync(assetSymbol, cancellationToken);
            }

            // 格式化交易对符号（如 "BTC" -> "BTCUSDT"）
            var symbol = ToBinanceFormat(assetSymbol);

            _logger.LogInformation("正在获取虚拟币行情数据: {Symbol}", symbol);

            var tickerData = await _binanceService.Get24hrTickerAsync(symbol, cancellationToken);

            if (tickerData == null)
            {
                _logger.LogError("币安API返回数据为空: {Symbol}", assetSymbol);
                throw new FriendlyException($"无法获取虚拟币行情: {assetSymbol}");
            }

            // 映射到 CryptoQuoteInfo 模型
            var quoteInfo = new CryptoQuoteInfo
            {
                SecurityCode = assetSymbol.ToUpperInvariant(),
                SecurityName = assetSymbol.ToUpperInvariant(),
                SecurityType = "虚拟币",
                TradeStatus = "交易中",

                // 价格信息
                CurrentPrice = tickerData.LastPrice,
                OpenPrice = tickerData.OpenPrice,
                HighPrice = tickerData.HighPrice,
                LowPrice = tickerData.LowPrice,
                PreviousClosePrice = tickerData.PrevClosePrice ?? tickerData.OpenPrice,
                AveragePrice = tickerData.WeightedAvgPrice ?? tickerData.LastPrice,

                // 涨跌信息
                PriceChange = tickerData.PriceChange ?? 0m,
                PercentageChange = tickerData.PriceChangePercent ?? 0m,
                Amplitude = CalculateAmplitude(tickerData.HighPrice, tickerData.LowPrice, tickerData.PrevClosePrice ?? tickerData.OpenPrice),

                // 交易量（币安原始单位）
                Volume = tickerData.Volume, // 24h成交量（币数量）
                Amount = tickerData.QuoteVolume // 24h成交额（USDT）
            };

            _logger.LogInformation("成功获取虚拟币行情: {Symbol}, 当前价: {Price}, 涨跌幅: {Change}%",
                assetSymbol, quoteInfo.CurrentPrice, quoteInfo.PercentageChange);

            return quoteInfo;
        }, cancellationToken, evidenceSource: CryptoAssetRef.IsChainToken(assetSymbol) ? "DexScreener" : "Binance");
    }

    /// <summary>
    /// 计算振幅（当日最高价与最低价的差值占前收盘价的百分比）
    /// </summary>
    /// <param name="high">当日最高价</param>
    /// <param name="low">当日最低价</param>
    /// <param name="prevClose">前一日收盘价</param>
    /// <returns>振幅百分比（如 5.23 表示 5.23%）</returns>
    private static decimal CalculateAmplitude(decimal high, decimal low, decimal prevClose)
    {
        if (prevClose == 0) return 0;
        return Math.Round(((high - low) / prevClose) * 100, 2);
    }

    /// <summary>
    /// 根据虚拟币代码获取区块链项目基本面信息（使用 CoinGecko API）
    /// </summary>
    /// <param name="assetSymbol">虚拟币代码（如 BTC、ETH、BNB）</param>
    /// <returns>项目描述、供应量、价格、市值与排名、交易量、赛道标签、各链合约地址（CoinGecko 免费接口不提供社区与开发者活跃度）</returns>
    [Description("根据虚拟币代码获取区块链项目基本面信息，包括项目简介、供应量（流通/总量/最大）、价格与市值、市值排名、赛道标签、各链合约地址。不含社区数据、开发者活跃度、解锁日程与持仓分布。symbol格式不区分大小写，如BTC；DEX 链上代币传 chain:address 键，按合约查 CoinGecko，没有收录时只有 DEX 数据并明示。")]
    public async Task<CryptoProjectInfo> GetProjectInfoAsync([Description("虚拟币代码（如BTC、ETH；DEX 链上代币为 chain:address）")] string assetSymbol, CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync("获取虚拟币项目信息", assetSymbol, _logger, async _ =>
        {
            if (CryptoAssetRef.IsChainToken(assetSymbol))
            {
                return await GetChainTokenProjectInfoAsync(assetSymbol, cancellationToken);
            }

            // 提取基础币种 (如 BTCUSDT -> BTC)
            var baseSymbol = CryptoSymbolConverter.ExtractBaseCurrency(assetSymbol);
            var symbol = string.IsNullOrWhiteSpace(baseSymbol) ? assetSymbol.ToUpperInvariant() : baseSymbol;

            _logger.LogInformation("正在获取虚拟币项目信息: {Symbol}", symbol);

            var coinDetail = await _coinGeckoService.GetCoinBySymbolAsync(symbol, cancellationToken);

            if (coinDetail == null)
            {
                _logger.LogError("CoinGecko API 返回数据为空: {Symbol}", symbol);
                throw new FriendlyException($"无法获取虚拟币项目信息: {symbol}，可能是非主流币种或名称错误");
            }

            var projectInfo = MapCoinGeckoProjectInfo(coinDetail, symbol);

            _logger.LogInformation("成功获取虚拟币项目信息: {Name} ({Symbol})", projectInfo.Name, symbol);

            return projectInfo;
        }, cancellationToken);
    }

    /// <summary>
    /// 链上代币行情：取 DEX 主池。DexScreener 只给 24 小时涨跌幅，开盘价与前收盘价由现价反推；
    /// 最高 / 最低价、振幅、成交量没有数据来源，保持 null 而不是 0。
    /// </summary>
    private async Task<CryptoQuoteInfo> GetChainTokenQuoteAsync(string assetSymbol, CancellationToken cancellationToken)
    {
        var asset = CryptoAssetRef.Parse(assetSymbol);
        var quotes = await _chainTokenMarketService.GetQuotesAsync([asset.Key], cancellationToken);
        if (!quotes.TryGetValue(asset.Key, out var quote))
        {
            throw new FriendlyException($"未找到该链上代币的可用交易对: {asset.DisplayCode}");
        }

        var previousPrice = quote.ChangePercent24h is { } change && change > -100m
            ? quote.PriceUsd / (1 + change / 100m)
            : (decimal?)null;

        return new CryptoQuoteInfo
        {
            SecurityCode = quote.Symbol,
            SecurityName = quote.Name,
            SecurityType = "DEX 链上代币",
            TradeStatus = "交易中",
            CurrentPrice = quote.PriceUsd,
            OpenPrice = previousPrice,
            PreviousClosePrice = previousPrice,
            PriceChange = quote.PriceUsd - previousPrice,
            PercentageChange = quote.ChangePercent24h,
            Amount = quote.Volume24hUsd
        };
    }

    /// <summary>
    /// 链上代币项目信息：CoinGecko 按合约收录时用其（身份、简介、供应量与赛道都比链上自报可靠）；
    /// 没有收录则只有 DEX 主池数据，并在简介里明示“无收录”，避免分析师凭记忆补全。
    /// </summary>
    private async Task<CryptoProjectInfo> GetChainTokenProjectInfoAsync(string assetSymbol, CancellationToken cancellationToken)
    {
        var asset = CryptoAssetRef.Parse(assetSymbol);
        var coinDetail = await _coinGeckoService.GetCoinByContractAsync(
            ChainRegistry.ToCoinGeckoPlatformId(asset.Chain!), asset.Address!, cancellationToken);
        if (coinDetail != null)
        {
            return MapCoinGeckoProjectInfo(coinDetail, asset.DisplayCode);
        }

        var pairs = await _dexScreenerClient.GetTokenPairsAsync(asset.Chain!, asset.Address!, cancellationToken);
        var overview = CryptoOnChainTools.MapToDexTokenOverview(asset, pairs, DateTime.UtcNow)
            ?? throw new FriendlyException($"未找到该链上代币的可用交易对: {asset.DisplayCode}");

        return new CryptoProjectInfo
        {
            Symbol = overview.Symbol,
            Name = overview.TokenName,
            Uri = overview.WebsiteDomains.FirstOrDefault() ?? "",
            AssetType = "DEX_TOKEN",
            DescriptionSnippet = NoCoinGeckoCoverage,
            Description = NoCoinGeckoCoverage,
            PriceUsd = overview.PriceUsd,
            TotalMarketCapUsd = overview.FdvUsd,
            CirculatingMarketCapUsd = overview.MarketCapUsd,
            Volume24hUsd = overview.Last24Hours.VolumeUsd,
            Change24hPercent = overview.Last24Hours.PriceChangePercent,
            ContractAddresses = { [asset.Chain!] = asset.Address! }
        };
    }

    /// <summary>将 CoinGecko 项目详情映射为工具返回模型。</summary>
    private static CryptoProjectInfo MapCoinGeckoProjectInfo(CoinGeckoCoinDetail coinDetail, string fallbackSymbol) => new()
    {
        Symbol = coinDetail.Symbol?.ToUpperInvariant() ?? fallbackSymbol,
        Name = coinDetail.Name ?? fallbackSymbol,
        Uri = coinDetail.Links?.Homepage?.FirstOrDefault(h => !string.IsNullOrEmpty(h)) ?? "",
        AssetType = "BLOCKCHAIN",
        DescriptionSnippet = TruncateDescription(coinDetail.Description?.En, 200),
        Description = coinDetail.Description?.En ?? "",
        MaxSupply = coinDetail.MarketData?.MaxSupply,
        TotalSupply = coinDetail.MarketData?.TotalSupply,
        CirculatingSupply = coinDetail.MarketData?.CirculatingSupply,
        PriceUsd = coinDetail.MarketData?.CurrentPrice?.GetValueOrDefault("usd"),
        TotalMarketCapUsd = coinDetail.MarketData?.MarketCap?.GetValueOrDefault("usd"),
        CirculatingMarketCapUsd = coinDetail.MarketData?.MarketCap?.GetValueOrDefault("usd"),
        Volume24hUsd = coinDetail.MarketData?.TotalVolume?.GetValueOrDefault("usd"),
        Change24hPercent = coinDetail.MarketData?.PriceChangePercentage24hInCurrency?.GetValueOrDefault("usd"),
        Change7dPercent = coinDetail.MarketData?.PriceChangePercentage7dInCurrency?.GetValueOrDefault("usd"),
        Change30dPercent = coinDetail.MarketData?.PriceChangePercentage30dInCurrency?.GetValueOrDefault("usd"),
        Rankings = ExtractRankings(coinDetail),
        Industries = coinDetail.Categories ?? [],
        ContractAddresses = ExtractContractAddresses(coinDetail)
    };

    /// <summary>
    /// 截取描述前 N 个字符作为摘要
    /// </summary>
    private static string TruncateDescription(string? description, int maxLength)
    {
        if (string.IsNullOrEmpty(description)) return "";
        return description.Length <= maxLength ? description : description.Substring(0, maxLength) + "...";
    }

    /// <summary>
    /// 提取排名信息（CoinGecko 提供 market_cap_rank，其他排名字段不直接提供）
    /// </summary>
    private static RankingInfo? ExtractRankings(CoinGeckoCoinDetail detail)
    {
        if (detail.MarketCapRank == null) return null;
        return new RankingInfo { MarketCapRank = detail.MarketCapRank };
    }

    /// <summary>
    /// 从 CoinGecko 详情的 detail_platforms 提取各链合约地址（仅保留字符串型地址值）。
    /// 中心化视角回答"某代币部署在哪些链上"，供链上工具（审计/交易对）确定 chainId + tokenAddress。
    /// </summary>
    private static Dictionary<string, string> ExtractContractAddresses(CoinGeckoCoinDetail? detail)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (detail?.DetailPlatforms == null)
            return result;

        foreach (var (platform, value) in detail.DetailPlatforms)
        {
            if (value is { ValueKind: JsonValueKind.String } element &&
                element.GetString() is { Length: > 0 } address)
            {
                result[platform] = address;
            }
        }
        return result;
    }

    public IEnumerable<AIFunction> GetFunctions()
    {
        yield return AIFunctionFactory.Create(GetAssetInfoAsync);
        yield return AIFunctionFactory.Create(GetProjectInfoAsync);
    }
}