using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace MarketAssistant.DataProviders.Derivatives;

/// <summary>
/// OKX v5 公共行情客户端（免 Key）：USDT 本位永续的合约规格、持仓量、当期资金费率、标记价与已结算历史。
/// 只负责 HTTP 访问与解析；故障向外抛出，由上层按场所隔离。字段口径见本层 AGENTS.md。
/// </summary>
/// <remarks>
/// 批量能力不对称（实测 2026-12-01）：<c>instruments</c> / <c>open-interest</c> / <c>mark-price</c>
/// 都能一次取全市场，但 <c>funding-rate</c> 只接受单个 <c>instId</c>（传 <c>instType=SWAP</c> 返回 400 <c>50014</c>）。
/// 所以候选池由批量接口建立，当期费率只为候选逐个补齐。
/// </remarks>
public sealed class OkxClient(IHttpClientFactory httpClientFactory)
{
    private const string ClientName = "Okx";

    /// <summary><c>funding-rate-history</c> 单页返回条数的上限。</summary>
    private const int FundingHistoryPageSize = 100;

    /// <summary>合约不存在（参数里的 instId 无对应合约）。只有这个码视为"没有该合约"。</summary>
    private const string InstrumentNotFoundCode = "51001";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    /// <summary>全部 USDT 本位永续的合约规格（一次请求；<c>instType=SWAP</c> 同时返回币本位与 USDC 本位合约，只留 USDT 本位）。</summary>
    public async Task<List<OkxSwapInstrument>> GetSwapInstrumentsAsync(CancellationToken cancellationToken = default)
        => [.. EnsureSuccess(await GetAsync<OkxSwapInstrument>("api/v5/public/instruments?instType=SWAP", cancellationToken))
            .Where(instrument => DerivativeContractNames.IsOkxLinearSwap(instrument.InstrumentId))];

    /// <summary>全部 USDT 本位永续的持仓量（一次请求，`oiUsd` 已是单边名义美元；同样只留 USDT 本位）。</summary>
    public async Task<List<OkxOpenInterest>> GetOpenInterestAsync(CancellationToken cancellationToken = default)
        => [.. EnsureSuccess(await GetAsync<OkxOpenInterest>("api/v5/public/open-interest?instType=SWAP", cancellationToken))
            .Where(item => DerivativeContractNames.IsOkxLinearSwap(item.InstrumentId))];

    /// <summary>全部永续的标记价（一次请求）；合约名不带千倍前缀，价格即每 1 个币。</summary>
    public async Task<List<OkxMarkPrice>> GetMarkPricesAsync(CancellationToken cancellationToken = default)
        => EnsureSuccess(await GetAsync<OkxMarkPrice>("api/v5/public/mark-price?instType=SWAP", cancellationToken));

    /// <summary>
    /// 单个合约的当期资金费率与结算周期。合约不存在返回 null；其余错误码按故障抛出，
    /// 不与"没有该合约"混淆。
    /// </summary>
    public async Task<OkxFundingRate?> GetFundingRateAsync(string instrumentId, CancellationToken cancellationToken = default)
    {
        var response = await GetRawAsync<OkxFundingRate>(
            $"api/v5/public/funding-rate?instId={Uri.EscapeDataString(instrumentId)}", cancellationToken);

        return response.Code == InstrumentNotFoundCode ? null : EnsureSuccess(response).FirstOrDefault();
    }

    /// <summary>
    /// 合约已结算的资金费率，新到旧，单页最多 <see cref="FundingHistoryPageSize"/> 条。<paramref name="after"/> 是上一页最老一条的结算时刻（毫秒），
    /// 只返回比它更早的记录。调用方给出的合约来自已确认存在的行情，因此任何错误码都按故障抛出；
    /// 接口不保证窗口边界，按时间过滤由调用方负责。
    /// </summary>
    public async Task<List<OkxFundingHistoryRecord>> GetFundingHistoryAsync(
        string instrumentId, int limit = FundingHistoryPageSize, string? after = null, CancellationToken cancellationToken = default)
        => EnsureSuccess(await GetAsync<OkxFundingHistoryRecord>(
            $"api/v5/public/funding-rate-history?instId={Uri.EscapeDataString(instrumentId)}&limit={limit}"
            + (after is null ? string.Empty : $"&after={after}"),
            cancellationToken));

    /// <summary>
    /// 合约自 <paramref name="since"/> 起的已结算费率：按 <c>after</c> 逐页往回翻，直到翻过窗口起点或取完。
    /// 单页 100 条在 1 小时结算的合约上只覆盖约 4 天，一页取不满 7 天窗口；
    /// 历史本身只保留最近约 3 个月，起点早于保留期时返回里最早一条会晚于 <paramref name="since"/>，由调用方据此识别数据不全。
    /// </summary>
    public async Task<List<OkxFundingHistoryRecord>> GetFundingHistorySinceAsync(
        string instrumentId, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        var sinceMilliseconds = since.ToUnixTimeMilliseconds();
        var records = new List<OkxFundingHistoryRecord>();
        string? after = null;
        while (true)
        {
            var page = await GetFundingHistoryAsync(instrumentId, after: after, cancellationToken: cancellationToken);
            records.AddRange(page);
            if (page.Count < FundingHistoryPageSize)
                return records;

            var oldest = page.MinBy(record => long.Parse(record.FundingTime, CultureInfo.InvariantCulture))!;
            if (long.Parse(oldest.FundingTime, CultureInfo.InvariantCulture) <= sinceMilliseconds)
                return records;

            after = oldest.FundingTime;
        }
    }

    private Task<OkxResponse<TItem>> GetAsync<TItem>(string url, CancellationToken cancellationToken) =>
        GetRawAsync<TItem>(url, cancellationToken);

    private async Task<OkxResponse<TItem>> GetRawAsync<TItem>(string url, CancellationToken cancellationToken)
    {
        using var httpClient = httpClientFactory.CreateClient(ClientName);
        return (await httpClient.GetFromJsonAsync<OkxResponse<TItem>>(url, JsonOptions, cancellationToken))!;
    }

    private static List<TItem> EnsureSuccess<TItem>(OkxResponse<TItem> response) =>
        response.Code == "0"
            ? response.Data
            : throw new InvalidOperationException($"OKX 返回错误 {response.Code}: {response.Message}");
}
