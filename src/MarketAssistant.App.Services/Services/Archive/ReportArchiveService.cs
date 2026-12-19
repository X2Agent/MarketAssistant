using System.Globalization;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Archive;

/// <summary>
/// 分析报告存档服务，使用 SQLite 持久化历史报告，并把每份报告拆成扁平信号写入 signals 旁表（战绩统计的数据基础）。
/// </summary>
/// <param name="dbPath">可选的数据库文件完整路径（为空时使用默认 AppData/market.db，供单元测试隔离使用）。</param>
public partial class ReportArchiveService(ILogger<ReportArchiveService> logger, string? dbPath = null) : SqliteServiceBase(logger, dbPath)
{
    /// <summary>
    /// 报告归档成功后触发（携带完整报告）。供评级变化告警等旁路消费，
    /// 订阅方异常不得影响归档主链（由订阅方自行隔离）。
    /// </summary>
    public event Action<MarketAnalysisReport>? ReportSaved;

    /// <summary>
    /// 保存分析报告。报告与它的信号行在同一事务里写入，要么都在要么都不在；
    /// 失败时抛出异常，调用方可据此决定是否回滚缓存等后续操作。
    /// </summary>
    public async Task SaveAsync(MarketAnalysisReport report, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO reports (asset_code, market_type, rating, score, created_at, report_json)
            VALUES (@code, @market, @rating, @score, @time, @json)
            RETURNING id
            """;
        cmd.Parameters.AddWithValue("@code", report.AssetSymbol);
        cmd.Parameters.AddWithValue("@market", report.MarketType.HasValue ? (int)report.MarketType.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@rating", (int)report.CoordinatorResult.InvestmentRating);
        cmd.Parameters.AddWithValue("@score", report.CoordinatorResult.OverallScore);
        cmd.Parameters.AddWithValue("@time", report.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(report));
        var reportId = (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        await InsertSignalsAsync(conn, transaction, SignalFlattener.Flatten(report, reportId), cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        ReportSaved?.Invoke(report);
    }

    /// <summary>
    /// 获取某资产的历史报告摘要（按时间倒序）
    /// </summary>
    /// <param name="marketType">
    /// 可选市场过滤；为 null 时返回该标的的全部报告。历史报告的市场列为空，仅在未指定市场时可见。
    /// </param>
    public async Task<List<ReportSummary>> GetSummariesAsync(
        string assetCode,
        int limit = 20,
        CancellationToken cancellationToken = default,
        MarketType? marketType = null)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, asset_code, market_type, rating, score, created_at, report_json
            FROM reports WHERE asset_code = @code AND (@market IS NULL OR market_type = @market)
            ORDER BY created_at DESC LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@code", assetCode);
        cmd.Parameters.AddWithValue("@market", marketType.HasValue ? (int)marketType.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@limit", limit);

        var results = new List<ReportSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new ReportSummary
            {
                Id = reader.GetInt64(0),
                AssetCode = reader.GetString(1),
                MarketType = reader.IsDBNull(2) ? null : (MarketType)reader.GetInt32(2),
                Rating = reader.IsDBNull(3) ? null : (InvestmentRating)reader.GetInt32(3),
                Score = reader.GetDouble(4),
                CreatedAt = DateTime.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            });

            if (!reader.IsDBNull(6))
            {
                TryFillDimensionScores(results[^1], reader.GetString(6));
            }
        }

        ApplyTimelineDeltas(results);
        return results;
    }

    /// <summary>
    /// 根据 ID 加载完整报告；报告不存在时返回 null，读取或反序列化失败时抛出异常。
    /// </summary>
    public async Task<MarketAnalysisReport?> LoadAsync(long id, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT report_json FROM reports WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);

        var json = await cmd.ExecuteScalarAsync(cancellationToken) as string;
        return string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<MarketAnalysisReport>(json);
    }

    protected override async Task InitializeDatabaseAsync()
    {
        await using var conn = await OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS reports (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                asset_code TEXT NOT NULL,
                market_type INTEGER,
                rating INTEGER,
                score REAL NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                report_json TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS opinion_tracking (
                report_id INTEGER PRIMARY KEY,
                paused INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_reports_asset ON reports(asset_code);
            CREATE INDEX IF NOT EXISTS idx_reports_time ON reports(created_at);
            CREATE TABLE IF NOT EXISTS signals (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                report_id INTEGER NOT NULL,
                asset_code TEXT NOT NULL,
                market_type INTEGER,
                created_at TEXT NOT NULL,
                source TEXT NOT NULL,
                rating INTEGER,
                operation INTEGER,
                confidence REAL,
                horizon INTEGER,
                report_horizon INTEGER NOT NULL,
                target_low TEXT,
                target_high TEXT,
                stop_loss TEXT,
                UNIQUE (report_id, source)
            );
            CREATE INDEX IF NOT EXISTS idx_signals_market ON signals(market_type, asset_code, created_at);
            """;
        await cmd.ExecuteNonQueryAsync();

        await EnsureMarketColumnsAsync(conn);

        await using var indexCmd = conn.CreateCommand();
        indexCmd.CommandText =
            "CREATE INDEX IF NOT EXISTS idx_reports_market ON reports(market_type, created_at);";
        await indexCmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// 为既有 reports 表补齐后加列（旧库升级路径）。
    /// 历史行的 market_type/rating 保持 NULL，表示市场与评级未知，不做推断回填。
    /// </summary>
    /// <remarks>
    /// <b>此处不做任何回填是刻意的：</b>roadmap 明确要求「旧行为 NULL，读取方必须按
    /// 未知处理，<b>禁止从 asset_code 反推市场</b>」。反推会把 A 股代码误判为币圈，
    /// 使 M3 按市场分基准的胜率统计整体失真——且不报错，属最难察觉的一类错误。
    /// </remarks>
    /// <param name="conn">已打开的连接，且 <c>reports</c> 表已存在。</param>
    internal static async Task EnsureMarketColumnsAsync(SqliteConnection conn)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pragmaCmd = conn.CreateCommand())
        {
            pragmaCmd.CommandText = "PRAGMA table_info(reports)";
            await using var reader = await pragmaCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                existingColumns.Add(reader.GetString(1));
            }
        }

        foreach (var (columnName, columnDefinition) in new[]
                 {
                     ("market_type", "INTEGER"),
                     ("rating", "INTEGER")
                 })
        {
            if (existingColumns.Contains(columnName))
            {
                continue;
            }

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = $"ALTER TABLE reports ADD COLUMN {columnName} {columnDefinition}";
            await alterCmd.ExecuteNonQueryAsync();
        }
    }

    private static void TryFillDimensionScores(ReportSummary summary, string reportJson)
    {
        try
        {
            var report = JsonSerializer.Deserialize<MarketAnalysisReport>(reportJson);
            var scores = report?.CoordinatorResult.DimensionScores;
            if (scores == null) return;

            summary.FundamentalScore = scores.Fundamental;
            summary.TechnicalScore = scores.Technical;
            summary.FinancialScore = scores.Financial;
            summary.SentimentScore = scores.Sentiment;
            summary.NewsScore = scores.News;
        }
        catch (JsonException)
        {
            // 反序列化失败时维度分数保持默认值 0，不影响摘要展示
        }
    }

    private static void ApplyTimelineDeltas(List<ReportSummary> summaries)
    {
        for (var i = 0; i < summaries.Count; i++)
        {
            if (i == summaries.Count - 1)
            {
                summaries[i].ScoreDelta = 0;
                summaries[i].FundamentalDelta = 0;
                summaries[i].TechnicalDelta = 0;
                summaries[i].FinancialDelta = 0;
                continue;
            }

            var current = summaries[i];
            var previous = summaries[i + 1];

            current.ScoreDelta = current.Score - previous.Score;
            current.FundamentalDelta = current.FundamentalScore - previous.FundamentalScore;
            current.TechnicalDelta = current.TechnicalScore - previous.TechnicalScore;
            current.FinancialDelta = current.FinancialScore - previous.FinancialScore;
        }
    }

}

