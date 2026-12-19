using System.Globalization;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Charts.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.PriceAlert;

/// <summary>
/// <see cref="PriceAlertService"/> 的持久化部分：建表与旧库迁移、一次性规则停用落库、启动时加载规则。
/// </summary>
public sealed partial class PriceAlertService
{
    protected override async Task InitializeDatabaseAsync()
    {
        await using var conn = await OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS price_alert_rules (
                id TEXT PRIMARY KEY,
                asset_code TEXT NOT NULL,
                asset_name TEXT NOT NULL,
                market_type INTEGER NOT NULL,
                condition INTEGER NOT NULL,
                target_price REAL NOT NULL,
                is_one_time INTEGER NOT NULL DEFAULT 0,
                triggered INTEGER NOT NULL DEFAULT 0,
                enabled INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL,
                max_trigger_count INTEGER NOT NULL DEFAULT 0,
                confirm_ticks INTEGER NOT NULL DEFAULT 0,
                confirm_seconds INTEGER NOT NULL DEFAULT 0,
                cooldown_minutes INTEGER NOT NULL DEFAULT 0,
                trading_impact INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_alert_mt ON price_alert_rules(market_type);
            CREATE INDEX IF NOT EXISTS idx_alert_enabled ON price_alert_rules(enabled, market_type);
            """;
        await cmd.ExecuteNonQueryAsync();

        // 兼容旧库：早期版本没有 is_one_time 列，此处补齐，旧规则默认按持续告警处理
        await using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = "PRAGMA table_info(price_alert_rules)";
        await using var reader = await checkCmd.ExecuteReaderAsync();
        var hasOneTimeColumn = false;
        while (await reader.ReadAsync())
        {
            if (string.Equals(reader.GetString(1), "is_one_time", StringComparison.OrdinalIgnoreCase))
            {
                hasOneTimeColumn = true;
                break;
            }
        }

        if (!hasOneTimeColumn)
        {
            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE price_alert_rules ADD COLUMN is_one_time INTEGER NOT NULL DEFAULT 0";
            await alterCmd.ExecuteNonQueryAsync();
        }

        // 新增列迁移：max_trigger_count / confirm_ticks / confirm_seconds / cooldown_minutes / trading_impact
        // 规则作用域（单标的/自选股批量）与指标规则所用 K 线周期
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var columnsCmd = conn.CreateCommand();
        columnsCmd.CommandText = "PRAGMA table_info(price_alert_rules)";
        await using (var columnsReader = await columnsCmd.ExecuteReaderAsync())
        {
            while (await columnsReader.ReadAsync())
                existingColumns.Add(columnsReader.GetString(1));
        }

        var migrations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["max_trigger_count"] = "ALTER TABLE price_alert_rules ADD COLUMN max_trigger_count INTEGER NOT NULL DEFAULT 0",
            ["confirm_ticks"] = "ALTER TABLE price_alert_rules ADD COLUMN confirm_ticks INTEGER NOT NULL DEFAULT 0",
            ["confirm_seconds"] = "ALTER TABLE price_alert_rules ADD COLUMN confirm_seconds INTEGER NOT NULL DEFAULT 0",
            ["cooldown_minutes"] = "ALTER TABLE price_alert_rules ADD COLUMN cooldown_minutes INTEGER NOT NULL DEFAULT 0",
            ["trading_impact"] = "ALTER TABLE price_alert_rules ADD COLUMN trading_impact INTEGER NOT NULL DEFAULT 0",
            ["scope"] = "ALTER TABLE price_alert_rules ADD COLUMN scope INTEGER NOT NULL DEFAULT 0",
            ["kline_type"] = "ALTER TABLE price_alert_rules ADD COLUMN kline_type INTEGER NOT NULL DEFAULT 2"
        };

        foreach (var (column, alterSql) in migrations)
        {
            if (existingColumns.Contains(column))
                continue;

            await using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = alterSql;
            await alterCmd.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    /// 一次性告警触发后持久化停用状态，避免应用重启后规则再次生效。
    /// </summary>
    private async Task PersistRuleDisabledAsync(string ruleId)
    {
        try
        {
            await EnsureInitializedAsync(InitializeDatabaseAsync);
            await using var conn = await OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE price_alert_rules SET enabled = 0, triggered = 1 WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", ruleId);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "持久化一次性预警停用状态失败: {RuleId}", ruleId);
        }
    }

    private async Task LoadRulesAsync(CancellationToken cancellationToken = default)
    {
        // 加载失败向上传播：由 App 启动路径统一记录并通知用户，不得清空规则伪装成「零条规则」
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, asset_code, asset_name, market_type, condition, target_price, is_one_time, triggered, enabled, created_at, max_trigger_count, confirm_ticks, confirm_seconds, cooldown_minutes, trading_impact, scope, kline_type
            FROM price_alert_rules
            """;

        var allRules = new List<PriceAlertRule>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            allRules.Add(new PriceAlertRule
            {
                Id = reader.GetString(0),
                AssetCode = reader.GetString(1),
                AssetName = reader.GetString(2),
                MarketType = (MarketType)reader.GetInt32(3),
                Condition = (AlertCondition)reader.GetInt32(4),
                TargetPrice = (decimal)reader.GetDouble(5),
                IsOneTime = reader.GetInt32(6) != 0,
                Triggered = false,
                Enabled = reader.GetInt32(8) != 0,
                CreatedAt = DateTime.Parse(reader.GetString(9), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                MaxTriggerCount = reader.GetInt32(10),
                ConfirmTicks = reader.GetInt32(11),
                ConfirmSeconds = reader.GetInt32(12),
                CooldownMinutes = reader.GetInt32(13),
                TradingImpact = (AlertTradingImpact)reader.GetInt32(14),
                Scope = (AlertScope)reader.GetInt32(15),
                KLineType = (KLineType)reader.GetInt32(16)
            });
        }

        lock (_syncRoot)
        {
            _rules = allRules;
        }
    }
}
