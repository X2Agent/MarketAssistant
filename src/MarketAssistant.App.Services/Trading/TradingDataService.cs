using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 单个交易环境的数据持久化门面，管理策略、交易记录、持仓、日统计、账户快照与风控配置的 SQLite 存储。
/// 实例在构造时绑定一个固定环境（场所 × 模式），多个环境的实例各自独立、可同时运行；
/// 对外保持原有公开契约（含 virtual 测试替换点），内部按聚合根拆分为
/// <see cref="TradingStrategyRepository"/>/<see cref="TradeRecordRepository"/>/<see cref="PositionRepository"/>/
/// <see cref="DailyStatsRepository"/>/<see cref="AccountSnapshotRepository"/>/<see cref="RiskConfigRepository"/>，
/// schema 初始化由所有环境共享的 <see cref="TradingSchemaInitializer"/> 单例负责（避免多个环境并发迁移同一个库）。
/// 另持有一个对冲组仓储，只读：风控据此判断本环境的合约是否被对冲腿占用（对冲组表是全局的，不归任何环境）。
/// </summary>
public class TradingDataService
{
    private readonly TradingSchemaInitializer _schema;
    private readonly TradingStrategyRepository _strategies;
    private readonly PositionRepository _positions;
    private readonly DailyStatsRepository _dailyStats;
    private readonly AccountSnapshotRepository _accountSnapshots;
    private readonly RiskConfigRepository _riskConfig;
    private readonly TradeRecordRepository _records;
    private readonly HedgeGroupRepository _hedgeGroups;

    internal TradingDataService(TradingEnvironment environment, TradingSchemaInitializer schema, ILogger logger)
    {
        Environment = environment;
        _schema = schema;
        _hedgeGroups = new HedgeGroupRepository(schema, logger);
        _strategies = new TradingStrategyRepository(schema, environment, logger);
        _positions = new PositionRepository(schema, environment, logger);
        _dailyStats = new DailyStatsRepository(schema, environment, logger);
        _accountSnapshots = new AccountSnapshotRepository(schema, environment, logger);
        _riskConfig = new RiskConfigRepository(schema, environment, logger);
        _records = new TradeRecordRepository(schema, environment, logger, _positions, _dailyStats);
    }

    /// <summary>仅供单元测试替身派生：用默认库路径的独立 schema 初始化器，生产环境走 internal 构造函数共享单例。</summary>
    protected TradingDataService(TradingEnvironment environment, ILogger<TradingDataService> logger)
        : this(environment, new TradingSchemaInitializer(logger), logger)
    {
    }

    /// <summary>本实例绑定的交易环境（场所 × 模式），构造后不变。</summary>
    public TradingEnvironment Environment { get; }

    /// <summary>本环境的分区 key（与仓储一致，影子账本按环境隔离）。</summary>
    public string EnvironmentKey => TradingEnvironmentKeys.From(Environment);

    /// <summary>打开交易数据库连接（影子账本等跨仓储读写复用同一 schema 初始化）。</summary>
    public Task<Microsoft.Data.Sqlite.SqliteConnection> OpenShadowConnectionAsync(CancellationToken ct = default)
        => _schema.OpenInitializedConnectionAsync(ct);

    // ─────────────────────────── 策略 ───────────────────────────

    public Task SaveStrategyAsync(TradingStrategy strategy, CancellationToken ct = default)
        => _strategies.SaveStrategyAsync(strategy, ct);

    /// <remarks>virtual 供单元测试替换（策略级仓位上限与实盘准入闸门）。</remarks>
    public virtual Task<TradingStrategy?> GetStrategyAsync(string id, CancellationToken ct = default)
        => _strategies.GetStrategyAsync(id, ct);

    public Task<List<TradingStrategy>> GetStrategiesByStatusAsync(StrategyStatus status, CancellationToken ct = default)
        => _strategies.GetStrategiesByStatusAsync(status, ct);

