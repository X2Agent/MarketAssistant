using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 按交易环境分区的仓储基类（internal）：仓储实例在构造时就绑定到一个固定的环境，
/// 不同场所、不同模式的策略、交易记录、持仓、风控配置因此互不混淆，且多个环境的仓储可以同时运行。
/// </summary>
internal abstract class TradingEnvironmentRepositoryBase(
    TradingSchemaInitializer schema,
    TradingEnvironment environment,
    ILogger logger) : TradingRepositoryBase(schema, logger)
{
    protected TradingEnvironment Environment { get; } = environment;

    /// <summary>本仓储所属环境的分区 key，所有读写都带它。</summary>
    protected string EnvironmentKey { get; } = TradingEnvironmentKeys.From(environment);
}
