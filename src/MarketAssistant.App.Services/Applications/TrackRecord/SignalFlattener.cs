using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.TrackRecord;

/// <summary>
/// 把一份分析报告拆成扁平信号行：协调分析师一行 + 每位给出快照的分析师一行。
/// 报告归档时与报告同事务写入，旧报告则由归档服务按需回填，两条路径共用本方法以保证口径一致。
/// </summary>
public static class SignalFlattener
{
    public static List<SignalRecord> Flatten(MarketAnalysisReport report, long reportId)
    {
        var coordinator = report.CoordinatorResult;
        var createdAt = report.CreatedAt.ToUniversalTime();

        // 虚拟币统一成规范键，同一个币的 BTC / BTCUSDT / BTC/USDT 才会合并为同一标的（链上代币为 chain:address）；
        // 其余市场与未知市场保持原值
        var assetCode = report.MarketType == MarketType.Crypto
            ? CryptoAssetRef.Parse(report.AssetSymbol).Key
            : report.AssetSymbol;

        var signals = new List<SignalRecord>(report.AnalystSignals.Count + 1)
        {
            new(
                reportId,
                assetCode,
                report.MarketType,
                createdAt,
                AnalystNames.Coordinator,
                coordinator.InvestmentRating,
                Operation: null,
                // 协调分析师置信度为 0 表示模型没有给出（页面同样不展示 0%），不当作"0% 把握"进分桶
                Confidence: coordinator.ConfidencePercentage > 0 ? coordinator.ConfidencePercentage : null,
                Horizon: coordinator.TimeHorizon,
                ReportHorizon: coordinator.TimeHorizon,
                TargetPriceLow: coordinator.TargetPriceValue,
                TargetPriceHigh: coordinator.TargetPriceValue,
                StopLossPrice: null)
        };

        foreach (var snapshot in report.AnalystSignals)
        {
            signals.Add(new SignalRecord(
                reportId,
                assetCode,
                report.MarketType,
                createdAt,
                snapshot.AnalystName,
                snapshot.Rating,
                snapshot.Operation,
                snapshot.Confidence,
                snapshot.Horizon,
                coordinator.TimeHorizon,
                snapshot.TargetPriceLow,
                snapshot.TargetPriceHigh,
                snapshot.StopLossPrice));
        }

        return signals;
    }
}
