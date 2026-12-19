using System.Globalization;
using CryptoExchange.Net.Web3;
using HyperLiquid.Net;
using HyperLiquid.Net.Clients;
using HyperLiquid.Net.Objects.Models;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using HlMarginType = HyperLiquid.Net.Enums.MarginType;
using HlSymbolType = HyperLiquid.Net.Enums.SymbolType;

namespace MarketAssistant.Services.Trading.Exchanges.Hyperliquid;

/// <summary>
/// Hyperliquid 永续合约客户端：主网（<see cref="TradingMode.LiveFutures"/>）与测试网（<see cref="TradingMode.FuturesTestnet"/>）
/// 各一个实例，除网络与凭证分区外完全同构（docs/trading.md）。
/// </summary>
/// <remarks>
/// <para>
/// 与币安合约同构（单向持仓，<c>PositionSide</c> 恒为 BOTH），因此执行链不需要为它改动；
/// 凭证是「主账户地址 + Agent 钱包私钥」：Agent 只能签名下单 / 撤单 / 设杠杆，不能提现或转账，
/// 查询账户数据必须传主账户地址。凭证在每次调用时读取，构造本对象不触碰网络与系统钥匙串。
/// </para>
/// <para>
/// 口径约定（适配器负责归一，使对账与风控零改动）：永续以 USDC 结算，余额、盈亏与手续费按 1:1 标注为 USDT；
/// 订单状态沿用币安词汇；<c>OrderId</c> 是十进制 oid；失败的异常形状见 <see cref="HyperliquidSdk"/>。
/// </para>
/// </remarks>
internal sealed partial class HyperliquidExchangeClient(
    HyperLiquidRestClient client,
    TradingMode mode,
    IHyperliquidCredentialStore credentialStore,
    HyperliquidMarkets markets,
    HyperliquidClientOrderIds clientOrderIds) : IExchangeClient, IInstrumentRules, IFundingIncomeSource, IExchangeInstruments
{
    /// <summary>Hyperliquid 的最小订单价值（USDC），低于它的订单会被交易所拒绝。</summary>
    private const decimal MinOrderValueUsd = 10m;

    /// <summary>用户资金费流水单次最多返回的条数；满页说明后面可能还有。</summary>
    private const int FundingPageSize = 500;

    private HyperliquidCredential? _appliedCredential;

    public string ExchangeName => mode == TradingMode.LiveFutures ? "Hyperliquid 主网" : "Hyperliquid 测试网";

    public bool IsFutures => true;

    public async Task<IReadOnlyList<string>> GetTradableSymbolsAsync(CancellationToken ct = default) =>
        [.. (await markets.GetTradableCoinsAsync(ct).ConfigureAwait(false)).Select(HyperliquidMarkets.ToInstrumentSymbol)];

    /// <summary>数量步长由合约的 szDecimals 决定（小数位数 → 10 的负幂）；经过标的白名单校验，同名不同物的合约会在这里被拒。</summary>
    public async Task<InstrumentRules> GetInstrumentRulesAsync(string instrumentSymbol, CancellationToken ct)
    {
        var market = await markets.ResolveAsync(instrumentSymbol, reduceOnly: false, ct).ConfigureAwait(false);
        var step = new decimal(1, 0, 0, false, (byte)market.QuantityDecimals);
        return new InstrumentRules(step, step, MinOrderValueUsd);
    }

    /// <summary>
    /// 该合约自 <paramref name="since"/> 起实际收付的资金费：用户资金费流水（userFunding）按时间升序、单次最多 500 条，
    /// 含账户全部币种，所以要翻页到取完再按币种筛——只取首页的话，别的币种占满首页时这条腿的资金费永远取不到、水位也推不动。
    /// 金额是 USDC，按 1:1 记为 USDT，收取为正。
    /// </summary>
    public async Task<IReadOnlyList<FundingPayment>> GetFundingIncomeAsync(
        string instrumentSymbol, DateTimeOffset since, CancellationToken ct)
    {
        var address = Authenticate();
        var coin = HyperliquidMarkets.ToCoin(instrumentSymbol);
        var payments = new Dictionary<DateTimeOffset, FundingPayment>();
        var start = since.UtcDateTime;

        while (true)
        {
            var page = (await client.FuturesApi.Account
                    .GetFundingHistoryAsync(start, address: address, ct: ct).ConfigureAwait(false))
                .Unwrap("查询资金费流水");

            foreach (var entry in page.Where(entry => entry.Data.Symbol.Equals(coin, StringComparison.OrdinalIgnoreCase)))
            {
                var settledAt = new DateTimeOffset(DateTime.SpecifyKind(entry.Timestamp, DateTimeKind.Utc));
                payments[settledAt] = new FundingPayment(settledAt, entry.Data.Usdc);
            }

            if (page.Length < FundingPageSize)
                return [.. payments.Values.OrderBy(payment => payment.SettledAt)];

            // 下一页从本页最后一条的时间（含）起：同一时刻所有币种一起结算，+1 会漏掉该时刻没排进本页的币种；重复的按结算时间去重。
            // 满页且最后一条时间没有前进时起点无法再移动：与其无限循环或静默返回不完整的流水，明确失败
            var next = page.Max(entry => entry.Timestamp);
            if (next == start)
                throw new FriendlyException("查询 Hyperliquid 资金费流水时无法继续翻页：同一时间戳的流水超过单页容量");
            start = DateTime.SpecifyKind(next, DateTimeKind.Utc);
        }
    }

    /// <summary>Hyperliquid 没有交易所侧追踪止损；调用方必须在创建与下单两侧都拒绝。</summary>
    public bool SupportsTrailingStop => false;

    public async Task<ExchangeAccountInfo> GetAccountInfoAsync(CancellationToken ct = default)
    {
        var address = Authenticate();
        var account = (await client.FuturesApi.Account.GetAccountInfoAsync(address, ct: ct).ConfigureAwait(false))
            .Unwrap("查询账户");
        var abstraction = (await client.FuturesApi.Account.GetUserAbstractionStateAsync(address, ct).ConfigureAwait(false))
            .Unwrap("查询账户模式");

        // 口径对齐币安合约适配器：钱包余额不含未实现盈亏；Free = 可提取，Locked = 钱包余额 − 可提取
        var unrealizedPnl = account.Positions.Sum(position => position.Position.UnrealizedPnl ?? 0);
        var walletBalance = account.MarginSummary.AccountValue - unrealizedPnl;
        return new ExchangeAccountInfo
        {
            CanTrade = HyperliquidSdk.IsTradable(abstraction),
            Balances =
            [
                new ExchangeBalance
                {
                    Asset = HyperliquidMarkets.QuoteAsset,
                    Free = account.Withdrawable,
                    Locked = walletBalance - account.Withdrawable
                }
            ]
        };
    }

    public async Task<List<ExchangePosition>> GetPositionsAsync(string? instrumentSymbol = null, CancellationToken ct = default)
    {
        var address = Authenticate();
        var account = (await client.FuturesApi.Account.GetAccountInfoAsync(address, ct: ct).ConfigureAwait(false))
            .Unwrap("查询持仓");

        return
        [
            .. account.Positions
                .Select(position => position.Position)
                .Where(position => instrumentSymbol is null
                    || HyperliquidMarkets.ToInstrumentSymbol(position.Symbol).Equals(instrumentSymbol, StringComparison.OrdinalIgnoreCase))
                .Select(MapPosition)
        ];
    }

    public async Task<List<ExchangeOrderResult>> GetOpenOrdersAsync(string? instrumentSymbol = null, CancellationToken ct = default)
    {
        var address = Authenticate();
        var coin = instrumentSymbol is null ? null : HyperliquidMarkets.ToCoin(instrumentSymbol);
        var orders = (await client.FuturesApi.Trading.GetOpenOrdersExtendedAsync(address, ct: ct).ConfigureAwait(false))
            .Unwrap("查询挂单")
            .Where(order => order.SymbolType == HlSymbolType.Futures && (coin is null || order.ExchangeSymbol == coin))
            .ToList();

        var clientOrderIdByCloid = await clientOrderIds
            .ResolveAsync([.. orders.Select(order => order.ClientOrderId).OfType<string>()], ct)
            .ConfigureAwait(false);

        return
        [
            .. orders.Select(order =>
            {
                var executedQuantity = order.Quantity - order.QuantityRemaining;
                return MapOrder(
                    order,
                    executedQuantity > 0 ? "PARTIALLY_FILLED" : "NEW",
                    order.ClientOrderId is { } cloid ? clientOrderIdByCloid.GetValueOrDefault(cloid, string.Empty) : string.Empty,
                    fills: []);
            })
        ];
    }

    public Task<ExchangeOrderResult> GetOrderAsync(string instrumentSymbol, string orderId, CancellationToken ct = default) =>
        QueryOrderAsync(orderId: ParseOrderId(orderId), cloid: null, ct);

    /// <summary>cloid 由订单号确定性推出，回查不需要查表；交易所查无此单时抛 <see cref="FriendlyException"/>（状态未知，不得据此重发）。</summary>
    public Task<ExchangeOrderResult> GetOrderByClientOrderIdAsync(string instrumentSymbol, string clientOrderId, CancellationToken ct = default) =>
        QueryOrderAsync(orderId: null, cloid: HyperliquidClientOrderIds.ToCloid(clientOrderId), ct);

    /// <summary>撤单后回查真实终态：超时服务据此对账（撤单前可能已部分成交）。撤单不过白名单——任何已有挂单都必须撤得掉。</summary>
    public async Task<ExchangeOrderResult> CancelOrderAsync(string instrumentSymbol, string orderId, CancellationToken ct = default)
    {
        Authenticate();
        var id = ParseOrderId(orderId);
        (await client.FuturesApi.Trading.CancelOrderAsync(HyperliquidMarkets.ToCoin(instrumentSymbol), id, ct: ct).ConfigureAwait(false))
            .Verify("撤单");

        return await QueryOrderAsync(id, cloid: null, ct).ConfigureAwait(false);
    }

    public async Task SetLeverageAsync(string instrumentSymbol, int leverage, CancellationToken ct = default)
    {
        Authenticate();
        var market = await markets.ResolveAsync(instrumentSymbol, reduceOnly: false, ct).ConfigureAwait(false);

        // 各币种杠杆上限不同：取较小者，宁可低杠杆也不超出用户配置；统一逐项保证金
        (await client.FuturesApi.Trading.SetLeverageAsync(
                market.Coin, Math.Min(leverage, market.MaxLeverage), HlMarginType.Isolated, ct: ct).ConfigureAwait(false))
            .Verify("设置杠杆");
    }

    public Task<IReadOnlyList<ExchangeOrderResult>> PlaceSpotOcoAsync(
        string instrumentSymbol, OrderSide side, decimal quantity,
        string? stopClientOrderId, decimal stopPrice,
        string? takeProfitClientOrderId, decimal takeProfitPrice,
        CancellationToken ct = default) =>
        throw new NotSupportedException("Hyperliquid 只有合约；调用方只在非合约时才会走现货 OCO");

    /// <summary>读取最新凭证并在变更时换到 SDK 客户端上（保存凭证后无需重建客户端）；返回主账户地址。</summary>
    private string Authenticate()
    {
        var credential = credentialStore.Load(mode)
            ?? throw new FriendlyException($"尚未配置 {ExchangeName} 的 Agent 钱包，请先在「交易所接入」页保存主账户地址与 Agent 私钥");

        if (credential != _appliedCredential)
        {
            client.SetApiCredentials(new HyperLiquidCredentials(new HyperLiquidCredential(
                EthKey.FromPublicAddress(credential.AccountAddress),
                EthKey.FromPrivateKey(credential.AgentPrivateKey))));
            _appliedCredential = credential;
        }

        return credential.AccountAddress;
    }

    private static long ParseOrderId(string orderId) => long.Parse(orderId, CultureInfo.InvariantCulture);

    private async Task<ExchangeOrderResult> QueryOrderAsync(long? orderId, string? cloid, CancellationToken ct)
    {
        var address = Authenticate();
        var details = (await client.FuturesApi.Trading.GetOrderAsync(orderId, cloid, address, ct).ConfigureAwait(false))
            .Unwrap("查询订单");
        var order = details.Order;
        var executedQuantity = order.Quantity - order.QuantityRemaining;

        // 订单状态不带成交均价与手续费，已成交时补查成交明细，使返回值自洽
        var fills = executedQuantity > 0
            ? (await client.FuturesApi.Trading.GetUserTradesAsync(address, ct: ct).ConfigureAwait(false))
                .Unwrap("查询成交")
                .Where(fill => fill.OrderId == order.OrderId)
                .ToList()
            : [];

        var clientOrderId = order.ClientOrderId is { } orderCloid
            ? (await clientOrderIds.ResolveAsync([orderCloid], ct).ConfigureAwait(false)).GetValueOrDefault(orderCloid, string.Empty)
            : string.Empty;

        return MapOrder(order, MapStatus(details.Status, executedQuantity), clientOrderId, fills);
    }

    private static ExchangePosition MapPosition(HyperLiquidPositionInfo position)
    {
        var quantity = position.PositionQuantity ?? 0;
        return new ExchangePosition
        {
            Symbol = HyperliquidMarkets.ToInstrumentSymbol(position.Symbol),
            PositionSide = "BOTH",
            PositionAmt = quantity,
            EntryPrice = position.AverageEntryPrice ?? 0,
            // 持仓不带标记价：由持仓价值反推（positionValue = |szi| × markPx）
            MarkPrice = quantity == 0 ? 0 : (position.PositionValue ?? 0) / Math.Abs(quantity),
            UnRealizedProfit = position.UnrealizedPnl ?? 0,
            Leverage = position.Leverage?.Value ?? 0,
            MarginType = position.Leverage?.MarginType == HlMarginType.Isolated ? "isolated" : "cross",
            MaxQty = Math.Abs(quantity),
            LiquidationPrice = position.LiquidationPrice ?? 0
        };
    }
}
