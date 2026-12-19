namespace MarketAssistant.Trading.Abstractions;

/// <summary>
/// 可选能力：监控启动前校验账户配置（持仓模式、保证金划转等）。不满足时抛出带原因的异常，监控不会启动。
/// 需要这类前置校验的场所客户端实现它；监控只看是否实现，不关心是哪家交易所。
/// </summary>
public interface IExchangeReadiness
{
    Task EnsureReadyAsync(CancellationToken ct);
}
