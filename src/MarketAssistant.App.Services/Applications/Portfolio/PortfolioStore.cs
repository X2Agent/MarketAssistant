using MarketAssistant.DataProviders.Web3;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Portfolio;

/// <summary>监控地址记录。</summary>
public sealed record WatchAddressEntry(long Id, WalletAddress Address, string? Label)
{
    /// <summary>来源与告警里的名称：缩写地址，有标签时附上标签。</summary>
    public string DisplayName => Label is { } label ? $"{Address.DisplayName} · {label}" : Address.DisplayName;
}

/// <summary>
/// 资产总览的本地存储：监控地址表，在统一的 market.db 里。
/// 入参已由 <see cref="PortfolioService"/> 在录入入口校验并规范化，这里只负责读写；地址不是密钥，不加密。
/// </summary>
public sealed class PortfolioStore(ILogger<PortfolioStore> logger, string? dbPath = null) : SqliteServiceBase(logger, dbPath)
{
    protected override async Task InitializeDatabaseAsync()
    {
        await using var conn = await OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS watch_addresses (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                chain TEXT NOT NULL,
                address TEXT NOT NULL,
                label TEXT,
                created_at TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS idx_watch_addresses_chain_address ON watch_addresses(chain, address);
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>新增监控地址；同一链上的同一地址已存在时抛 <see cref="FriendlyException"/>。</summary>
    public async Task<WatchAddressEntry> AddWatchAddressAsync(
        WalletAddress address, string? label, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO watch_addresses (chain, address, label, created_at)
            VALUES (@chain, @address, @label, @createdAt)
            RETURNING id
            """;
        cmd.Parameters.AddWithValue("@chain", address.Chain);
        cmd.Parameters.AddWithValue("@address", address.Address);
        cmd.Parameters.AddWithValue("@label", (object?)label ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("O"));

        var id = await cmd.ExecuteScalarAsync(cancellationToken) as long?
            ?? throw new FriendlyException("该地址已在监控列表中");
        return new WatchAddressEntry(id, address, label);
    }

    public async Task RemoveWatchAddressAsync(long id, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM watch_addresses WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<List<WatchAddressEntry>> GetWatchAddressesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(InitializeDatabaseAsync);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, chain, address, label FROM watch_addresses ORDER BY id";

        var entries = new List<WatchAddressEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new WatchAddressEntry(
                reader.GetInt64(0),
                new WalletAddress(reader.GetString(1), reader.GetString(2)),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return entries;
    }
}
