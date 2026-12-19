using System.Globalization;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;

namespace MarketAssistant.Services.Archive;

/// <summary>归档报告上的用户追踪意图与时间线查询。</summary>
public partial class ReportArchiveService
{
    /// <summary>为现存报告启用追踪；报告不存在时返回 false。重复启用不重置暂停状态。</summary>
    public async Task<bool> TrackOpinionAsync(long reportId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO opinion_tracking (report_id)
            SELECT id FROM reports WHERE id = @id;
            SELECT EXISTS (SELECT 1 FROM opinion_tracking WHERE report_id = @id);
            """;
        cmd.Parameters.AddWithValue("@id", reportId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>将一条追踪记录暂停或恢复；返回 false 表示该报告没有追踪记录。</summary>
    public async Task<bool> SetOpinionPausedAsync(long reportId, bool paused, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE opinion_tracking SET paused = @paused WHERE report_id = @id";
        cmd.Parameters.AddWithValue("@id", reportId);
        cmd.Parameters.AddWithValue("@paused", paused ? 1 : 0);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>删除追踪意图，不删除报告、信号或分析内容。</summary>
    public async Task<bool> RemoveOpinionTrackingAsync(long reportId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM opinion_tracking WHERE report_id = @id";
        cmd.Parameters.AddWithValue("@id", reportId);
        return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>返回追踪状态；null 表示用户从未追踪或已删除。</summary>
    public async Task<bool?> GetOpinionPausedAsync(long reportId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT paused FROM opinion_tracking WHERE report_id = @id";
        cmd.Parameters.AddWithValue("@id", reportId);
        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? null : Convert.ToInt32(result, CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>Home 使用的只读待关注列表：只返回当前市场内仍处于追踪状态的报告摘要。</summary>
    public async Task<List<ReportSummary>> GetActiveOpinionsAsync(MarketType market, CancellationToken cancellationToken = default) =>
        (await GetTrackedOpinionsAsync(market, activeOnly: true, cancellationToken: cancellationToken))
        .Select(opinion => opinion.Report)
        .ToList();

    /// <summary>读取可筛选的追踪时间线；未知市场报告只会出现在未指定市场的查询中。</summary>
    public async Task<List<TrackedOpinion>> GetTrackedOpinionsAsync(
        MarketType? market = null,
        string? assetFilter = null,
        DateTime? fromLocalDate = null,
        DateTime? throughLocalDate = null,
        bool activeOnly = false,
        CancellationToken cancellationToken = default) =>
        await GetOpinionTimelineAsync(market, assetFilter, fromLocalDate, throughLocalDate, trackedOnly: true, activeOnly, cancellationToken);

    public async Task<List<TrackedOpinion>> GetOpinionTimelineAsync(
        MarketType? market = null,
        string? assetFilter = null,
        DateTime? fromLocalDate = null,
        DateTime? throughLocalDate = null,
        bool trackedOnly = false,
        bool activeOnly = false,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT reports.id, reports.asset_code, reports.market_type, reports.rating, reports.score,
                   reports.created_at, opinion_tracking.paused
            FROM reports
            LEFT JOIN opinion_tracking ON reports.id = opinion_tracking.report_id
            WHERE (@market IS NULL OR reports.market_type = @market)
              AND (@trackedOnly = 0 OR opinion_tracking.report_id IS NOT NULL)
              AND (@activeOnly = 0 OR opinion_tracking.paused = 0)
            ORDER BY reports.created_at DESC, reports.id DESC
            """;
        cmd.Parameters.AddWithValue("@market", market.HasValue ? (int)market.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@trackedOnly", trackedOnly ? 1 : 0);
        cmd.Parameters.AddWithValue("@activeOnly", activeOnly ? 1 : 0);

        var opinions = new List<TrackedOpinion>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var report = new ReportSummary
            {
                Id = reader.GetInt64(0),
                AssetCode = reader.GetString(1),
                MarketType = reader.IsDBNull(2) ? null : (MarketType)reader.GetInt32(2),
                Rating = reader.IsDBNull(3) ? null : (InvestmentRating)reader.GetInt32(3),
                Score = reader.GetDouble(4),
                CreatedAt = DateTime.Parse(reader.GetString(5), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            };
            opinions.Add(new TrackedOpinion(report, reader.IsDBNull(6) ? null : reader.GetInt32(6) != 0));
        }

        var asset = assetFilter?.Trim();
        return opinions.Where(opinion =>
            (string.IsNullOrEmpty(asset) || opinion.Report.AssetCode.Contains(asset, StringComparison.OrdinalIgnoreCase)) &&
            (!fromLocalDate.HasValue || opinion.Report.CreatedAt.ToLocalTime().Date >= fromLocalDate.Value.Date) &&
            (!throughLocalDate.HasValue || opinion.Report.CreatedAt.ToLocalTime().Date <= throughLocalDate.Value.Date)).ToList();
    }

    /// <summary>精确定位本次运行刚刚归档的报告，使用相同序列化结果避免按标的或时刻猜测 ID。</summary>
    public async Task<long?> FindReportIdAsync(MarketAnalysisReport report, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id FROM reports
            WHERE asset_code = @code AND market_type IS @market AND created_at = @time AND report_json = @json
            ORDER BY id DESC LIMIT 1
            """;
        cmd.Parameters.AddWithValue("@code", report.AssetSymbol);
        cmd.Parameters.AddWithValue("@market", report.MarketType.HasValue ? (int)report.MarketType.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@time", report.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@json", JsonSerializer.Serialize(report));
        var id = await cmd.ExecuteScalarAsync(cancellationToken);
        return id is null or DBNull ? null : Convert.ToInt64(id, CultureInfo.InvariantCulture);
    }

    /// <summary>读取单份报告的扁平信号（旧报告按现有规则幂等补录）。</summary>
    public async Task<List<SignalRecord>> GetSignalsForReportAsync(long reportId, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await BackfillSignalsAsync(conn, cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT report_id, asset_code, market_type, created_at, source, rating, operation, confidence,
                   horizon, report_horizon, target_low, target_high, stop_loss
            FROM signals WHERE report_id = @reportId ORDER BY source
            """;
        cmd.Parameters.AddWithValue("@reportId", reportId);
        var signals = new List<SignalRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            signals.Add(ReadSignal(reader));

        return signals;
    }
}
