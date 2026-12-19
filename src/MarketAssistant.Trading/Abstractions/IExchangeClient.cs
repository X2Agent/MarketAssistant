using MarketAssistant.Trading.Models;

namespace MarketAssistant.Trading.Abstractions;

/// <summary>
/// 交易所客户端抽象接口
/// 解耦交易模块与具体交易所实现，支持未来接入 OKX、Bybit 等
/// </summary>
public interface IExchangeClient
{
    /// <summary>
    /// 交易所名称标识
    /// </summary>
    string ExchangeName { get; }

    /// <summary>
    /// 当前是否为合约模式（合约需要 reduceOnly、杠杆等特殊处理）
    /// </summary>
    bool IsFutures { get; }

    /// <summary>
    /// 客户端订单 ID 的最大长度。币安 36，OKX 32。
    /// 条件单用确定性 ID（前缀 + 策略 ID + 腿别）做对账归因，超长时必须**明确失败而不是截断**——
    /// 截断会让不同策略的 ID 碰撞，对账与撤单会张冠李戴。
    /// </summary>
    int ClientOrderIdMaxLength => 36;

    /// <summary>
    /// 是否支持交易所侧追踪止损。OKX 的 <c>move_stop</c> 与币安的
    /// <c>TRAILING_STOP_MARKET</c> 语义不同，v1 返回 false，调用方必须在创建与下单两侧都拒绝。
    /// </summary>
    bool SupportsTrailingStop => true;

    /// <summary>
    /// 下单响应是否缺少手续费资产信息：为 true 时执行器在成交后按客户端订单 ID 回查一次订单再记账（币安的成交回报没有手续费资产）。
    /// 做成客户端自己声明的能力，执行器就不必判断具体是哪家交易所的实现类型。
    /// </summary>
    bool PlacementResponseOmitsCommission => false;

    Task<ExchangeAccountInfo> GetAccountInfoAsync(CancellationToken ct = default);

    /// <param name="clientOrderId">客户端自定义订单 ID，用于网络重试时实现幂等性，避免重复下单</param>
    /// <param name="reduceOnly">合约平仓时传 true，确保只平仓不开新仓（仅合约有效）</param>
    /// <param name="positionSide">持仓方向（合约双向模式：LONG/SHORT；单向模式/null：BOTH）</param>
    /// <param name="stopPrice">条件单触发价（StopMarket/TakeProfitMarket 必填）</param>
    /// <param name="trailingDelta">追踪止损回调比例（基点，1%=100，TrailingStopMarket 必填）</param>
    Task<ExchangeOrderResult> PlaceOrderAsync(
        string instrumentSymbol, OrderSide side, OrderType type,
        decimal quantity, decimal? price = null,
        string? clientOrderId = null,
        bool reduceOnly = false,
        string? positionSide = null,
        decimal? stopPrice = null,
        int? trailingDelta = null,
        CancellationToken ct = default);

    /// <summary>
    /// 查询订单状态
    /// </summary>
    Task<ExchangeOrderResult> GetOrderAsync(
        string instrumentSymbol, string orderId, CancellationToken ct = default);

    /// <summary>
    /// 按客户端订单 ID 查询订单。用于网络异常后的收敛查询：
    /// 下单请求超时并不代表未落地，必须按同一个 clientOrderId 回查而不是重发，避免重复下单。
    /// 交易所回查不到该 ID 时抛异常（币安 -2013）；查不到不能证明没下成，调用方须按状态未知处理。
    /// </summary>
    Task<ExchangeOrderResult> GetOrderByClientOrderIdAsync(
        string instrumentSymbol, string clientOrderId, CancellationToken ct = default);

    /// <summary>
    /// 取消订单
    /// </summary>
    Task<ExchangeOrderResult> CancelOrderAsync(
        string instrumentSymbol, string orderId, CancellationToken ct = default);

    /// <summary>
    /// 查询指定交易标的或全部挂单
    /// </summary>
    Task<List<ExchangeOrderResult>> GetOpenOrdersAsync(
        string? instrumentSymbol = null, CancellationToken ct = default);

