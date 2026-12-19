using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Factories;
using System.ComponentModel;

namespace MarketAssistant.Agents.Tools.Crypto;

/// <summary>
/// <see cref="CryptoOnChainTools"/> 的 DEX 概况分部：一次调用给出代币的主池、多窗口涨跌与买卖压力、
/// 流动性结构、官网与社交平台，替代分析师多次调用 <c>GetTokenPairs</c> 自行拼凑。
/// </summary>
public sealed partial class CryptoOnChainTools
{
    [Description("一次获取 DEX 代币的链上全貌：身份、主池（DEX、价格、流动性、FDV、市值、池龄）、5 分钟/1/6/24 小时涨跌与买卖笔数及成交额、流动性结构（交易对数量、合计流动性、主池占比）、官网域名与社交平台名称。分析 DEX 链上代币时优先调用，不必多次调用 GetTokenPairs 自行拼凑；买卖笔数与多窗口涨跌可作为链上情绪参考。支持 ethereum、bsc、polygon、arbitrum、optimism、avalanche、base、solana。")]
    public async Task<DexTokenOverview> GetDexTokenOverviewAsync(
        [Description("链 ID（ethereum、bsc、base、solana 等规范名，也兼容 eth/1、binance-smart-chain、polygon-pos 等写法，自动归一化）")] string chainId,
        [Description("代币合约地址")] string tokenAddress,
        CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync("获取代币链上概况", $"{chainId}:{tokenAddress}", _logger, async _ =>
        {
            var asset = CryptoAssetRef.Parse($"{chainId}:{tokenAddress}");
            var pairs = await _dexScreenerClient.GetTokenPairsAsync(asset.Chain!, asset.Address!, cancellationToken);
            return MapToDexTokenOverview(asset, pairs, DateTime.UtcNow)
                ?? throw new FriendlyException("未找到该代币的可用交易对（可能没有流动性，或链与合约地址有误）");
        }, cancellationToken);
    }

    /// <summary>
    /// 将代币的全部 DEX 交易对汇总为概况：主池取代币为 base 取向且流动性最大者，没有主池返回 null。
    /// 名称与符号已在反序列化时清洗；链接在这里压缩为域名、社交平台只留平台名，不让链上自报文字原样进入提示词。
    /// </summary>
    internal static DexTokenOverview? MapToDexTokenOverview(CryptoAssetRef asset, IReadOnlyCollection<DexScreenerPair> pairs, DateTime utcNow)
    {
        if (ChainTokenMarketService.SelectMainPool(asset, pairs) is not { } mainPool)
            return null;

        var totalLiquidity = pairs.Sum(pair => pair.Liquidity?.Usd ?? 0m);
        var mainLiquidity = mainPool.Liquidity?.Usd;
        DateTime? createdAt = mainPool.PairCreatedAt is > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(mainPool.PairCreatedAt.Value).UtcDateTime
            : null;

        return new DexTokenOverview
        {
            ChainId = asset.Chain!,
            TokenAddress = asset.Address!,
            Symbol = mainPool.BaseToken.Symbol,
            TokenName = mainPool.BaseToken.Name,
            MainPoolDexId = mainPool.DexId,
            MainPoolQuoteSymbol = mainPool.QuoteToken.Symbol,
            MainPoolAddress = mainPool.PairAddress,
            PriceUsd = ChainTokenMarketService.ParsePrice(mainPool.PriceUsd),
            MainPoolLiquidityUsd = mainLiquidity,
            FdvUsd = mainPool.Fdv,
            MarketCapUsd = mainPool.MarketCap,
            MainPoolCreatedAt = createdAt,
            MainPoolAgeDays = createdAt is { } created ? Math.Round((decimal)(utcNow - created).TotalDays, 2) : null,
            Last5Minutes = MapTradingWindow(mainPool.PriceChange?.M5, mainPool.Txns?.M5, null),
            LastHour = MapTradingWindow(mainPool.PriceChange?.H1, mainPool.Txns?.H1, mainPool.Volume?.H1),
            Last6Hours = MapTradingWindow(mainPool.PriceChange?.H6, mainPool.Txns?.H6, mainPool.Volume?.H6),
            Last24Hours = MapTradingWindow(mainPool.PriceChange?.H24, mainPool.Txns?.H24, mainPool.Volume?.H24),
            PairCount = pairs.Count,
            TotalLiquidityUsd = totalLiquidity,
            MainPoolLiquiditySharePercent = totalLiquidity > 0 && mainLiquidity is { } liquidity
                ? Math.Round(liquidity / totalLiquidity * 100, 1)
                : null,
            WebsiteDomains = [.. (mainPool.Info?.Websites ?? [])
                .Select(website => Uri.TryCreate(website.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.Host : null)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)],
            SocialPlatforms = [.. (mainPool.Info?.Socials ?? [])
                .Select(social => UntrustedText.Sanitize(social.Type))
                .Where(platform => platform.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)]
        };
    }

    private static DexTradingWindow MapTradingWindow(decimal? priceChangePercent, DexScreenerTxnCount? transactions, decimal? volumeUsd) => new()
    {
        PriceChangePercent = priceChangePercent,
        Buys = transactions?.Buys,
        Sells = transactions?.Sells,
        VolumeUsd = volumeUsd
    };
}
