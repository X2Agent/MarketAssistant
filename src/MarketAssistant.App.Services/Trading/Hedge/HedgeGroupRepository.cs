using System.Globalization;
using MarketAssistant.Trading.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading.Hedge;

/// <summary>
/// 对冲组仓储（internal）：组与腿的持久化。组不带环境分区，腿自带 venue / mode。
/// 单条腿的更新只改成交摘要与状态，不动方向与环境；资金费聚合列由 <see cref="AddFundingAsync"/> 单独推进。
/// </summary>
internal sealed class HedgeGroupRepository(TradingSchemaInitializer schema, ILogger logger)
    : TradingRepositoryBase(schema, logger)
{
    private const string GroupColumns =
        "id, kind, base_asset, state, state_note, notional_usd, radar_record_key, radar_net_annualized_percent, " +
        "opened_at, closed_at, exit_reason, net_pnl_usd, net_annualized_percent";

    private const string LegColumns =
        "group_id, leg_index, venue, mode, symbol, open_side, target_quantity, filled_quantity, average_price, " +
        "close_price, fee, realized_pnl, funding_collected_usd, funding_settled_through, status";

    /// <summary>新建一组：组与全部腿在同一事务里落库，要么都在要么都不在。</summary>
    public async Task InsertAsync(HedgeGroup group, CancellationToken ct = default)
    {
        await EnsureInitializedAsync();
        await using var conn = await OpenConnectionAsync(ct);
        await using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO hedge_groups ({GroupColumns})
                VALUES (@id, @kind, @baseAsset, @state, @stateNote, @notional, @radarKey, @radarNet,
                        @openedAt, @closedAt, @exitReason, @netPnl, @netAnnualized)
                """;
            BindGroup(cmd, group);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        foreach (var leg in group.Legs)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO hedge_legs ({LegColumns})
                VALUES (@groupId, @legIndex, @venue, @mode, @symbol, @openSide, @targetQty, @filledQty, @avgPrice,
                        @closePrice, @fee, @realizedPnl, @funding, @fundingThrough, @status)
                """;
            cmd.Parameters.AddWithValue("@venue", (int)leg.Environment.Venue);
            cmd.Parameters.AddWithValue("@mode", (int)leg.Environment.Mode);
            cmd.Parameters.AddWithValue("@symbol", leg.Symbol);
            cmd.Parameters.AddWithValue("@openSide", (int)leg.OpenSide);
            BindLeg(cmd, leg);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>更新组的状态、原因与结算汇总。</summary>
    public async Task UpdateGroupAsync(HedgeGroup group, CancellationToken ct = default)
    {
        await EnsureInitializedAsync();
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE hedge_groups
            SET state = @state, state_note = @stateNote, closed_at = @closedAt, exit_reason = @exitReason,
                net_pnl_usd = @netPnl, net_annualized_percent = @netAnnualized
            WHERE id = @id
            """;
        cmd.Parameters.AddWithValue("@id", group.Id);
        cmd.Parameters.AddWithValue("@state", (int)group.State);
        cmd.Parameters.AddWithValue("@stateNote", (object?)group.StateNote ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@closedAt", group.ClosedAt is { } closedAt ? closedAt.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("@exitReason", (object?)group.ExitReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@netPnl", ToDbNullable(group.NetPnlUsd));
        cmd.Parameters.AddWithValue("@netAnnualized", ToDbNullable(group.NetAnnualizedPercent));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>更新一条腿的目标与成交摘要和状态。资金费聚合列不在这里改，避免与监控的累加互相覆盖。</summary>
    public async Task UpdateLegAsync(HedgeLeg leg, CancellationToken ct = default)
    {
        await EnsureInitializedAsync();
        await using var conn = await OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE hedge_legs
            SET target_quantity = @targetQty, filled_quantity = @filledQty, average_price = @avgPrice,
                close_price = @closePrice, fee = @fee, realized_pnl = @realizedPnl, status = @status
            WHERE group_id = @groupId AND leg_index = @legIndex
            """;
        cmd.Parameters.AddWithValue("@groupId", leg.GroupId);
        cmd.Parameters.AddWithValue("@legIndex", leg.Index);
        cmd.Parameters.AddWithValue("@targetQty", ToDb(leg.TargetQuantity));
        cmd.Parameters.AddWithValue("@filledQty", ToDb(leg.FilledQuantity));
        cmd.Parameters.AddWithValue("@avgPrice", ToDb(leg.AveragePrice));
        cmd.Parameters.AddWithValue("@closePrice", ToDbNullable(leg.ClosePrice));
        cmd.Parameters.AddWithValue("@fee", ToDb(leg.Fee));
        cmd.Parameters.AddWithValue("@realizedPnl", ToDb(leg.RealizedPnl));
        cmd.Parameters.AddWithValue("@status", (int)leg.Status);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 把一批资金费流水净额累加进腿并推进水位。读—改—写在同一事务内；
    /// 只有 <c>HedgeMonitor</c> 单循环调用，不存在并发累加。
    /// </summary>
    public async Task AddFundingAsync(
        string groupId, int legIndex, decimal amountUsd, DateTimeOffset settledThrough, CancellationToken ct = default)
    {
        await EnsureInitializedAsync();
        await using var conn = await OpenConnectionAsync(ct);
        await using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        decimal current;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT funding_collected_usd FROM hedge_legs WHERE group_id = @groupId AND leg_index = @legIndex";
            select.Parameters.AddWithValue("@groupId", groupId);
            select.Parameters.AddWithValue("@legIndex", legIndex);
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException($"对冲腿不存在：{groupId}#{legIndex}");
            current = ReadDecimal(reader, 0);
        }

        await using var update = conn.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE hedge_legs SET funding_collected_usd = @funding, funding_settled_through = @through
            WHERE group_id = @groupId AND leg_index = @legIndex
            """;
        update.Parameters.AddWithValue("@groupId", groupId);
        update.Parameters.AddWithValue("@legIndex", legIndex);
        update.Parameters.AddWithValue("@funding", ToDb(current + amountUsd));
        update.Parameters.AddWithValue("@through", settledThrough.ToString("O"));
        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<HedgeGroup?> GetAsync(string id, CancellationToken ct = default) =>
        (await QueryAsync("WHERE id = @id", cmd => cmd.Parameters.AddWithValue("@id", id), ct).ConfigureAwait(false))
        .FirstOrDefault();

    /// <summary>全部对冲组，最新的在前。</summary>
    public Task<List<HedgeGroup>> GetAllAsync(CancellationToken ct = default) =>
        QueryAsync(string.Empty, _ => { }, ct);

    /// <summary>处于指定状态的对冲组，最新的在前。</summary>
    public Task<List<HedgeGroup>> GetByStatesAsync(IReadOnlyList<HedgeState> states, CancellationToken ct = default)
    {
        var names = states.Select((_, index) => $"@s{index}").ToList();
        return QueryAsync($"WHERE state IN ({string.Join(", ", names)})", cmd =>
        {
            for (var index = 0; index < states.Count; index++)
                cmd.Parameters.AddWithValue(names[index], (int)states[index]);
        }, ct);
    }

    /// <summary>
    /// 某环境某合约上还没平掉的对冲腿（待开仓或持有，且所属的组尚未终结）所在的组；没有为 null。
    /// 开仓中、回滚中与孤腿都算：它们的腿在交易所里，或正在下单。
    /// </summary>
    public async Task<HedgeGroup?> FindByLiveLegAsync(TradingEnvironment environment, string symbol, CancellationToken ct = default) =>
        (await GetByStatesAsync(HedgeGroup.ActiveStates, ct).ConfigureAwait(false))
        .FirstOrDefault(group => group.Legs.Any(leg =>
            leg.Environment == environment
            && leg.Symbol.Equals(symbol, StringComparison.OrdinalIgnoreCase)
            && leg.Status is HedgeLegStatus.Pending or HedgeLegStatus.Open));

    private async Task<List<HedgeGroup>> QueryAsync(string whereClause, Action<SqliteCommand> bind, CancellationToken ct)
    {
        await EnsureInitializedAsync();
        await using var conn = await OpenConnectionAsync(ct);

        var groups = new List<HedgeGroup>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT {GroupColumns} FROM hedge_groups {whereClause} ORDER BY opened_at DESC";
            bind(cmd);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                groups.Add(ReadGroup(reader));
        }

        if (groups.Count == 0)
            return groups;

        var byId = groups.ToDictionary(group => group.Id, StringComparer.Ordinal);
        await using var legCmd = conn.CreateCommand();
        legCmd.CommandText =
            $"SELECT {LegColumns} FROM hedge_legs WHERE group_id IN (SELECT id FROM hedge_groups {whereClause}) " +
            "ORDER BY group_id, leg_index";
        bind(legCmd);
        await using var legReader = await legCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await legReader.ReadAsync(ct).ConfigureAwait(false))
        {
            var leg = ReadLeg(legReader);
            byId[leg.GroupId].Legs.Add(leg);
        }

        return groups;
    }

    private static void BindGroup(SqliteCommand cmd, HedgeGroup group)
    {
        cmd.Parameters.AddWithValue("@id", group.Id);
        cmd.Parameters.AddWithValue("@kind", (int)group.Kind);
        cmd.Parameters.AddWithValue("@baseAsset", group.BaseAsset);
        cmd.Parameters.AddWithValue("@state", (int)group.State);
        cmd.Parameters.AddWithValue("@stateNote", (object?)group.StateNote ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@notional", ToDb(group.NotionalUsd));
        cmd.Parameters.AddWithValue("@radarKey", (object?)group.RadarRecordKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@radarNet", ToDbNullable(group.RadarNetAnnualizedPercent));
        cmd.Parameters.AddWithValue("@openedAt", group.OpenedAt.ToString("O"));
        cmd.Parameters.AddWithValue("@closedAt", group.ClosedAt is { } closedAt ? closedAt.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("@exitReason", (object?)group.ExitReason ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@netPnl", ToDbNullable(group.NetPnlUsd));
        cmd.Parameters.AddWithValue("@netAnnualized", ToDbNullable(group.NetAnnualizedPercent));
    }

    private static void BindLeg(SqliteCommand cmd, HedgeLeg leg)
    {
        cmd.Parameters.AddWithValue("@groupId", leg.GroupId);
        cmd.Parameters.AddWithValue("@legIndex", leg.Index);
        cmd.Parameters.AddWithValue("@targetQty", ToDb(leg.TargetQuantity));
        cmd.Parameters.AddWithValue("@filledQty", ToDb(leg.FilledQuantity));
        cmd.Parameters.AddWithValue("@avgPrice", ToDb(leg.AveragePrice));
        cmd.Parameters.AddWithValue("@closePrice", ToDbNullable(leg.ClosePrice));
        cmd.Parameters.AddWithValue("@fee", ToDb(leg.Fee));
        cmd.Parameters.AddWithValue("@realizedPnl", ToDb(leg.RealizedPnl));
        cmd.Parameters.AddWithValue("@funding", ToDb(leg.FundingCollectedUsd));
        cmd.Parameters.AddWithValue("@fundingThrough",
            leg.FundingSettledThrough is { } through ? through.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("@status", (int)leg.Status);
    }

    private static HedgeGroup ReadGroup(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        Kind = (HedgeKind)reader.GetInt32(1),
        BaseAsset = reader.GetString(2),
        State = (HedgeState)reader.GetInt32(3),
        StateNote = reader.IsDBNull(4) ? null : reader.GetString(4),
        NotionalUsd = ReadDecimal(reader, 5),
        RadarRecordKey = reader.IsDBNull(6) ? null : reader.GetString(6),
        RadarNetAnnualizedPercent = reader.IsDBNull(7) ? null : ReadDecimal(reader, 7),
        OpenedAt = ParseTime(reader.GetString(8)),
        ClosedAt = reader.IsDBNull(9) ? null : ParseTime(reader.GetString(9)),
        ExitReason = reader.IsDBNull(10) ? null : reader.GetString(10),
        NetPnlUsd = reader.IsDBNull(11) ? null : ReadDecimal(reader, 11),
        NetAnnualizedPercent = reader.IsDBNull(12) ? null : ReadDecimal(reader, 12)
    };

    private static HedgeLeg ReadLeg(SqliteDataReader reader) => new()
    {
        GroupId = reader.GetString(0),
        Index = reader.GetInt32(1),
        Environment = new TradingEnvironment((TradingVenue)reader.GetInt32(2), (TradingMode)reader.GetInt32(3)),
        Symbol = reader.GetString(4),
        OpenSide = (OrderSide)reader.GetInt32(5),
        TargetQuantity = ReadDecimal(reader, 6),
        FilledQuantity = ReadDecimal(reader, 7),
        AveragePrice = ReadDecimal(reader, 8),
        ClosePrice = reader.IsDBNull(9) ? null : ReadDecimal(reader, 9),
        Fee = ReadDecimal(reader, 10),
        RealizedPnl = ReadDecimal(reader, 11),
        FundingCollectedUsd = ReadDecimal(reader, 12),
        FundingSettledThrough = reader.IsDBNull(13) ? null : ParseTime(reader.GetString(13)),
        Status = (HedgeLegStatus)reader.GetInt32(14)
    };

    private static DateTimeOffset ParseTime(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
