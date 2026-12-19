using System.ComponentModel;
using MarketAssistant.Agents.Tools.Abstractions;
using MarketAssistant.Agents.Tools.Models.Crypto;
using MarketAssistant.Applications.Market;
using MarketAssistant.DataProviders;
using MarketAssistant.Infrastructure.Extensions;
using MarketAssistant.Infrastructure.Factories;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Agents.Tools.Crypto;

/// <summary>
/// 虚拟币市场情绪工具实现
/// https://developers.binance.com/docs/zh-CN/derivatives/usds-margined-futures/general-info
/// </summary>
public sealed class CryptoSentimentTools(
    ILogger<CryptoSentimentTools> logger,
    BinanceMarketDataService binanceService,
    CryptoDerivativesAggregator derivativesAggregator) : ISentimentTools
{
    private readonly ILogger<CryptoSentimentTools> _logger = logger;
    private readonly BinanceMarketDataService _binanceService = binanceService;
    private readonly CryptoDerivativesAggregator _derivativesAggregator = derivativesAggregator;

    public async Task<FundingRateHistory> GetFundingRateAsync(string symbol, CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync("获取资金费率数据", symbol, _logger, async _ =>
        {
            var binanceSymbol = CryptoSymbolConverter.ToBinanceFormat(symbol);

            // 1. 获取当前资金费率
            var premiumResponse = await _binanceService.GetPremiumIndexAsync(binanceSymbol, cancellationToken);

            if (premiumResponse == null)
            {
                throw new FriendlyException($"获取当前资金费率失败: {symbol}");
            }

            // 2. 获取历史资金费率
            var historyResponse = await _binanceService.GetFundingRateHistoryAsync(binanceSymbol, 30, cancellationToken: cancellationToken);

            if (historyResponse == null || historyResponse.Count == 0)
            {
                throw new FriendlyException($"获取历史资金费率失败: {symbol}");
            }

            // 3. 构建历史数据点（倒序排列，最新在前）
            var historyPoints = historyResponse
                .OrderByDescending(h => h.FundingTime)
                .Select(h => new FundingRatePoint
                {
                    Rate = h.FundingRate * 100, // 转换为百分比
                    FundingTime = h.FundingTime
                })
                .ToList();

            if (historyPoints.Count == 0)
            {
                throw new FriendlyException($"解析历史资金费率数据为空: {symbol}");
            }

            // 4. 计算统计数据
            var currentRate = premiumResponse.LastFundingRate * 100;
            var currentTime = historyPoints[0].FundingTime;
            var averageRate = historyPoints.Average(p => p.Rate);

            return new FundingRateHistory
            {
                Symbol = premiumResponse.Symbol,
                CurrentRate = currentRate,
                CurrentFundingTime = currentTime,
                NextFundingTime = premiumResponse.NextFundingTime,
                AverageRate = averageRate,
                History = historyPoints
            };
        }, cancellationToken);
    }

    public async Task<LongShortRatioHistory> GetGlobalLongShortRatioAsync(string symbol, Period period = Period.FiveMinutes, int limit = 30, CancellationToken cancellationToken = default)
    {
        return await GetLongShortRatioHistoryAsync(
            symbol,
            period,
            limit,
            LongShortRatioEndpoint.GlobalLongShortAccountRatio,
            "全局账户多空比",
            cancellationToken
        );
    }

    public async Task<LongShortRatioHistory> GetTopTraderAccountRatioAsync(string symbol, Period period = Period.FiveMinutes, int limit = 30, CancellationToken cancellationToken = default)
    {
        return await GetLongShortRatioHistoryAsync(
            symbol,
            period,
            limit,
            LongShortRatioEndpoint.TopLongShortAccountRatio,
            "顶级交易员账户多空比",
            cancellationToken
        );
    }

    public async Task<LongShortRatioHistory> GetTopTraderPositionRatioAsync(string symbol, Period period = Period.FiveMinutes, int limit = 30, CancellationToken cancellationToken = default)
    {
        return await GetLongShortRatioHistoryAsync(
            symbol,
            period,
            limit,
            LongShortRatioEndpoint.TopLongShortPositionRatio,
            "顶级交易员持仓多空比",
            cancellationToken
        );
    }

    /// <summary>
    /// 通用多空比历史数据获取方法
    /// </summary>
    private async Task<LongShortRatioHistory> GetLongShortRatioHistoryAsync(
        string symbol,
        Period period,
        int limit,
        LongShortRatioEndpoint endpoint,
        string dataType,
        CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync($"获取{dataType}", symbol, _logger, async _ =>
        {
            var binanceSymbol = CryptoSymbolConverter.ToBinanceFormat(symbol);

            // 转换枚举为 API 参数
            var periodParam = period.GetDescription();

            // 获取历史数据
            var response = await _binanceService.GetLongShortRatioAsync(endpoint, binanceSymbol, periodParam, limit, cancellationToken);

            if (response == null || response.Count == 0)
            {
                throw new FriendlyException($"获取{dataType}失败: {symbol}");
            }

            // 按时间倒序排列（最新在前）
            var sortedData = response.OrderByDescending(r => r.Timestamp).ToList();

            // 构建历史数据点
            var historyPoints = sortedData
                .Select(h => new LongShortRatioPoint
                {
                    // 币安返回 0-1 小数，模型契约为百分比（%），需 ×100（与资金费率处理一致）
                    LongRatio = h.LongAccount * 100,
                    ShortRatio = h.ShortAccount * 100,
                    Ratio = h.LongShortRatio,
                    Timestamp = h.Timestamp
                })
                .ToList();

            if (historyPoints.Count == 0)
            {
                throw new FriendlyException($"解析{dataType}数据为空: {symbol}");
            }

            // 计算统计数据
            var current = historyPoints[0];
            var averageRatio = historyPoints.Average(p => p.Ratio);

            return new LongShortRatioHistory
            {
                Symbol = binanceSymbol,
                CurrentLongRatio = current.LongRatio,
                CurrentShortRatio = current.ShortRatio,
                CurrentRatio = current.Ratio,
                AverageRatio = averageRatio,
                History = historyPoints
            };
        }, cancellationToken);
    }

    public async Task<OpenInterest> GetOpenInterestAsync(string symbol, Period period = Period.OneHour, CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync("获取合约持仓量", symbol, _logger, async _ =>
        {
            var binanceSymbol = CryptoSymbolConverter.ToBinanceFormat(symbol);

            // 转换枚举为 API 参数
            var periodParam = period.GetDescription();

            // 获取合约持仓量历史数据（默认获取最近30个数据点）
            var response = await _binanceService.GetOpenInterestHistAsync(binanceSymbol, periodParam, 30, cancellationToken);

            if (response == null || response.Count == 0)
            {
                throw new FriendlyException($"获取合约持仓量失败: {symbol}");
            }

            // 按时间倒序排列（最新在前）
            var sortedData = response.OrderByDescending(r => r.Timestamp).ToList();

            // 构建历史数据点
            var historyPoints = sortedData
                .Select(h => new OpenInterestPoint
                {
                    SumOpenInterest = h.SumOpenInterest,
                    SumOpenInterestValue = h.SumOpenInterestValue,
                    Timestamp = h.Timestamp
                })
                .ToList();

            if (historyPoints.Count == 0)
            {
                throw new FriendlyException($"解析合约持仓量数据为空: {symbol}");
            }

            // 计算统计数据
            var current = historyPoints[0];
            var avgOpenInterest = historyPoints.Average(p => p.SumOpenInterest);
            var avgOpenInterestValue = historyPoints.Average(p => p.SumOpenInterestValue);

            return new OpenInterest
            {
                Symbol = binanceSymbol,
                CurrentOpenInterest = current.SumOpenInterest,
                CurrentOpenInterestValue = current.SumOpenInterestValue,
                CurrentTimestamp = current.Timestamp,
                AverageOpenInterest = avgOpenInterest,
                AverageOpenInterestValue = avgOpenInterestValue,
                History = historyPoints
            };
        }, cancellationToken);
    }

    [Description("对比同一币种在 Binance、OKX、Hyperliquid 三个永续合约场所的当期资金费率（含同口径年化）、结算周期与未平仓合约名义价值，并给出场所间年化费率差。" +
        "用于判断杠杆拥挤是单一场所现象还是全市场现象，以及跨场所资金费率是否分歧。" +
        "只有一个场所有数据时不存在分歧；某场所 Status 为 Failed 表示数据未知，不能当作该场所没有合约。")]
    public async Task<CrossVenueDerivatives> GetCrossVenueDerivativesAsync(
        [Description("币种代码，如 BTC、ETH、SOL，不要带计价货币")] string symbol,
        CancellationToken cancellationToken = default)
    {
        return await ToolExecutor.ExecuteAsync("获取跨场所衍生品数据", symbol, _logger, async _ =>
        {
            var result = await _derivativesAggregator.GetAsync(symbol, cancellationToken);

            // 全部失败说明是网络或接口故障，不能以“没有数据”的形态交给分析师
            if (result.Venues.All(venue => venue.Status == VenueDataStatus.Failed))
            {
                var reasons = string.Join("；", result.Venues.Select(venue => $"{venue.Venue}: {venue.Error}"));
                throw new FriendlyException($"所有场所的永续合约数据均获取失败: {symbol}（{reasons}）");
            }

            return result;
        }, cancellationToken);
    }

    public IEnumerable<AIFunction> GetFunctions()
    {
        yield return AIFunctionFactory.Create(GetFundingRateAsync);
        yield return AIFunctionFactory.Create(GetCrossVenueDerivativesAsync);
        yield return AIFunctionFactory.Create(GetGlobalLongShortRatioAsync);
        yield return AIFunctionFactory.Create(GetTopTraderAccountRatioAsync);
        yield return AIFunctionFactory.Create(GetTopTraderPositionRatioAsync);
        yield return AIFunctionFactory.Create(GetOpenInterestAsync);
    }
}
