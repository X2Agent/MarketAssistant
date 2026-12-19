using MarketAssistant.Agents.Tools.Abstractions;
using MarketAssistant.Agents.Tools.Prediction;
using MarketAssistant.DataProviders.Polymarket;
using MarketAssistant.Prediction;

namespace MarketAssistant.Services.Market;

/// <summary>
/// 预测市场模块。提供 Polymarket 公共只读数据与 Agent 工具；
/// 不注册 K 线、选股、币安交易等不适用的旧市场服务。
/// </summary>
public sealed class PredictionMarketModule : IMarketModule
{
    public MarketType MarketType => MarketType.Prediction;

    public void Register(IServiceCollection services)
    {
        services.AddKeyedSingleton<IMarketCapability, PredictionMarketCapability>(MarketType.Prediction);
        services.AddKeyedSingleton<IPredictionDataTools, PredictionTools>(MarketType.Prediction);
        services.AddSingleton<PolymarketClient>();
        services.AddSingleton<IPredictionMarketSource>(provider => provider.GetRequiredService<PolymarketClient>());
    }
}

public sealed class PredictionMarketCapability : IMarketCapability
{
    public MarketType MarketType => MarketType.Prediction;
    public bool SupportsAIAnalysis => true;
    public bool SupportsKLine => false;
    public bool SupportsScreener => false;
    public bool SupportsRealtime => false;
    public bool SupportsNews => false;
    public bool SupportsTrading => false;
    public bool SupportsOrderBook => false;
    public bool SupportsTickTrades => false;
}