    /// <summary>
    /// 现货保护性 OCO（一单撤一）：同一数量同时挂出止盈与止损两腿，任一腿触发成交后
    /// 交易所自动撤销另一腿。两腿共享同一数量，只锁定一次基础资产——
    /// 现货若分开挂两张全量卖单，第二张必然因余额被第一张锁定而被拒单。
    /// 撤销任一成员单即撤销整个 orderList（币安现货 API 行为）。
    /// 仅现货实现；合约双腿为 reduceOnly 条件单，由 OCO 语义由客户端撤兄弟腿实现。
    /// </summary>
    /// <param name="stopClientOrderId">止损腿客户端订单 ID（对账按前缀+策略+腿匹配）</param>
    /// <param name="stopPrice">止损触发价</param>
    /// <param name="takeProfitClientOrderId">止盈腿客户端订单 ID</param>
    /// <param name="takeProfitPrice">止盈触发价</param>
    /// <returns>两腿各自的订单结果（顺序：止损腿、止盈腿）</returns>
    Task<IReadOnlyList<ExchangeOrderResult>> PlaceSpotOcoAsync(
        string instrumentSymbol, OrderSide side, decimal quantity,
        string? stopClientOrderId, decimal stopPrice,
        string? takeProfitClientOrderId, decimal takeProfitPrice,
        CancellationToken ct = default);

    /// <summary>
    /// 查询当前持仓（合约专用，现货返回空列表）
    /// </summary>
    Task<List<ExchangePosition>> GetPositionsAsync(
        string? instrumentSymbol = null, CancellationToken ct = default);

    /// <summary>
    /// 设置合约杠杆倍数（合约专用，现货为空操作）
    /// </summary>
    Task SetLeverageAsync(string instrumentSymbol, int leverage, CancellationToken ct = default);
}

/// <summary>
/// 交易所账户信息（统一模型）
/// </summary>
public class ExchangeAccountInfo
{
    public bool CanTrade { get; set; }
    public List<ExchangeBalance> Balances { get; set; } = [];
}

/// <summary>
/// 交易所余额（统一模型）
/// </summary>
public class ExchangeBalance
{
    public string Asset { get; set; } = string.Empty;
    public decimal Free { get; set; }
    public decimal Locked { get; set; }
}

/// <summary>
/// 交易所订单结果（统一模型）
/// </summary>
public class ExchangeOrderResult
{
    public string Symbol { get; set; } = string.Empty;
    public string OrderId { get; set; } = string.Empty;

