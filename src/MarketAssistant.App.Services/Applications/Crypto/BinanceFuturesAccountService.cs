using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Crypto;

/// <summary>
/// 币安 U 本位合约账户服务（实盘/Testnet 共用，通过 httpClientName 与 label 参数化）。
/// 端点：/fapi/v2/account、/fapi/v1/order、/fapi/v1/openOrders、/fapi/v2/positionRisk
/// API文档：https://developers.binance.com/docs/derivatives/usds-margined-futures/general-info
/// </summary>
public sealed partial class BinanceFuturesAccountService(
    IHttpClientFactory httpClientFactory,
    ILogger<BinanceFuturesAccountService> logger,
    IBinanceAuthService authService,
    string httpClientName,
    string label) : BinanceAccountServiceBase(httpClientFactory, logger, authService, httpClientName, label)
{
    protected override string AccountEndpoint => "/fapi/v2/account";
    protected override string OrderEndpoint => "/fapi/v1/order";
    protected override string OpenOrdersEndpoint => "/fapi/v1/openOrders";
    protected override string ExchangeInfoEndpoint => "/fapi/v1/exchangeInfo";
    protected override bool IsFuturesApi => true;

    /// <summary>
    /// 合约下单附加 positionSide（单向模式 BOTH / 双向模式 LONG/SHORT）。
    /// </summary>
    protected override void AppendPlaceOrderParameters(Dictionary<string, string> parameters, string? positionSide)
    {
        if (!string.IsNullOrEmpty(positionSide))
            parameters["positionSide"] = positionSide.ToUpperInvariant();
    }

    /// <summary>
    /// 解析合约账户响应：将合约资产结构映射为统一的 <see cref="BinanceAccountInfo"/>。
    /// Free = 可用余额，Locked = 钱包余额 - 可用余额。
    /// </summary>
    protected override async Task<BinanceAccountInfo> ParseAccountInfoAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var futuresAccount = await content.ReadFromJsonAsync<BinanceFuturesAccountResponse>(cancellationToken)
            ?? throw new FriendlyException($"解析{Label}合约账户信息失败");

        return new BinanceAccountInfo
        {
            CanTrade = futuresAccount.CanTrade,
            Balances = [.. futuresAccount.Assets
                .Where(a => decimal.TryParse(a.WalletBalance, NumberStyles.Number, CultureInfo.InvariantCulture, out _) &&
                            decimal.Parse(a.WalletBalance, NumberStyles.Number, CultureInfo.InvariantCulture) != 0)
                .Select(a =>
                {
                    var wallet = decimal.Parse(a.WalletBalance, NumberStyles.Number, CultureInfo.InvariantCulture);
                    var available = decimal.Parse(a.AvailableBalance, NumberStyles.Number, CultureInfo.InvariantCulture);
                    return new BinanceBalance
                    {
                        Asset = a.Asset,
                        Free = a.AvailableBalance,
                        Locked = (wallet - available).ToString("F8", CultureInfo.InvariantCulture)
                    };
                })]
        };
    }

    protected override async Task<BinanceOrderResponse> ParseOrderResponseAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var futuresOrder = await content.ReadFromJsonAsync<BinanceFuturesOrderResponse>(cancellationToken)
            ?? throw new FriendlyException($"解析{Label}合约订单响应失败");
        return MapFuturesOrderResponse(futuresOrder);
    }

    protected override async Task<List<BinanceOrderResponse>> ParseOrderListResponseAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var futuresOrders = await content.ReadFromJsonAsync<List<BinanceFuturesOrderResponse>>(cancellationToken) ?? [];
        return [.. futuresOrders.Select(MapFuturesOrderResponse)];
    }

    /// <summary>
    /// 查询当前合约持仓信息（含方向、未实现盈亏、杠杆、保证金模式）。
    /// 端点：GET /fapi/v2/positionRisk
    /// </summary>
    internal async Task<List<BinanceFuturesPositionRisk>> GetPositionInfoAsync(string? symbol = null, CancellationToken cancellationToken = default)
    {
        return await ExecuteWithFriendlyErrorsAsync("查询合约持仓", async () =>
        {
            var queryString = string.IsNullOrEmpty(symbol) ? "" : $"symbol={symbol.ToUpperInvariant()}";
            var signedQuery = await AuthService.SignQueryStringAsync(queryString, cancellationToken);
            var url = $"/fapi/v2/positionRisk?{signedQuery}";

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            AuthService.AddAuthHeaders(request);

            using var httpClient = HttpClientFactory.CreateClient(HttpClientName);
            var response = await httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessWithBinanceErrorAsync(response, $"{Label}查询合约持仓", cancellationToken);

            return await response.Content.ReadFromJsonAsync<List<BinanceFuturesPositionRisk>>(cancellationToken) ?? [];
        });
    }

    /// <summary>
    /// 查询某合约自 <paramref name="since"/> 起的资金费流水（收取为正、支付为负）。
    /// 端点：GET /fapi/v1/income?incomeType=FUNDING_FEE，结果按时间升序，单次最多 1000 条（单合约约 330 天的量），
    /// 币安只保留最近 3 个月，所以对冲组必须在持有期间逐期累加，不能事后补算。
    /// </summary>
    internal async Task<List<BinanceFuturesIncome>> GetFundingIncomeAsync(
        string symbol, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        return await ExecuteWithFriendlyErrorsAsync("查询资金费流水", async () =>
        {
            var queryString =
                $"symbol={symbol.ToUpperInvariant()}&incomeType=FUNDING_FEE&startTime={since.ToUnixTimeMilliseconds()}&limit=1000";
            var signedQuery = await AuthService.SignQueryStringAsync(queryString, cancellationToken);

            var request = new HttpRequestMessage(HttpMethod.Get, $"/fapi/v1/income?{signedQuery}");
            AuthService.AddAuthHeaders(request);

            using var httpClient = HttpClientFactory.CreateClient(HttpClientName);
            var response = await httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessWithBinanceErrorAsync(response, $"{Label}查询资金费流水", cancellationToken);

            return await response.Content.ReadFromJsonAsync<List<BinanceFuturesIncome>>(cancellationToken) ?? [];
        });
    }

    /// <summary>
    /// 设置合约杠杆倍数。
    /// 端点：POST /fapi/v1/leverage
    /// 合约交易前必须设置杠杆，否则使用默认值（通常 20x），有强平风险。
    /// </summary>
    internal async Task SetLeverageAsync(string symbol, int leverage, CancellationToken cancellationToken = default)
    {
        await ExecuteWithFriendlyErrorsAsync("设置合约杠杆", async () =>
        {
            var queryString = $"symbol={symbol.ToUpperInvariant()}&leverage={leverage}";
            var signedQuery = await AuthService.SignQueryStringAsync(queryString, cancellationToken);
            var url = $"/fapi/v1/leverage?{signedQuery}";

            var request = new HttpRequestMessage(HttpMethod.Post, url);
            AuthService.AddAuthHeaders(request);

            using var httpClient = HttpClientFactory.CreateClient(HttpClientName);
            var response = await httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessWithBinanceErrorAsync(response, $"{Label}设置合约杠杆", cancellationToken);
        });
    }


    /// <summary>
    /// 将合约订单响应映射为统一的 BinanceOrderResponse。
    /// 合约 cumQuote 字段对应现货 cummulativeQuoteQty，avgPrice 字段对应成交均价。
    /// </summary>
    private static BinanceOrderResponse MapFuturesOrderResponse(BinanceFuturesOrderResponse futures)
    {
        return new BinanceOrderResponse
        {
            Symbol = futures.Symbol,
            OrderId = futures.OrderId,
            ClientOrderId = futures.ClientOrderId,
            Price = futures.Price,
            AvgPrice = futures.AvgPrice,
            OrigQty = futures.OrigQty,
            ExecutedQty = futures.ExecutedQty,
            CummulativeQuoteQty = futures.CumQuote,
            Status = futures.Status,
            TimeInForce = futures.TimeInForce,
            Type = futures.Type,
            Side = futures.Side,
            Fills = [] // 合约下单响应不含 fills 数组
        };
    }
}