    /// <remarks>virtual 供单元测试替换（绩效统计）。</remarks>
    public virtual Task<List<TradingStrategy>> GetAllStrategiesAsync(CancellationToken ct = default)
        => _strategies.GetAllStrategiesAsync(ct);

    public Task UpdateStrategyStatusAsync(string id, StrategyStatus status, CancellationToken ct = default)
        => _strategies.UpdateStrategyStatusAsync(id, status, ct);

    public Task DeleteStrategyAsync(string id, CancellationToken ct = default)
        => _strategies.DeleteStrategyAsync(id, ct);

    public Task UpdateStrategyTriggeredAsync(string id, CancellationToken ct = default)
        => _strategies.UpdateStrategyTriggeredAsync(id, ct);

    /// <remarks>virtual 供单元测试替换。</remarks>
    public virtual Task UpdateStrategyLastTriggeredAtAsync(string id, CancellationToken ct = default)
        => _strategies.UpdateStrategyLastTriggeredAtAsync(id, ct);

    public Task UpdateStrategyTriggeredWithParamsAsync(string id, string? customParams, CancellationToken ct = default)
        => _strategies.UpdateStrategyTriggeredWithParamsAsync(id, customParams, ct);

    /// <remarks>virtual 供单元测试替换。</remarks>
    public virtual Task UpdateStrategyConditionOrderFingerprintAsync(
        string id, string? fingerprint, CancellationToken ct = default)
        => _strategies.UpdateStrategyConditionOrderFingerprintAsync(id, fingerprint, ct);

    /// <remarks>virtual 供单元测试替换。</remarks>
    public virtual Task UpdateStrategyCustomParamsAsync(string id, string? customParams, CancellationToken ct = default)
        => _strategies.UpdateStrategyCustomParamsAsync(id, customParams, ct);

    public virtual Task UpdateStrategyGuardrailsAsync(
        string id, decimal? stopLossPrice, decimal? takeProfitPrice, decimal? quantity = null, CancellationToken ct = default)
        => _strategies.UpdateStrategyGuardrailsAsync(id, stopLossPrice, takeProfitPrice, quantity, ct);

    /// <remarks>virtual 供单元测试替换。</remarks>
    public virtual Task UpdateStrategyTrailingPeakAsync(string id, decimal? trailingPeakPrice, CancellationToken ct = default)
        => _strategies.UpdateStrategyTrailingPeakAsync(id, trailingPeakPrice, ct);

    // ─────────────────────────── 交易记录 ───────────────────────────

    public virtual Task SaveTradeRecordAsync(TradeRecord record, CancellationToken ct = default)
        => _records.SaveTradeRecordAsync(record, ct);

    public Task<List<TradeRecord>> GetTradeRecordsAsync(
        string? symbol = null, DateTime? from = null, DateTime? to = null, int limit = 50,
        CancellationToken ct = default)
        => _records.GetTradeRecordsAsync(symbol, from, to, limit, ct);

    /// <remarks>virtual 供单元测试替换（绩效统计）。</remarks>
    public virtual Task<List<TradeRecord>> GetRecordsByStrategyAsync(string strategyId, CancellationToken ct = default)
        => _records.GetRecordsByStrategyAsync(strategyId, ct);
    public virtual Task<List<TradeRecord>> GetUnsettledTradeRecordsAsync(
        string? symbol = null, CancellationToken ct = default)
        => _records.GetUnsettledTradeRecordsAsync(symbol, ct);

    public virtual Task<TradeRecord> ReconcileTradeRecordAsync(
        TradeRecord existingRecord, ExchangeOrderResult latestOrder, CancellationToken ct = default)
        => _records.ReconcileTradeRecordAsync(existingRecord, latestOrder, ct);

    /// <summary>回写单笔交易记录的已实现盈亏（绩效统计数据基础）。</summary>
    public virtual Task UpdateTradeRecordRealizedPnlAsync(string recordId, decimal pnl, CancellationToken ct = default)
        => _records.UpdateRealizedPnlAsync(recordId, pnl, ct);

    // ─────────────────────────── 日统计 ───────────────────────────

