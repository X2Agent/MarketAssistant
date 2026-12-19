using System.Globalization;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Prediction;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Analysis;

/// <summary>
/// 预测市场决策记录：把每次 AI 分析与扫描的结论记入 prediction_decisions，市场结算后用现取的结算结果核对。
/// 只读研究，不下单、不触碰交易表；口径见 docs/backtest-metrics.md §八。
/// 时间一律以 UTC ISO 8601 存取，十进制存 TEXT，避免读回时的时区错位与浮点截断。
/// </summary>
/// <param name="dbPath">可选的数据库文件完整路径（为空时使用默认 AppData/market.db，供单元测试隔离使用）。</param>
public sealed class PredictionRecordService(
    ILogger<PredictionRecordService> logger,
    IPredictionMarketSource marketSource,
    string? dbPath = null)
    : SqliteServiceBase(logger, dbPath)
{
    /// <summary>结算接口每批最多 20 个 conditionId。</summary>
    public const int MarketsPerRequest = 20;

    /// <summary>记录一批判断。每次分析各记一行，不去重：同一市场在不同时刻的判断是不同样本。</summary>
    /// <param name="createdAt">记录时刻，取分析完成的时刻。</param>
    public async Task RecordAsync(
        IReadOnlyList<PredictionDecisionEntry> entries,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);

        var appVersion = AppInfo.Version;
        foreach (var entry in entries)
            await InsertAsync(conn, transaction, entry, createdAt, appVersion, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// 核对上次核对已超过 <see cref="PredictionRecordStatistics.RecheckInterval"/> 的待核对记录，再返回全部记录的汇总。
    /// 结算结果按市场去重后分批现取；某一批取数失败只让这一批保持待核对并记日志，下次打开页面再试，不影响其余批次。
    /// 读写库失败向外抛出，由页面统一处理。
    /// </summary>
    /// <param name="now">当前时刻。</param>
    public async Task<PredictionRecordSummary> GetSummaryAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);

        var records = await LoadAllAsync(conn, cancellationToken);
        var due = records
            .Where(record => record.Status == PredictionRecordStatus.Pending
                && record.LastCheckedAt <= now - PredictionRecordStatistics.RecheckInterval)
            .GroupBy(record => record.Entry.MarketId, StringComparer.Ordinal)
            .Chunk(MarketsPerRequest);

        var updated = new Dictionary<long, PredictionDecisionRecord>();
        foreach (var batch in due)
            await CheckBatchAsync(conn, batch, now, updated, cancellationToken);

        return PredictionRecordStatistics.Summarize(
            [.. records.Select(record => updated.TryGetValue(record.Id, out var changed) ? changed : record)]);
    }

    private async Task CheckBatchAsync(
        SqliteConnection conn,
        IGrouping<string, PredictionDecisionRecord>[] batch,
        DateTimeOffset now,
        Dictionary<long, PredictionDecisionRecord> updated,
        CancellationToken cancellationToken)
    {
        Dictionary<string, PredictionResolution> resolutions;
        try
        {
            var result = await marketSource.GetResolutionsAsync(
                [.. batch.Select(group => new PredictionMarketRef(group.Key))],
                cancellationToken);
            resolutions = new Dictionary<string, PredictionResolution>(StringComparer.Ordinal);
            foreach (var resolution in result.Data)
                resolutions[resolution.MarketId] = resolution;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(
                ex,
                "预测市场决策记录的结算核对取数失败，保持待核对: {MarketIds}",
                string.Join(", ", batch.Select(group => group.Key)));
            return;
        }

        foreach (var group in batch)
        {
            resolutions.TryGetValue(group.Key, out var resolution);
            foreach (var record in group)
            {
                var checkedRecord = ApplyResolution(record, resolution, now);
                await SaveCheckAsync(conn, checkedRecord, cancellationToken);
                updated[record.Id] = checkedRecord;
            }
        }
    }

    /// <summary>
    /// 用现取的结算结果更新一条记录。未结算、或接口没有返回该市场时保持待核对；已结算但获胜方不是恰好一个
    /// （如双方各赔一半）记 <see cref="PredictionRecordStatus.NoWinner"/>，它不会再被核对，也不进入计分。
    /// </summary>
    private static PredictionDecisionRecord ApplyResolution(PredictionDecisionRecord record, PredictionResolution? resolution, DateTimeOffset now)
    {
        if (resolution is null || !string.Equals(resolution.Status, "resolved", StringComparison.OrdinalIgnoreCase))
            return record with { LastCheckedAt = now };

        var winners = resolution.Outcomes.Where(outcome => outcome.IsWinner == true).ToList();
        return winners.Count == 1
            ? record with
            {
                Status = PredictionRecordStatus.Resolved,
                LastCheckedAt = now,
                ResolvedAt = resolution.ResolvedAt,
                WinningOutcomeIndex = winners[0].OutcomeIndex
            }
            : record with { Status = PredictionRecordStatus.NoWinner, LastCheckedAt = now, ResolvedAt = resolution.ResolvedAt };
    }

    protected override async Task InitializeDatabaseAsync()
    {
        await using var conn = await OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS prediction_decisions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                created_at TEXT NOT NULL,
                source TEXT NOT NULL,
                event_id TEXT NOT NULL,
                event_slug TEXT NOT NULL,
                event_title TEXT NOT NULL,
                market_id TEXT NOT NULL,
                market_question TEXT NOT NULL,
                outcome_index INTEGER NOT NULL,
                outcome_name TEXT NOT NULL,
                outcome_id TEXT NOT NULL,
                implied_probability TEXT,
                fair_probability TEXT NOT NULL,
                edge TEXT,
                verdict TEXT NOT NULL,
                confidence REAL NOT NULL,
                note TEXT NOT NULL,
                provider_id TEXT NOT NULL,
                model_id TEXT NOT NULL,
                app_version TEXT NOT NULL,
                status TEXT NOT NULL,
                last_checked_at TEXT NOT NULL,
                resolved_at TEXT,
                winning_outcome_index INTEGER
            );
            CREATE INDEX IF NOT EXISTS idx_prediction_decisions_status ON prediction_decisions(status, last_checked_at);
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task InsertAsync(
        SqliteConnection conn,
        SqliteTransaction transaction,
        PredictionDecisionEntry entry,
        DateTimeOffset createdAt,
        string appVersion,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO prediction_decisions
                (created_at, source, event_id, event_slug, event_title, market_id, market_question,
                 outcome_index, outcome_name, outcome_id, implied_probability, fair_probability, edge,
                 verdict, confidence, note, provider_id, model_id, app_version, status, last_checked_at)
            VALUES
                (@createdAt, @source, @eventId, @eventSlug, @eventTitle, @marketId, @marketQuestion,
                 @outcomeIndex, @outcomeName, @outcomeId, @impliedProbability, @fairProbability, @edge,
                 @verdict, @confidence, @note, @providerId, @modelId, @appVersion, @status, @createdAt)
            """;
        var createdAtText = createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        cmd.Parameters.AddWithValue("@createdAt", createdAtText);
        cmd.Parameters.AddWithValue("@source", entry.Source.ToString());
        cmd.Parameters.AddWithValue("@eventId", entry.EventId);
        cmd.Parameters.AddWithValue("@eventSlug", entry.EventSlug);
        cmd.Parameters.AddWithValue("@eventTitle", entry.EventTitle);
        cmd.Parameters.AddWithValue("@marketId", entry.MarketId);
        cmd.Parameters.AddWithValue("@marketQuestion", entry.MarketQuestion);
        cmd.Parameters.AddWithValue("@outcomeIndex", entry.OutcomeIndex);
        cmd.Parameters.AddWithValue("@outcomeName", entry.OutcomeName);
        cmd.Parameters.AddWithValue("@outcomeId", entry.OutcomeId);
        cmd.Parameters.AddWithValue("@impliedProbability", Nullable(entry.ImpliedProbability));
        cmd.Parameters.AddWithValue("@fairProbability", entry.FairProbability.ToString(CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@edge", Nullable(entry.Edge));
        cmd.Parameters.AddWithValue("@verdict", entry.Verdict.ToString());
        cmd.Parameters.AddWithValue("@confidence", entry.Confidence);
        cmd.Parameters.AddWithValue("@note", entry.Note);
        cmd.Parameters.AddWithValue("@providerId", entry.ProviderId);
        cmd.Parameters.AddWithValue("@modelId", entry.ModelId);
        cmd.Parameters.AddWithValue("@appVersion", appVersion);
        cmd.Parameters.AddWithValue("@status", nameof(PredictionRecordStatus.Pending));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SaveCheckAsync(SqliteConnection conn, PredictionDecisionRecord record, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE prediction_decisions
            SET status = @status, last_checked_at = @lastCheckedAt, resolved_at = @resolvedAt, winning_outcome_index = @winningOutcomeIndex
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@status", record.Status.ToString());
        cmd.Parameters.AddWithValue("@lastCheckedAt", record.LastCheckedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@resolvedAt", record.ResolvedAt is { } resolvedAt
            ? resolvedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
            : DBNull.Value);
        cmd.Parameters.AddWithValue("@winningOutcomeIndex", record.WinningOutcomeIndex is { } winner ? winner : DBNull.Value);
        cmd.Parameters.AddWithValue("@id", record.Id);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>读出全部记录，最新的在前。</summary>
    private static async Task<List<PredictionDecisionRecord>> LoadAllAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, created_at, source, event_id, event_slug, event_title, market_id, market_question,
                   outcome_index, outcome_name, outcome_id, implied_probability, fair_probability, edge,
                   verdict, confidence, note, provider_id, model_id, app_version, status,
                   last_checked_at, resolved_at, winning_outcome_index
            FROM prediction_decisions
            ORDER BY created_at DESC, id DESC
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        var records = new List<PredictionDecisionRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(new PredictionDecisionRecord(
                reader.GetInt64(0),
                ParseTime(reader.GetString(1)),
                Enum.Parse<PredictionRecordStatus>(reader.GetString(20)),
                ParseTime(reader.GetString(21)),
                reader.IsDBNull(22) ? null : ParseTime(reader.GetString(22)),
                reader.IsDBNull(23) ? null : reader.GetInt32(23),
                new PredictionDecisionEntry(
                    Enum.Parse<PredictionRecordSource>(reader.GetString(2)),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    reader.GetInt32(8),
                    reader.GetString(9),
                    reader.GetString(10),
                    reader.IsDBNull(11) ? null : ParseDecimal(reader.GetString(11)),
                    ParseDecimal(reader.GetString(12)),
                    reader.IsDBNull(13) ? null : ParseDecimal(reader.GetString(13)),
                    Enum.Parse<PredictionVerdict>(reader.GetString(14)),
                    reader.GetFloat(15),
                    reader.GetString(16),
                    reader.GetString(17),
                    reader.GetString(18))));
        }

        return records;
    }

    private static object Nullable(decimal? value) => value is { } number
        ? number.ToString(CultureInfo.InvariantCulture)
        : DBNull.Value;

    private static decimal ParseDecimal(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
