using System.Globalization;
using MarketAssistant.Applications.Market;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Arbitrage;

/// <summary>
/// 雷达机会战绩：把满足告警条件的资金费类机会记入 radar_opportunities，窗口走完后用已结算资金费核对预期。
/// 只读观察的验证回路，不下单、不触碰交易表；口径见 docs/backtest-metrics.md §七。
/// 时间一律以 UTC ISO 8601 存取，十进制存 TEXT，避免读回时的时区错位与浮点截断。
/// </summary>
/// <param name="dbPath">可选的数据库文件完整路径（为空时使用默认 AppData/market.db，供单元测试隔离使用）。</param>
public sealed class RadarRecordService(ILogger<RadarRecordService> logger, ISettledFundingSource fundingSource, string? dbPath = null)
    : SqliteServiceBase(logger, dbPath)
{
    /// <summary>页面每张卡展示的记录条数：已评估与待评估各自最多这么多条。</summary>
    public const int RecentLimit = 20;

    /// <summary>到期记录并行评估的并发上限；每条最多同时发两个请求，上限留给各场所的限频余量。</summary>
    public const int EvaluationConcurrency = 4;

    /// <summary>
    /// 记录机会。同一机会在上一条记录的评估窗口结束之前不再新建，窗口首尾相接、互不重叠，
    /// 一个持续存在的机会不会被重复计数。调用方只传资金费类（带 <see cref="ArbitrageOpportunity.IncomeLeg"/>）且已越过阈值的机会。
    /// </summary>
    /// <param name="createdAt">记录时刻，取扫描完成时刻。</param>
    public async Task RecordAsync(IReadOnlyList<ArbitrageOpportunity> opportunities, DateTimeOffset createdAt, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken);

        foreach (var opportunity in opportunities)
        {
            if (await LatestCreatedAtAsync(conn, transaction, opportunity.Key, cancellationToken) is { } latest
                && createdAt < latest + RadarRecordStatistics.EvaluationWindow)
                continue;

            await InsertAsync(conn, transaction, opportunity, createdAt, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// 评估所有窗口已走完的待评估记录（每条只取一次已结算费率并落库，之后不再取数），再返回汇总与已评估、待评估两组记录。
    /// 取数只是等网络且各条互不依赖，所以并行进行；落库放到并行之后顺序做（<see cref="SqliteConnection"/> 不是线程安全的）。
    /// 单条取数失败只让它保持待评估并计入 <see cref="RadarRecordOverview.EvaluationFailures"/>，不影响其余记录；
    /// 读写库失败向外抛出，由页面在这张卡里报错。
    /// </summary>
    /// <param name="now">当前时刻；窗口在此之前走完的记录才会被评估。</param>
    public async Task<RadarRecordOverview> GetOverviewAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);

        var records = await LoadAllAsync(conn, cancellationToken);
        var dueIndexes = Enumerable.Range(0, records.Count)
            .Where(index => records[index].Status == RadarRecordStatus.Pending && records[index].WindowEnd <= now)
            .ToList();

        var evaluations = new RadarRecordEvaluation?[dueIndexes.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, dueIndexes.Count),
            new ParallelOptions { MaxDegreeOfParallelism = EvaluationConcurrency, CancellationToken = cancellationToken },
            async (position, token) =>
            {
                var record = records[dueIndexes[position]];
                try
                {
                    evaluations[position] = await EvaluateAsync(record, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Logger.LogWarning(ex, "雷达机会评估取数失败，保持待评估: {Key}", record.Key);
                }
            });

        var failures = 0;
        for (var position = 0; position < dueIndexes.Count; position++)
        {
            if (evaluations[position] is not { } evaluation)
            {
                failures++;
                continue;
            }

            var index = dueIndexes[position];
            await SaveEvaluationAsync(conn, records[index].Id, evaluation, cancellationToken);
            records[index] = records[index] with
            {
                Status = evaluation.Status,
                RealizedGrossBps = evaluation.RealizedGrossBps,
                SettlementCount = evaluation.SettlementCount
            };
        }

        var pending = records
            .Where(record => record.Status == RadarRecordStatus.Pending)
            .OrderBy(record => record.WindowEnd)
            .ThenBy(record => record.Id);

        // records 按记录时刻新到旧排序，评估窗口等长，所以已评估一组同时是窗口结束时刻新到旧
        return new RadarRecordOverview(
            RadarRecordStatistics.Summarize(records),
            [.. records.Where(record => record.Status != RadarRecordStatus.Pending).Take(RecentLimit)],
            [.. pending.Take(RecentLimit)],
            dueIndexes.Count - failures,
            failures);
    }

    protected override async Task InitializeDatabaseAsync()
    {
        await using var conn = await OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS radar_opportunities (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                opportunity_key TEXT NOT NULL,
                kind TEXT NOT NULL,
                symbol TEXT NOT NULL,
                structure TEXT NOT NULL,
                income_venue TEXT NOT NULL,
                income_contract TEXT NOT NULL,
                pay_venue TEXT,
                pay_contract TEXT,
                expected_gross_bps TEXT NOT NULL,
                cost_bps TEXT NOT NULL,
                created_at TEXT NOT NULL,
                status TEXT NOT NULL,
                realized_gross_bps TEXT,
                settlement_count INTEGER
            );
            CREATE INDEX IF NOT EXISTS idx_radar_opportunities_key ON radar_opportunities(opportunity_key, created_at);
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// 收取侧与支付侧的已结算费率同时取，任一侧失败都让这条记录保持待评估。
    /// 侧所在场所已不在比较范围（如已下线的 Bybit）时记 <see cref="RadarRecordStatus.NoData"/>：
    /// 该场所再也取不到数据，与"本次取数失败、下轮重试"必须可区分。
    /// </summary>
    private async Task<RadarRecordEvaluation> EvaluateAsync(RadarRecord record, CancellationToken cancellationToken)
    {
        if (!DerivativesVenues.IsSupported(record.IncomeLeg.Venue)
            || (record.PayLeg is { } unsupported && !DerivativesVenues.IsSupported(unsupported.Venue)))
        {
            return new RadarRecordEvaluation(RadarRecordStatus.NoData, RealizedGrossBps: null, SettlementCount: 0);
        }

        Task<IReadOnlyList<SettledFunding>> FetchAsync(OpportunityLeg leg) =>
            fundingSource.GetSettledFundingAsync(leg.Venue, leg.Contract, record.CreatedAt, record.WindowEnd, cancellationToken);

        var incomeTask = FetchAsync(record.IncomeLeg);
        var payTask = record.PayLeg is { } payLeg ? FetchAsync(payLeg) : null;
        await Task.WhenAll(incomeTask, payTask ?? Task.CompletedTask);
        return RadarRecordStatistics.Evaluate(record.CreatedAt, await incomeTask, payTask is null ? null : await payTask);
    }

    private static async Task<DateTimeOffset?> LatestCreatedAtAsync(
        SqliteConnection conn, SqliteTransaction transaction, string key, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT created_at FROM radar_opportunities WHERE opportunity_key = @key ORDER BY created_at DESC LIMIT 1";
        cmd.Parameters.AddWithValue("@key", key);
        return await cmd.ExecuteScalarAsync(cancellationToken) is string text ? ParseTime(text) : null;
    }

    private static async Task InsertAsync(
        SqliteConnection conn, SqliteTransaction transaction, ArbitrageOpportunity opportunity, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        var income = opportunity.IncomeLeg!;
        var expectedGrossBps = opportunity.Analysis.GrossBps * RadarRecordStatistics.EvaluationDays / ArbitrageCostModel.ReferenceHoldingDays;

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO radar_opportunities
                (opportunity_key, kind, symbol, structure, income_venue, income_contract, pay_venue, pay_contract,
                 expected_gross_bps, cost_bps, created_at, status)
            VALUES
                (@key, @kind, @symbol, @structure, @incomeVenue, @incomeContract, @payVenue, @payContract,
                 @expectedGrossBps, @costBps, @createdAt, @status)
            """;
        cmd.Parameters.AddWithValue("@key", opportunity.Key);
        cmd.Parameters.AddWithValue("@kind", opportunity.Kind.ToString());
        cmd.Parameters.AddWithValue("@symbol", opportunity.Symbol);
        cmd.Parameters.AddWithValue("@structure", opportunity.Structure);
        cmd.Parameters.AddWithValue("@incomeVenue", income.Venue);
        cmd.Parameters.AddWithValue("@incomeContract", income.Contract);
        cmd.Parameters.AddWithValue("@payVenue", (object?)opportunity.PayLeg?.Venue ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@payContract", (object?)opportunity.PayLeg?.Contract ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@expectedGrossBps", expectedGrossBps.ToString(CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@costBps", opportunity.Analysis.CostBps.ToString(CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@createdAt", createdAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@status", nameof(RadarRecordStatus.Pending));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SaveEvaluationAsync(
        SqliteConnection conn, long id, RadarRecordEvaluation evaluation, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE radar_opportunities SET status = @status, realized_gross_bps = @realized, settlement_count = @count WHERE id = @id";
        cmd.Parameters.AddWithValue("@status", evaluation.Status.ToString());
        cmd.Parameters.AddWithValue(
            "@realized", evaluation.RealizedGrossBps is { } realized ? realized.ToString(CultureInfo.InvariantCulture) : DBNull.Value);
        cmd.Parameters.AddWithValue("@count", evaluation.SettlementCount);
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>读出全部记录，最新的在前。</summary>
    private static async Task<List<RadarRecord>> LoadAllAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, opportunity_key, kind, symbol, structure, income_venue, income_contract, pay_venue, pay_contract,
                   expected_gross_bps, cost_bps, created_at, status, realized_gross_bps, settlement_count
            FROM radar_opportunities
            ORDER BY created_at DESC, id DESC
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        var records = new List<RadarRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(new RadarRecord(
                reader.GetInt64(0),
                reader.GetString(1),
                Enum.Parse<ArbitrageKind>(reader.GetString(2)),
                reader.GetString(3),
                reader.GetString(4),
                new OpportunityLeg(reader.GetString(5), reader.GetString(6)),
                reader.IsDBNull(7) ? null : new OpportunityLeg(reader.GetString(7), reader.GetString(8)),
                ParseDecimal(reader.GetString(9)),
                ParseDecimal(reader.GetString(10)),
                ParseTime(reader.GetString(11)),
                Enum.Parse<RadarRecordStatus>(reader.GetString(12)),
                reader.IsDBNull(13) ? null : ParseDecimal(reader.GetString(13)),
                reader.IsDBNull(14) ? null : reader.GetInt32(14)));
        }

        return records;
    }

    private static decimal ParseDecimal(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