    public virtual Task<DailyStats> GetTodayStatsAsync(CancellationToken ct = default)
        => _dailyStats.GetTodayStatsAsync(ct);

    public virtual Task UpdateDailyStatsAsync(decimal pnl, decimal commission, bool countTrade = true, CancellationToken ct = default)
        => _dailyStats.UpdateDailyStatsAsync(pnl, commission, countTrade, ct);

    // ─────────────────────────── 持仓 ───────────────────────────

    /// <remarks>virtual 供单元测试替换（TradeExecutor 开仓 FIFO 落库）。</remarks>
    public virtual Task OpenPositionAsync(Position position, CancellationToken ct = default)
        => _positions.OpenPositionAsync(position, ct);

    public virtual Task<decimal> ClosePositionFifoAsync(
        string symbol, decimal closeQty, decimal closePrice,
        CancellationToken ct = default, PositionSide side = PositionSide.Long)
        => _positions.ClosePositionFifoAsync(symbol, closeQty, closePrice, ct, side);

    public virtual Task<List<Position>> GetOpenPositionsAsync(string? symbol = null, CancellationToken ct = default)
        => _positions.GetOpenPositionsAsync(symbol, ct);

    /// <summary>
    /// 按交易所实际持仓校准本地账本（只对齐未平量与均价，不重算历史盈亏）。
    /// 由 <c>PositionReconciliationService</c> 在启动与周期对账时调用。
    /// </summary>
    /// <remarks>virtual 供单元测试替换（对账写库路径）。</remarks>
    public virtual Task ReconcileOpenPositionAsync(
        string symbol, PositionSide side, decimal targetRemainingQty, decimal exchangeEntryPrice,
        CancellationToken ct = default)
        => _positions.ReconcileOpenPositionAsync(symbol, side, targetRemainingQty, exchangeEntryPrice, ct);

    /// <remarks>virtual 供单元测试替换。</remarks>
    public virtual Task<decimal> GetOpenPositionAvgEntryPriceAsync(string symbol, CancellationToken ct = default)
        => _positions.GetOpenPositionAvgEntryPriceAsync(symbol, ct);

    // ─────────────────────────── 账户快照 ───────────────────────────

    public virtual Task SaveAccountSnapshotAsync(decimal totalValueUsdt, CancellationToken ct = default)
        => _accountSnapshots.SaveAccountSnapshotAsync(totalValueUsdt, ct);

    public virtual Task<decimal> GetPeakAccountValueAsync(DateTime? since = null, CancellationToken ct = default)
        => _accountSnapshots.GetPeakAccountValueAsync(since, ct);

    // ─────────────────────────── 风控配置 ───────────────────────────

    public virtual Task<RiskConfig> LoadRiskConfigAsync(CancellationToken ct = default)
        => _riskConfig.LoadRiskConfigAsync(ct);

    public virtual Task SaveRiskConfigAsync(RiskConfig config, CancellationToken ct = default)
        => _riskConfig.SaveRiskConfigAsync(config, ct);

    // ─────────────────────────── 对冲占用 ───────────────────────────

    /// <summary>
    /// 本环境此合约上还有未平对冲腿的对冲组（含开仓中、回滚中与孤腿）；没有为 null。
    /// 对冲组表是全局的，这里只按腿所在的环境过滤；风控据此拒绝与对冲腿抢同一个仓位的非对冲订单。
    /// </summary>
    /// <remarks>virtual 供单元测试替换（风控的腿独占闸门）。</remarks>
    public virtual Task<HedgeGroup?> FindLiveHedgeGroupAsync(string symbol, CancellationToken ct = default)
        => _hedgeGroups.FindByLiveLegAsync(Environment, symbol, ct);

    /// <summary>
    /// 在同一事务内完成建表、旧结构迁移和索引创建（供单元测试直接驱动 schema 迁移）。
    /// </summary>
    internal static Task MigrateDatabaseSchemaAsync(SqliteConnection conn)
        => TradingSchemaInitializer.MigrateDatabaseSchemaAsync(conn);
}
