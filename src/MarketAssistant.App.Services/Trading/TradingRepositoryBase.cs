using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 交易仓储基类（internal）：封装 decimal 存取辅助、连接获取与延迟初始化。
/// 各仓储继承本类，仅关注自身的 CRUD SQL；schema 初始化统一由 <see cref="TradingSchemaInitializer"/> 负责。
/// 与环境无关的全局状态（紧急停止标记）直接继承本类；按环境分区的仓储继承 <see cref="TradingEnvironmentRepositoryBase"/>。
/// </summary>
internal abstract class TradingRepositoryBase(TradingSchemaInitializer schema, ILogger logger)
{
    private readonly TradingSchemaInitializer _schema = schema;

    protected ILogger Logger { get; } = logger;

    protected Task EnsureInitializedAsync() => _schema.EnsureSchemaInitializedAsync();

    protected Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        => _schema.CreateConnectionAsync(cancellationToken);

    /// <summary>
    /// 金额/数量列以 TEXT（InvariantCulture 十进制字符串）存储，
    /// 避免 REAL（double）存储对高精度小数（如 8 位小数价格）造成精度损失。
    /// </summary>
    protected static object ToDb(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc cref="ToDb(decimal)"/>
    protected static object ToDbNullable(decimal? value) => value.HasValue ? ToDb(value.Value) : DBNull.Value;

    /// <summary>
    /// 读取金额/数量列，兼容 TEXT（新格式）与 REAL/INTEGER（历史数据）两种存储形态。
    /// </summary>
    protected static decimal ReadDecimal(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return 0;

        return reader.GetValue(ordinal) switch
        {
            string s when decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            double d => (decimal)d,
            long l => l,
            _ => 0
        };
    }
}
