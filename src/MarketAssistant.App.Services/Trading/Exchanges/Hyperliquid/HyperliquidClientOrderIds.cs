using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace MarketAssistant.Services.Trading.Exchanges.Hyperliquid;

/// <summary>
/// 应用 clientOrderId ↔ Hyperliquid cloid 的映射。
/// </summary>
/// <remarks>
/// Hyperliquid 的 cloid 必须是 128 位十六进制，装不下应用的 MA… / MC… 订单号，只能取哈希；
/// 哈希不可逆，而挂单与订单状态里只带 cloid（条件单对账靠前缀认领自己的单、撤销也靠它），
/// 所以下单前必须先落一行映射——先写后发，宁可多一行孤儿，也不能让已落地的订单认不出来。
/// 本表不设保留期：每笔订单一行、约 150 字节，体量远小于 trade_records，且删掉后挂单里的老订单就无法认领。
/// </remarks>
internal sealed class HyperliquidClientOrderIds(
    Func<CancellationToken, Task<SqliteConnection>> openConnectionAsync,
    string environmentKey)
{
    /// <summary>取 SHA-256 前 16 字节（128 位）：同一订单号永远得到同一个 cloid，下单与回查都可重现。</summary>
    public static string ToCloid(string clientOrderId) =>
        "0x" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(clientOrderId))[..16]);

    /// <summary>登记并返回 cloid（幂等）。必须在发出订单之前调用。</summary>
    public async Task<string> RememberAsync(string clientOrderId, CancellationToken cancellationToken)
    {
        var cloid = ToCloid(clientOrderId);

        await using var connection = await openConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO hyperliquid_cloids (environment, cloid, client_order_id, created_at)
            VALUES (@environment, @cloid, @clientOrderId, @createdAt)
            """;
        command.Parameters.AddWithValue("@environment", environmentKey);
        command.Parameters.AddWithValue("@cloid", cloid);
        command.Parameters.AddWithValue("@clientOrderId", clientOrderId);
        command.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return cloid;
    }

    /// <summary>把交易所返回的 cloid 还原成应用订单号；查不到的（外部下的单）不在结果里。</summary>
    public async Task<Dictionary<string, string>> ResolveAsync(
        IReadOnlyCollection<string> cloids,
        CancellationToken cancellationToken)
    {
        var parameterNames = cloids.Select((_, index) => $"@cloid{index}").ToList();

        await using var connection = await openConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT cloid, client_order_id FROM hyperliquid_cloids
            WHERE environment = @environment AND cloid IN ({string.Join(", ", parameterNames)})
            """;
        command.Parameters.AddWithValue("@environment", environmentKey);
        foreach (var (cloid, name) in cloids.Zip(parameterNames))
            command.Parameters.AddWithValue(name, cloid);

        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            resolved[reader.GetString(0)] = reader.GetString(1);

        return resolved;
    }
}
