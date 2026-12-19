using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.Applications.Market.Models;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Market;

/// <summary>
/// 虚拟币行情速览：复用币安 24 小时统计接口；链上代币键 <c>chain:address</c> 展示 DEX 主池的流动性 / FDV / 池龄等指标。
/// </summary>
public sealed class CryptoMarketSnapshotService(
    BinanceMarketDataService binanceService,
    ChainTokenMarketService chainTokenMarketService,
    ILogger<CryptoMarketSnapshotService> logger) : IMarketSnapshotService
{
    private readonly BinanceMarketDataService _binanceService = binanceService;
    private readonly ChainTokenMarketService _chainTokenMarketService = chainTokenMarketService;
    private readonly ILogger<CryptoMarketSnapshotService> _logger = logger;

    public async Task<MarketSnapshot?> GetSnapshotAsync(string code, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;

        if (CryptoAssetRef.IsChainToken(code))
            return await GetChainTokenSnapshotAsync(code, cancellationToken);

        var symbol = CryptoSymbolConverter.ToBinanceFormat(code);
        var ticker = await _binanceService.Get24hrTickerAsync(symbol, cancellationToken);
        if (ticker is null)
        {
            _logger.LogInformation("币安未返回 {Symbol} 的 24 小时统计", symbol);
            return null;
        }

        // 币安不提供换手率/振幅/量比/PE/PB；振幅可由最高最低与昨收推导
        return new MarketSnapshot(
            Open: ZeroAsNull(ticker.OpenPrice),
            High: ZeroAsNull(ticker.HighPrice),
            Low: ZeroAsNull(ticker.LowPrice),
            PreClose: ZeroAsNull(ticker.PrevClosePrice ?? 0),
            Volume: ZeroAsNull(ticker.Volume),
            Amount: ZeroAsNull(ticker.QuoteVolume),
            Amplitude: DeriveAmplitude(ticker));
    }

    /// <summary>链上代币没有开高低收（只有主池的 24 小时统计），指标以 <see cref="MarketSnapshot.ExtraMetrics"/> 承载；池龄是新池风险的第一信号。</summary>
    private async Task<MarketSnapshot?> GetChainTokenSnapshotAsync(string code, CancellationToken cancellationToken)
    {
        var asset = CryptoAssetRef.Parse(code);
        var quotes = await _chainTokenMarketService.GetQuotesAsync([asset.Key], cancellationToken);
        if (!quotes.TryGetValue(asset.Key, out var quote))
        {
            _logger.LogInformation("DexScreener 未返回 {Key} 的可用交易对", asset.Key);
            return null;
        }

        return new MarketSnapshot(
            Open: null,
            High: null,
            Low: null,
            PreClose: null,
            Volume: null,
            Amount: quote.Volume24hUsd,
            ExtraMetrics:
            [
                ("流动性", FormatUsd(quote.LiquidityUsd)),
                ("24h 成交额", FormatUsd(quote.Volume24hUsd)),
                ("FDV", FormatUsd(quote.Fdv)),
                ("市值", FormatUsd(quote.MarketCap)),
                ("池龄", quote.PoolCreatedAtUtc is { } createdAt ? FormatPoolAge(DateTime.UtcNow - createdAt) : string.Empty),
                ("主池", $"{quote.DexId} · {quote.QuoteSymbol}")
            ]);
    }

    private static string FormatUsd(decimal? value) =>
        value is > 0 ? "$" + MarketValueFormatter.FormatAmount(value) : string.Empty;

    private static string FormatPoolAge(TimeSpan age) =>
        age.TotalDays >= 1 ? $"{(int)age.TotalDays} 天" : $"{Math.Max(1, (int)age.TotalHours)} 小时";

    /// <summary>振幅 = (最高 - 最低) / 昨收 × 100。</summary>
    private static decimal? DeriveAmplitude(Binance24hrTicker ticker)
    {
        var preClose = ticker.PrevClosePrice ?? 0;
        if (preClose <= 0 || ticker.HighPrice <= 0 || ticker.LowPrice <= 0)
            return null;

        return (ticker.HighPrice - ticker.LowPrice) / preClose * 100;
    }

    private static decimal? ZeroAsNull(decimal value) => value == 0 ? null : value;
}
