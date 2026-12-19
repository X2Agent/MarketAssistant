namespace MarketAssistant.Trading.Abstractions;

/// <summary>可选能力：当前交易环境支持的 USDT 计价可交易对。</summary>
public interface IExchangeInstruments
{
    Task<IReadOnlyList<string>> GetTradableSymbolsAsync(CancellationToken ct = default);
}
