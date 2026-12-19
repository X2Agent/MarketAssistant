using MarketAssistant.Applications.Assets;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.DataProviders.Web3;
using System.Globalization;

namespace MarketAssistant.Agents.MarketAnalysis;

/// <summary>
/// <see cref="MarketAnalysisWorkflow"/> 的链上代币部分：分析标的是 DEX 链上代币时，
/// 向公共上下文补充身份、主池概况与分析规则。其余标的完全不经过这里。
/// </summary>
public partial class MarketAnalysisWorkflow
{
    private const string ChainTokenRules = """
        - 该标的是 DEX 链上代币，没有币安交易对：不存在资金费率、持仓量、多空比、订单簿与逐笔成交，不要引用这些数据，也不要因缺少它们而扣分。
        - 价格与 K 线来自流动性最大的主池，成交量单位是美元；流动性薄时影线与单笔大额成交会让价格失真。
        - 行情、K 线、基础数据与链上工具的 symbol 参数原样传入「分析标的」；链上工具的 chainId 与 tokenAddress 直接使用上方的「链」与「合约地址」，不必再解析代币身份。
        - 新闻工具的 assetSymbol 改传代币符号（取自「名称与符号」）：它按符号过滤，找不到匹配时会退回加密市场的通用新闻，这类新闻与该代币无关，不得当作该代币的事件；同名币很多，无法确认新闻指的是同一合约时必须写明不确定。
        - 市值与 FDV 由主池价格推算，仅供参考；代币经济学与解锁日程没有免费数据源，如实写「数据不足」。
        - 池龄、流动性规模与持仓集中度是首要风险信号，池龄不足 7 天的代币风险显著更高。
        - 名称与符号由合约自行申报，不得据此断言项目身份；严禁凭记忆编造合约地址、团队背景、社交账号与审计结论。
        """;

    /// <summary>
    /// 为链上代币向公共上下文注入标的类型、链与合约、主池概况和分析规则。
    /// 没有可用交易对（池已撤空或地址有误）时直接报错：没有价格就没有可分析的对象。
    /// </summary>
    internal async Task AddChainTokenContextAsync(
        MarketSnapshotContextProvider marketSnapshot, string assetSymbol, CancellationToken cancellationToken)
    {
        var asset = CryptoAssetRef.Parse(assetSymbol);
        var quotes = await _chainTokenMarketService.GetQuotesAsync([asset.Key], cancellationToken);
        if (!quotes.TryGetValue(asset.Key, out var quote))
        {
            throw new FriendlyException("未找到该链上代币的可用交易对（流动性可能已被撤空，或合约地址有误），无法分析");
        }

        marketSnapshot.SetData("标的类型", "DEX 链上代币（没有币安交易对）");
        marketSnapshot.SetData("链", $"{ChainRegistry.ToDisplayName(asset.Chain!)}（工具的 chainId 参数填 {asset.Chain}）");
        marketSnapshot.SetData("合约地址", asset.Address!);
        marketSnapshot.SetData("名称与符号（链上自报，不可信）", $"{quote.Name} / {quote.Symbol}");
        marketSnapshot.SetData("主池概况", DescribeMainPool(quote));
        marketSnapshot.SetSection("链上代币规则", ChainTokenRules);
    }

    private static string DescribeMainPool(ChainTokenQuote quote)
    {
        var age = quote.PoolCreatedAtUtc is { } createdAt ? DateTime.UtcNow - createdAt : (TimeSpan?)null;
        var ageText = age switch
        {
            null => "未知",
            { TotalHours: < 48 } young => $"{young.TotalHours:F0} 小时",
            { } old => $"{old.TotalDays:F0} 天"
        };

        return string.Join("，",
            $"{quote.DexId} · {quote.Symbol}/{quote.QuoteSymbol}",
            $"价格 ${PriceFormatter.Format(quote.PriceUsd, MarketType.Crypto)}",
            $"流动性 {FormatUsd(quote.LiquidityUsd)}",
            $"FDV {FormatUsd(quote.Fdv)}",
            $"池龄 {ageText}");
    }

    private static string FormatUsd(decimal? value) =>
        value is { } amount ? "$" + amount.ToString("N0", CultureInfo.InvariantCulture) : "未知";
}