#region 合约响应模型

/// <summary>
/// 币安合约账户响应（/fapi/v2/account）
/// </summary>
internal sealed class BinanceFuturesAccountResponse
{
    public bool CanTrade { get; set; }
    public bool CanDeposit { get; set; }
    public bool CanWithdraw { get; set; }
    public long UpdateTime { get; set; }
    public List<BinanceFuturesAsset> Assets { get; set; } = [];
}

internal sealed class BinanceFuturesAsset
{
    public string Asset { get; set; } = string.Empty;
    public string WalletBalance { get; set; } = string.Empty;
    public string MarginBalance { get; set; } = string.Empty;
    public string AvailableBalance { get; set; } = string.Empty;
    public string UnrealizedProfit { get; set; } = string.Empty;
}

/// <summary>
/// 币安合约订单响应（/fapi/v1/order）
/// 注意：合约字段 cumQuote 对应现货 cummulativeQuoteQty
/// </summary>
internal sealed class BinanceFuturesOrderResponse
{
    public string Symbol { get; set; } = string.Empty;
    public long OrderId { get; set; }
    public string ClientOrderId { get; set; } = string.Empty;
    public string Price { get; set; } = string.Empty;

    [JsonPropertyName("avgPrice")]
    public string AvgPrice { get; set; } = string.Empty;

    public string OrigQty { get; set; } = string.Empty;
    public string ExecutedQty { get; set; } = string.Empty;

    [JsonPropertyName("cumQuote")]
    public string CumQuote { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;
    public string TimeInForce { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Side { get; set; } = string.Empty;

    [JsonPropertyName("positionSide")]
    public string PositionSide { get; set; } = string.Empty;

    public long UpdateTime { get; set; }
}

/// <summary>
/// 币安合约持仓信息（/fapi/v2/positionRisk）
/// </summary>
internal sealed class BinanceFuturesPositionRisk
{
    public string Symbol { get; set; } = string.Empty;
    public string PositionAmt { get; set; } = string.Empty;
    public string EntryPrice { get; set; } = string.Empty;
    public string MarkPrice { get; set; } = string.Empty;
    public string UnRealizedProfit { get; set; } = string.Empty;
    public string LiquidationPrice { get; set; } = string.Empty;
    public string Leverage { get; set; } = string.Empty;
    public string MaxNotionalValue { get; set; } = string.Empty;

    [JsonPropertyName("marginType")]
    public string MarginType { get; set; } = string.Empty;

    public string IsolatedMargin { get; set; } = string.Empty;

    [JsonPropertyName("positionSide")]
    public string PositionSide { get; set; } = string.Empty;

    public long UpdateTime { get; set; }
}

/// <summary>
/// 币安合约收益流水（/fapi/v1/income）：这里只取资金费（FUNDING_FEE），收取为正、支付为负。
/// </summary>
internal sealed class BinanceFuturesIncome
{
    public string Symbol { get; set; } = string.Empty;

    /// <summary>金额，USDT 本位合约以 USDT 计。</summary>
    public string Income { get; set; } = string.Empty;

    /// <summary>结算时间（毫秒时间戳）。</summary>
    public long Time { get; set; }
}

#endregion
