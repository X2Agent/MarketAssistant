using System.Globalization;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading.Exchanges;

/// <summary>
/// OKX 交易所适配器（USDT 本位永续，净持仓模式），把 <see cref="OkxAccountService"/> 包装为统一的
/// <see cref="IExchangeClient"/>。
/// </summary>
/// <remarks>
/// <b>只支持合约</b>：<see cref="PlaceSpotOcoAsync"/> 恒抛 <see cref="NotSupportedException"/>——
/// OKX 没有币安那样的现货 OCO（两腿锁定同一份余额），而套利两条腿都是永续，现货不在本次范围
/// （见 docs/trading.md 第九节）。
/// </remarks>
public sealed class OkxExchangeClient(
    OkxAccountService accountService,
    string exchangeName,
    bool isSimulated) : IExchangeClient, IExchangeReadiness, IInstrumentRules, IFundingIncomeSource, IExchangeInstruments
{
    /// <summary>OKX 的 <c>clOrdId</c> 上限；比币安的 36 短 4 个字符。</summary>
    public const int MaxClientOrderIdLength = 32;

    /// <summary>撤单来源 31：post_only 订单会以吃单成交，被系统自动撤销。</summary>
    private const string PostOnlyCancelSource = "31";
    private readonly OkxAccountService _accountService = accountService;

    public string ExchangeName => exchangeName;

    /// <summary>当前是否模拟盘（同一域名 + 请求头区分，仅用于展示与日志）。</summary>
    public bool IsSimulated { get; } = isSimulated;

    public bool IsFutures => true;

    /// <summary>币安上限 36，OKX 上限 32；条件单 ID 的生成必须按场所取长度。</summary>
    public int ClientOrderIdMaxLength => MaxClientOrderIdLength;

    /// <summary>OKX 的追踪止损是 <c>move_stop</c>，语义与币安不同，v1 不支持。</summary>
    public bool SupportsTrailingStop => false;

    /// <summary>监控启动前校验账户配置：合约模式、净持仓、逐仓自动划转。</summary>
    public Task EnsureReadyAsync(CancellationToken ct) => _accountService.EnsureAccountConfigAsync(ct);

    public Task<InstrumentRules> GetInstrumentRulesAsync(string instrumentSymbol, CancellationToken ct) =>
        _accountService.GetInstrumentRulesAsync(instrumentSymbol, ct);

    public Task<IReadOnlyList<string>> GetTradableSymbolsAsync(CancellationToken ct = default) =>
        _accountService.GetTradableSymbolsAsync(ct);

    /// <summary>该合约自 <paramref name="since"/> 起实际收付的资金费（USDT 本位，收取为正），来自账单接口。</summary>
    public async Task<IReadOnlyList<FundingPayment>> GetFundingIncomeAsync(
        string instrumentSymbol, DateTimeOffset since, CancellationToken ct)
    {
        var bills = await _accountService.GetFundingBillsAsync(instrumentSymbol, since, ct);
        return [.. bills.Select(bill => new FundingPayment(
            DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(bill.Timestamp, CultureInfo.InvariantCulture)),
            bill.FundingAmount))];
    }

    public Task<ExchangeAccountInfo> GetAccountInfoAsync(CancellationToken ct = default)
        => _accountService.GetAccountInfoAsync(ct);

    public async Task<ExchangeOrderResult> PlaceOrderAsync(
        string instrumentSymbol, OrderSide side, OrderType type,
        decimal quantity, decimal? price = null,
        string? clientOrderId = null,
        bool reduceOnly = false,
        string? positionSide = null,
        decimal? stopPrice = null,
        int? trailingDelta = null,
        CancellationToken ct = default)
    {
        // 发请求之前的本地校验一律抛无内层异常的 FriendlyException：订单从未发出，是明确的拒绝；
        // 抛 NotSupportedException / InvalidOperationException 会被执行链当成「结果未知」，回查不到订单后冻结交易对
        if (type == OrderType.TrailingStopMarket)
            throw new FriendlyException($"OKX 不支持追踪止损，策略应改用固定止损: {instrumentSymbol}");

        // clOrdId 必须 ≤32 字符；超长时宁可在本地明确失败，也不要截断——
        // 截断会让不同策略的条件单碰撞成同一个 ID，对账与撤单都会张冠李戴。
        if (clientOrderId is { Length: > MaxClientOrderIdLength })
        {
            throw new FriendlyException(
                $"clientOrderId 超过 OKX 上限 {MaxClientOrderIdLength} 字符（实际 {clientOrderId.Length}）：{clientOrderId}");
        }

        var result = await _accountService.PlaceOrderAsync(
            instrumentSymbol, side, type, quantity, price, clientOrderId, reduceOnly, stopPrice, ct);

        // 下单响应只有 ordId / clOrdId（条件单是 -algoId），其余字段必须回查，否则调用方拿到的是"看起来全 0"的订单。
        // 订单此时已被受理：回查若因业务码失败（如限频）仍抛 OkxApiException，TradeExecutor 会把它当成
        // "明确被拒"，记 REJECTED 且不再按客户订单 ID 收敛，已成交的订单就脱离跟踪。降为"状态未知"让调用方回查。
        OkxOrderDetails details;
        try
        {
            details = await _accountService.GetOrderAsync(instrumentSymbol, result.OrderId, ct);
        }
        catch (OkxApiException exception)
        {
            throw new InvalidOperationException(
                $"OKX 已受理订单 {result.OrderId}，但回查订单详情失败，订单状态未知：{exception.Message}", exception);
        }

        // OKX 的 post_only 单会吃单时不是被拒：下单回执成功，随后被系统立即撤销（cancelSource=31）。
        // 映射成与币安 / Hyperliquid 一致的异常，上层（AI 策略的 maker 优先）才会据此回退市价，而不是静默错过入场
        if (type == OrderType.PostOnlyLimit && MapState(details.State) == "CANCELED" && details.CancelSource == PostOnlyCancelSource)
            throw new PostOnlyWouldTakeException("OKX 只做 Maker 订单会立即成交，已被交易所撤销");

        return MapOrder(details);
    }

    public async Task<ExchangeOrderResult> GetOrderAsync(
        string instrumentSymbol, string orderId, CancellationToken ct = default)
    {
        var details = await _accountService.GetOrderAsync(instrumentSymbol, orderId, ct);
        return MapOrder(details);
    }

    /// <summary>
    /// 按客户订单 ID 查单。查不到时 <see cref="OkxAccountService"/> 抛异常——契约要求
    /// 调用方按"状态未知"处理，不能静默当作"没下成"。
    /// </summary>
    public async Task<ExchangeOrderResult> GetOrderByClientOrderIdAsync(
        string instrumentSymbol, string clientOrderId, CancellationToken ct = default)
    {
        var details = await _accountService.GetOrderByClientOrderIdAsync(instrumentSymbol, clientOrderId, ct);
        return MapOrder(details);
    }

    public async Task<ExchangeOrderResult> CancelOrderAsync(
        string instrumentSymbol, string orderId, CancellationToken ct = default)
    {
        var details = await _accountService.CancelOrderAsync(instrumentSymbol, orderId, ct);
        return MapOrder(details);
    }

    public async Task<List<ExchangeOrderResult>> GetOpenOrdersAsync(
        string? instrumentSymbol = null, CancellationToken ct = default)
    {
        var orders = await _accountService.GetOpenOrdersAsync(instrumentSymbol, ct);
        return [.. orders.Select(MapOrder)];
    }

    /// <summary>OKX 没有现货 OCO；本适配器只做合约，调用方只在 <c>!IsFutures</c> 时才走此路径。</summary>
    public Task<IReadOnlyList<ExchangeOrderResult>> PlaceSpotOcoAsync(
        string instrumentSymbol, OrderSide side, decimal quantity,
        string? stopClientOrderId, decimal stopPrice,
        string? takeProfitClientOrderId, decimal takeProfitPrice,
        CancellationToken ct = default)
        => throw new NotSupportedException("OKX 适配器只支持合约，现货 OCO 不在范围内（见 docs/trading.md 第九节）");

    public Task<List<ExchangePosition>> GetPositionsAsync(
        string? instrumentSymbol = null, CancellationToken ct = default)
        => _accountService.GetPositionsAsync(instrumentSymbol, ct);

    public async Task SetLeverageAsync(string instrumentSymbol, int leverage, CancellationToken ct = default)
    {
        // OKX 单币杠杆上限随合约不同（常见 100x，部分 50x）；这里只挡住明显的非法值，
        // 真正的上限由交易所校验并返回明确错误码——不要在本层猜一个值把合法的合约挡掉。
        if (leverage < 1 || leverage > 125)
            throw new ArgumentOutOfRangeException(nameof(leverage), "合约杠杆倍数必须在 1-125 之间");

        await _accountService.SetLeverageAsync(instrumentSymbol, leverage, ct);
    }

    /// <summary>
    /// OKX 订单 → 统一模型。关键差异：
    /// <list type="bullet">
    /// <item>数量取 <see cref="OkxOrderDetails.Quantity"/> / <see cref="OkxOrderDetails.ExecutedQuantity"/>（币数）：
    /// OKX 原始的 <c>sz</c> / <c>accFillSz</c> 是合约张数，已由 <see cref="OkxAccountService"/> 按合约面值换算，
    /// 这里绝不能再读原始字段（BTC 一张 0.01 币、PEPE 一张 1000 万币，直接当币数会差几个数量级）。</item>
    /// <item>条件单的触发价分 <c>slTriggerPx</c> / <c>tpTriggerPx</c>，统一映射到 <c>StopPrice</c>；
    /// 一张条件单只带一条腿，所以类型能分出止损还是止盈。</item>
    /// <item><c>state</c> 是小写词汇，统一转成币安风格的大写状态，避免下游出现两套判断。</item>
    /// </list>
    /// </summary>
    internal static ExchangeOrderResult MapOrder(OkxOrderDetails details)
    {
        var stopLossPrice = ParseDecimal(details.StopLossTriggerPrice);
        var takeProfitPrice = ParseDecimal(details.TakeProfitTriggerPrice);
        var type = takeProfitPrice > 0 && stopLossPrice <= 0
            ? "TAKE_PROFIT_MARKET"
            : MapOrderType(details.OrderType);
        var stopPrice = stopLossPrice > 0 ? stopLossPrice : takeProfitPrice;

        return new ExchangeOrderResult
        {
            Symbol = OkxAccountService.FromInstrument(details.InstrumentId),
            OrderId = details.OrderId,
            ClientOrderId = details.ClientOrderId,
            Status = MapState(details.State),
            Side = details.Side.ToUpperInvariant(),
            Type = type,
            StopPrice = stopPrice,
            RequestedQty = details.Quantity,
            ExecutedQty = details.ExecutedQuantity,
            Price = ParseDecimal(details.Price),
            AveragePrice = ParseDecimal(details.AveragePrice),
            CumulativeQuoteQty = 0,
            FillCommission = Math.Abs(ParseDecimal(details.Fee)),
            CommissionAsset = string.IsNullOrEmpty(details.FeeCurrency) ? null : details.FeeCurrency.ToUpperInvariant()
        };
    }

    /// <summary>OKX 的 ordType（小写）→ 应用词汇（与币安一致的大写类型）。</summary>
    internal static string MapOrderType(string okxOrderType) => okxOrderType.ToLowerInvariant() switch
    {
        "market" => "MARKET",
        "limit" => "LIMIT",
        "post_only" => "LIMIT_MAKER",
        // 条件单在应用内是 STOP_MARKET / TAKE_PROFIT_MARKET，仅凭 ordType 分不出是止损还是止盈：
        // 这里给 STOP_MARKET，止盈腿由 MapOrder 按触发价字段改写（一张 algo 单只带一条腿）。
        "conditional" => "STOP_MARKET",
        "move_stop" => "TRAILING_STOP_MARKET",
        _ => okxOrderType.ToUpperInvariant()
    };

    /// <summary>
    /// OKX 的 <c>state</c> → 应用词汇（下游按币安的大写状态判断）。条件单的状态词汇不同：
    /// <c>order_failed</c>（触发后子单下不出去，如已无仓位）这条腿已经死了，必须按拒绝收尾，
    /// 否则交易记录会永远停在待成交；<c>effective</c>（已触发）等其余状态原样透传，按待成交继续跟踪。
    /// </summary>
    internal static string MapState(string state) => state.ToLowerInvariant() switch
    {
        "live" => "NEW",
        "partially_filled" => "PARTIALLY_FILLED",
        "filled" => "FILLED",
        "canceled" or "cancelled" => "CANCELED",
        "order_failed" => "REJECTED",
        _ => state.ToUpperInvariant()
    };

    private static decimal ParseDecimal(string? text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;
}