/// <summary>
/// 报告摘要（列表展示用，不含完整 JSON）
/// </summary>
public class ReportSummary
{
    public long Id { get; set; }
    public string AssetCode { get; set; } = string.Empty;

    /// <summary>报告所属市场；该字段上线前归档的历史报告为 null（未知）。</summary>
    public MarketType? MarketType { get; set; }

    /// <summary>协调器给出的综合投资评级；历史报告为 null（未知）。</summary>
    public InvestmentRating? Rating { get; set; }

    public double Score { get; set; }
    public DateTime CreatedAt { get; set; }
    public double FundamentalScore { get; set; }
    public double TechnicalScore { get; set; }
    public double FinancialScore { get; set; }
    public double SentimentScore { get; set; }
    public double NewsScore { get; set; }

    public double ScoreDelta { get; set; }
    public double FundamentalDelta { get; set; }
    public double TechnicalDelta { get; set; }
    public double FinancialDelta { get; set; }

    public string ScoreTrendText => $"总分 {Score:F1} ({FormatDelta(ScoreDelta)})";
    public string KeyScoreChangeText =>
        $"基{FundamentalScore:F1}({FormatDelta(FundamentalDelta)}) 技{TechnicalScore:F1}({FormatDelta(TechnicalDelta)}) 财{FinancialScore:F1}({FormatDelta(FinancialDelta)})";

    private static string FormatDelta(double value)
    {
        return value > 0 ? $"+{value:F1}" : $"{value:F1}";
    }
}
