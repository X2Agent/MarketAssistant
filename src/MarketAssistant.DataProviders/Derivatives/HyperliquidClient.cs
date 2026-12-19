using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;

namespace MarketAssistant.DataProviders.Derivatives;

/// <summary>
/// Hyperliquid 公共 /info 客户端（免 Key）：永续合约的当期资金费率（按小时）、持仓量与标记价。
/// 接口一次返回整张合约表（约 70 KB），短时缓存后按合约名取行；已下架的合约不进入结果。
/// 仅负责 HTTP 访问与解析；故障向外抛出，由上层按场所隔离。字段口径见本层 AGENTS.md。
/// </summary>
public sealed class HyperliquidClient(IHttpClientFactory httpClientFactory, IMemoryCache memoryCache)
{
    private const string ClientName = "Hyperliquid";
    private const string TableCacheKey = "Hyperliquid:perpContexts";

    private static readonly TimeSpan TableCacheDuration = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 按合约名取行（区分大小写，千倍合约为 kPEPE 形式）；合约不存在或已下架返回 null。
    /// </summary>
    public async Task<HyperliquidPerpContext?> GetPerpAsync(string name, CancellationToken cancellationToken = default) =>
        (await GetTableAsync(cancellationToken)).GetValueOrDefault(name);

    /// <summary>
    /// 读取合约自 start 起已结算的资金费率（旧→新，每小时一条）。合约名必须是 <see cref="GetPerpAsync"/> 已确认存在的名字：
    /// 未知合约名接口返回 500。
    /// </summary>
    public async Task<List<HyperliquidFundingRecord>> GetFundingHistoryAsync(
        string name, DateTimeOffset start, CancellationToken cancellationToken = default)
    {
        using var httpClient = httpClientFactory.CreateClient(ClientName);
        using var response = await httpClient.PostAsJsonAsync(
            "info", new { type = "fundingHistory", coin = name, startTime = start.ToUnixTimeMilliseconds() }, cancellationToken);
        response.EnsureSuccessStatusCode();

        var rows = (await response.Content.ReadFromJsonAsync<JsonArray>(cancellationToken))!;
        return [.. rows.Select(row => new HyperliquidFundingRecord(ReadDecimal(row!["fundingRate"]), row["time"]!.GetValue<long>()))];
    }

    /// <summary>
    /// 全部在列合约的持仓量名义值（USD），按**基础币种符号**归一（kPEPE → PEPE）。
    /// 供套利候选池一次取全市场用：与 OKX 的批量表求交集才能得到"两边都有合约"的币种。
    /// </summary>
    public async Task<Dictionary<string, decimal>> GetOpenInterestBySymbolAsync(CancellationToken cancellationToken = default)
    {
        var table = await GetTableAsync(cancellationToken);
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var context in table.Values)
        {
            var symbol = DerivativeContractNames.ToBaseSymbol(context.Name);
            if (symbol is null)
                continue;

            // 同一币种可能同时存在 BASE 与 kBASE 两个合约，取较大的那份持仓量
            var openInterestUsd = context.OpenInterestUsd;
            if (!result.TryGetValue(symbol, out var existing) || openInterestUsd > existing)
                result[symbol] = openInterestUsd;
        }

        return result;
    }

    private async Task<Dictionary<string, HyperliquidPerpContext>> GetTableAsync(CancellationToken cancellationToken) =>
        (await memoryCache.GetOrCreateAsync(TableCacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TableCacheDuration;

            using var httpClient = httpClientFactory.CreateClient(ClientName);
            using var response = await httpClient.PostAsJsonAsync("info", new { type = "metaAndAssetCtxs" }, cancellationToken);
            response.EnsureSuccessStatusCode();

            // 响应是 [ { universe: [合约元数据] }, [与 universe 同序的实时指标] ] 的异构数组
            var root = (await response.Content.ReadFromJsonAsync<JsonArray>(cancellationToken))!;
            var universe = root[0]!["universe"]!.AsArray();
            var contexts = root[1]!.AsArray();

            var table = new Dictionary<string, HyperliquidPerpContext>(StringComparer.Ordinal);
            for (var index = 0; index < universe.Count; index++)
            {
                var meta = universe[index]!;
                if (meta["isDelisted"]?.GetValue<bool>() == true)
                    continue;

                var name = meta["name"]!.GetValue<string>();
                var context = contexts[index]!;
                table[name] = new HyperliquidPerpContext(
                    name,
                    ReadDecimal(context["funding"]),
                    ReadDecimal(context["openInterest"]),
                    ReadDecimal(context["markPx"]));
            }

            return table;
        }))!;

    /// <summary>接口的数值是文本；用 <see cref="NumberStyles.Float"/> 同时接受科学计数法，极小的费率不会因格式而整张表读取失败。</summary>
    private static decimal ReadDecimal(JsonNode? node) =>
        decimal.Parse(node!.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture);
}
