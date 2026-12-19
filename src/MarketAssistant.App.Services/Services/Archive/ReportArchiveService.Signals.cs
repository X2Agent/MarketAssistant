using System.Globalization;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.TrackRecord;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Archive;

/// <summary>
/// 报告归档的信号旁表部分：signals 表只存扁平信号字段，原文通过 report_id 回查 reports。
/// </summary>
public partial class ReportArchiveService
{
    /// <summary>
    /// 读取某市场的全部信号（按时间升序）。market_type 为空的历史报告信号不会出现：市场未知就无法选择行情源与基准。
    /// 读取前会把还没有信号行的旧报告补进旁表，补录是幂等的，已有信号的报告不会被动。
    /// </summary>
    /// <param name="assetCode">可选标的过滤；虚拟币需传币安交易对格式（与写入时的规范化一致）。</param>
    public async Task<List<SignalRecord>> GetSignalsAsync(
        MarketType market,
        string? assetCode = null,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await BackfillSignalsAsync(conn, cancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT report_id, asset_code, market_type, created_at, source, rating, operation,
                   confidence, horizon, report_horizon, target_low, target_high, stop_loss
            FROM signals
            WHERE market_type = @market AND (@code IS NULL OR asset_code = @code)
            ORDER BY created_at, report_id
            """;
        cmd.Parameters.AddWithValue("@market", (int)market);
        cmd.Parameters.AddWithValue("@code", (object?)assetCode ?? DBNull.Value);

        var signals = new List<SignalRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            signals.Add(ReadSignal(reader));
        }

        return signals;
    }

    private static SignalRecord ReadSignal(SqliteDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : (MarketType)reader.GetInt32(2),
            DateTime.Parse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : (InvestmentRating)reader.GetInt32(5),
            reader.IsDBNull(6) ? null : (OperationRecommendation)reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetFloat(7),
            reader.IsDBNull(8) ? null : (Duration)reader.GetInt32(8),
            (Duration)reader.GetInt32(9),
            ReadDecimal(reader, 10),
            ReadDecimal(reader, 11),
            ReadDecimal(reader, 12));

    /// <summary>
    /// 把还没有任何信号行的旧报告补进 signals。每份报告至少产生一行（协调分析师），所以补录后不会再被选中；
    /// 同一份报告并发补录由 UNIQUE(report_id, source) + INSERT OR IGNORE 兜住。
    /// 无法解析的旧报告只记警告并跳过（与 <c>TryFillDimensionScores</c> 同口径），不让一份坏数据拖垮整页。
    /// </summary>
    private async Task BackfillSignalsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var missingReportIds = new List<long>();
        await using (var select = conn.CreateCommand())
        {
            select.CommandText = """
                SELECT id FROM reports
                WHERE NOT EXISTS (SELECT 1 FROM signals WHERE signals.report_id = reports.id)
                """;
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                missingReportIds.Add(reader.GetInt64(0));
        }

        if (missingReportIds.Count == 0)
            return;

        // 先在事务外逐份解析，只保留扁平信号行：解析旧报告 JSON 较慢，不能攥着写锁做
        var signals = new List<SignalRecord>();
        foreach (var reportId in missingReportIds)
        {
            await using var load = conn.CreateCommand();
            load.CommandText = "SELECT report_json FROM reports WHERE id = @id";
            load.Parameters.AddWithValue("@id", reportId);
            var json = (string)(await load.ExecuteScalarAsync(cancellationToken))!;

            MarketAnalysisReport? report;
            try
            {
                report = JsonSerializer.Deserialize<MarketAnalysisReport>(json);
            }
            catch (JsonException ex)
            {
                Logger.LogWarning(ex, "旧报告无法解析，未能补录信号: {ReportId}", reportId);
                continue;
            }

            if (report is not null)
                signals.AddRange(SignalFlattener.Flatten(report, reportId));
        }

        await using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);
        await InsertSignalsAsync(conn, transaction, signals, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task InsertSignalsAsync(
        SqliteConnection conn,
        SqliteTransaction transaction,
        IEnumerable<SignalRecord> signals,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT OR IGNORE INTO signals
                (report_id, asset_code, market_type, created_at, source, rating, operation,
                 confidence, horizon, report_horizon, target_low, target_high, stop_loss)
            VALUES
                (@reportId, @code, @market, @time, @source, @rating, @operation,
                 @confidence, @horizon, @reportHorizon, @targetLow, @targetHigh, @stopLoss)
            """;

        foreach (var signal in signals)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@reportId", signal.ReportId);
            cmd.Parameters.AddWithValue("@code", signal.AssetCode);
            cmd.Parameters.AddWithValue("@market", signal.MarketType.HasValue ? (int)signal.MarketType.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@time", signal.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@source", signal.Source);
            cmd.Parameters.AddWithValue("@rating", signal.Rating.HasValue ? (int)signal.Rating.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@operation", signal.Operation.HasValue ? (int)signal.Operation.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@confidence", signal.Confidence.HasValue ? signal.Confidence.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@horizon", signal.Horizon.HasValue ? (int)signal.Horizon.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@reportHorizon", (int)signal.ReportHorizon);
            cmd.Parameters.AddWithValue("@targetLow", ToParameter(signal.TargetPriceLow));
            cmd.Parameters.AddWithValue("@targetHigh", ToParameter(signal.TargetPriceHigh));
            cmd.Parameters.AddWithValue("@stopLoss", ToParameter(signal.StopLossPrice));
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>价格以文本存储，避免浮点列在小数位很多的低价币上丢精度。</summary>
    private static object ToParameter(decimal? value) =>
        value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : DBNull.Value;

    private static decimal? ReadDecimal(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : decimal.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture);
}