    /// <summary>
    /// 客户端自定义订单 ID。条件单对账依赖它按前缀识别本应用挂出的订单。
    /// </summary>
    public string ClientOrderId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Side { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;

    /// <summary>
    /// 条件单触发价（StopMarket/TakeProfitMarket）。对账时用于检测策略参数漂移。
    /// </summary>
    public decimal StopPrice { get; set; }
    public decimal RequestedQty { get; set; }
    public decimal ExecutedQty { get; set; }
    public decimal Price { get; set; }
    public decimal CumulativeQuoteQty { get; set; }

    /// <summary>
    /// 成交均价（合约 avgPrice 字段）。市价单 Price 为 0 时可用此值作为实际成交价。
    /// </summary>
    public decimal AveragePrice { get; set; }

    /// <summary>
    /// 成交手续费（以 <see cref="CommissionAsset"/> 计价）。
    /// 交易所未返回时为 0。
    /// </summary>
    public decimal FillCommission { get; set; }

    /// <summary>
    /// 手续费币种（如 BNB、USDT、BTC）。交易所未返回时为空。
    /// </summary>
    public string? CommissionAsset { get; set; }

    /// <summary>未成交数量（请求量 − 已成交量）。已完全成交时为 0。</summary>
    public decimal RemainingQty => Math.Max(0, RequestedQty - ExecutedQty);

    /// <summary>是否买单（交易所原始方向 BUY）。供挂单行按买卖方向着色。</summary>
    public bool IsBuy => string.Equals(Side, "BUY", StringComparison.OrdinalIgnoreCase);

    /// <summary>展示用方向中文名。</summary>
    public string SideText => IsBuy ? "买入" : "卖出";

    /// <summary>
    /// 是否条件单（止损 / 止盈 / 追踪止损）。条件单的关键价格是触发价而不是委托价，触发前不会有成交。
    /// </summary>
    public bool IsConditional =>
        Type.StartsWith("STOP", StringComparison.OrdinalIgnoreCase)
        || Type.StartsWith("TAKE_PROFIT", StringComparison.OrdinalIgnoreCase)
        || Type.StartsWith("TRAILING_STOP", StringComparison.OrdinalIgnoreCase);

    /// <summary>展示用订单类型中文名；未识别的类型原样显示，不吞掉交易所新增的类型。</summary>
    public string TypeText => Type.ToUpperInvariant() switch
    {
        "LIMIT" => "限价",
        "MARKET" => "市价",
        "LIMIT_MAKER" => "只做 Maker",
        "STOP" or "STOP_MARKET" or "STOP_LOSS" or "STOP_LOSS_LIMIT" => "止损",
        "TAKE_PROFIT" or "TAKE_PROFIT_MARKET" or "TAKE_PROFIT_LIMIT" => "止盈",
        "TRAILING_STOP_MARKET" => "追踪止损",
        _ => Type
    };

    /// <summary>展示用关键价格：条件单取触发价，其余取委托价。0 表示交易所未返回。</summary>
    public decimal DisplayPrice => IsConditional ? StopPrice : Price;

    /// <summary>关键价格的名称（触发价 / 委托价）。</summary>
    public string PriceLabel => IsConditional ? "触发价" : "委托价";

    /// <summary>是否有可展示的关键价格（0 表示交易所未返回，展示层不得把 0 当真实价格）。</summary>
    public bool HasDisplayPrice => DisplayPrice > 0;

    /// <summary>是否已有成交（部分成交的订单仍在挂单列表里）。</summary>
    public bool HasFill => ExecutedQty > 0;

    /// <summary>
    /// 成交进度百分比（0-100），供挂单行进度条直接绑定。
    /// 请求量为 0（交易所未返回）时返回 0，避免除零。
    /// </summary>
    public decimal FillProgressPercent =>
        RequestedQty > 0 ? Math.Clamp(ExecutedQty / RequestedQty * 100m, 0m, 100m) : 0m;
}

/// <summary>
/// 交易所持仓信息（合约专用）
/// </summary>
public class ExchangePosition
{
    public string Symbol { get; set; } = string.Empty;

    /// <summary>
    /// 持仓方向：BOTH（单向）/ LONG / SHORT（双向）
    /// </summary>
    public string PositionSide { get; set; } = string.Empty;

    /// <summary>
    /// 持仓数量（正为多，负为空）
    /// </summary>
    public decimal PositionAmt { get; set; }

    /// <summary>
    /// 开仓均价
    /// </summary>
    public decimal EntryPrice { get; set; }

    /// <summary>
    /// 标记价格
    /// </summary>
    public decimal MarkPrice { get; set; }

    /// <summary>
    /// 未实现盈亏（USDT 计价）
    /// </summary>
    public decimal UnRealizedProfit { get; set; }

    /// <summary>
    /// 杠杆倍数
    /// </summary>
    public decimal Leverage { get; set; }

    /// <summary>
    /// 保证金模式：isolated（逐仓）/ cross（全仓）
    /// </summary>
    public string MarginType { get; set; } = string.Empty;

    /// <summary>
    /// 最大可平数量
    /// </summary>
    public decimal MaxQty { get; set; }

    /// <summary>
    /// 强平价（合约）。交易所未返回（全仓低风险等）或现货场景为 0，
    /// 调用方不得把 0 当作真实强平价参与距离计算。
    /// </summary>
    public decimal LiquidationPrice { get; set; }
}

