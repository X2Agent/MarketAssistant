using System.Globalization;
using System.Text.Json.Serialization;

namespace MarketAssistant.Applications.Crypto;

/// <summary>
/// OKX 返回业务错误。携带原始 code，供上层区分"没有该合约 / 余额不足 / 参数错误"。
/// 继承 <see cref="FriendlyException"/> 且不带内层异常：<c>TradeExecutor</c> 据此判定
/// "订单明确被拒、没有落地"（记 REJECTED），而不是"状态未知"（冻结该交易对等待人工对账）。
/// 传输层故障（5xx、超时）必须抛 <see cref="HttpRequestException"/> 等，不能用本异常。
/// </summary>
public sealed class OkxApiException(string code, string message) : FriendlyException(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// 下单结果的精简体。常规单是 <c>ordId</c>；条件单（algo）是 <c>-algoId</c>——
/// OKX 的 algoId 与 ordId 不在同一命名空间，本地用负数标识，与币安合约 algo 单同一约定。
/// </summary>
public readonly record struct OkxOrderResult(string OrderId);

// ---------- 响应 DTO（只声明用到的字段）----------

public sealed class OkxResponse<TData>
{
    [JsonPropertyName("code")]
    public string Code { get; init; } = string.Empty;

    [JsonPropertyName("msg")]
    public string Message { get; init; } = string.Empty;

    [JsonPropertyName("data")]
    public List<TData> Data { get; init; } = [];
}

public sealed class OkxBalanceData
{
    [JsonPropertyName("details")]
    public List<OkxBalanceDetail> Details { get; init; } = [];
}

public sealed class OkxBalanceDetail
{
    [JsonPropertyName("ccy")]
    public string Currency { get; init; } = string.Empty;
    [JsonPropertyName("eq")]
    public string Equity { get; init; } = string.Empty;
    [JsonPropertyName("availBal")]
    public string AvailableBalance { get; init; } = string.Empty;
    [JsonPropertyName("frozenBal")]
    public string FrozenBalance { get; init; } = string.Empty;
}

public sealed class OkxPositionData
{
    [JsonPropertyName("instId")]
    public string InstrumentId { get; init; } = string.Empty;
    [JsonPropertyName("posSide")]
    public string PositionSide { get; init; } = string.Empty;
    /// <summary>持仓数量，单位是**张**（净持仓模式带正负号）；换算成币数在 <see cref="OkxAccountService"/> 里做。</summary>
    [JsonPropertyName("pos")]
    public string Position { get; init; } = string.Empty;
    [JsonPropertyName("avgPx")]
    public string AveragePrice { get; init; } = string.Empty;
    [JsonPropertyName("markPx")]
    public string MarkPrice { get; init; } = string.Empty;
    [JsonPropertyName("upl")]
    public string UnrealizedPnl { get; init; } = string.Empty;
    [JsonPropertyName("lever")]
    public string Leverage { get; init; } = string.Empty;
    /// <summary>逐仓 / 全仓。</summary>
    [JsonPropertyName("mgnMode")]
    public string MarginMode { get; init; } = string.Empty;
    /// <summary>强平价；净持仓或全仓低风险时可能为空串。</summary>
    [JsonPropertyName("liqPx")]
    public string LiquidationPrice { get; init; } = string.Empty;
}

public sealed class OkxLeverageData
{
    [JsonPropertyName("instId")]
    public string InstrumentId { get; init; } = string.Empty;
}

/// <summary>账户配置（<c>GET /api/v5/account/config</c>）中与下单前提相关的字段。</summary>
public sealed class OkxAccountConfig
{
    /// <summary>
    /// 账户模式：1 现货 / 2 合约 / 3 跨币种保证金 / 4 组合保证金。现货模式不能交易永续合约，
    /// 3 与 4 不再支持逐仓（错误码 50072）。
    /// </summary>
    [JsonPropertyName("acctLv")]
    public string AccountLevel { get; init; } = string.Empty;

    /// <summary>持仓模式：<c>net_mode</c>（买卖 / 净持仓）或 <c>long_short_mode</c>（开平仓 / 双向持仓）。</summary>
    [JsonPropertyName("posMode")]
    public string PositionMode { get; init; } = string.Empty;

    /// <summary>合约逐仓保证金的划转方式：<c>automatic</c>（自动划转）或 <c>autonomy</c>（手动划转）。</summary>
    [JsonPropertyName("ctIsoMode")]
    public string ContractIsolatedMode { get; init; } = string.Empty;
}

/// <summary>
/// 写请求的逐单回执（下单 / 撤单 / 挂条件单 / 撤条件单共用，字段按接口各取所需）。
/// 外层 <c>code</c> 为 "0" 时拒绝原因仍可能在这一层的 <c>sCode</c> / <c>sMsg</c>，两层都要校验。
/// </summary>
public sealed class OkxOrderAck
{
    [JsonPropertyName("ordId")]
    public string OrderId { get; init; } = string.Empty;
    [JsonPropertyName("algoId")]
    public string AlgoId { get; init; } = string.Empty;
    [JsonPropertyName("sCode")]
    public string? StatusCode { get; init; }
    [JsonPropertyName("sMsg")]
    public string? StatusMessage { get; init; }
}

/// <summary>订单详情（查单 / 挂单列表共用）。</summary>
public sealed class OkxOrderDetails
{
    [JsonPropertyName("instId")]
    public string InstrumentId { get; init; } = string.Empty;
    [JsonPropertyName("ordId")]
    public string OrderId { get; set; } = string.Empty;
    [JsonPropertyName("clOrdId")]
    public string ClientOrderId { get; set; } = string.Empty;
    [JsonPropertyName("side")]
    public string Side { get; init; } = string.Empty;
    /// <summary>OKX 的 ordType：market / limit / post_only / conditional / move_stop。</summary>
    [JsonPropertyName("ordType")]
    public string OrderType { get; init; } = string.Empty;
    /// <summary>订单状态：live / partially_filled / filled / canceled。</summary>
    [JsonPropertyName("state")]
    public string State { get; init; } = string.Empty;
    /// <summary>委托数量，单位是**张**；应用侧用 <see cref="Quantity"/>（币数）。</summary>
    [JsonPropertyName("sz")]
    public string Size { get; init; } = string.Empty;
    /// <summary>累计成交数量，单位是**张**；应用侧用 <see cref="ExecutedQuantity"/>（币数）。</summary>
    [JsonPropertyName("accFillSz")]
    public string AccumulatedFillSize { get; init; } = string.Empty;
    [JsonPropertyName("px")]
    public string Price { get; init; } = string.Empty;
    [JsonPropertyName("avgPx")]
    public string AveragePrice { get; init; } = string.Empty;
    [JsonPropertyName("slTriggerPx")]
    public string StopLossTriggerPrice { get; init; } = string.Empty;
    [JsonPropertyName("tpTriggerPx")]
    public string TakeProfitTriggerPrice { get; init; } = string.Empty;
    [JsonPropertyName("fee")]
    public string Fee { get; init; } = string.Empty;
    [JsonPropertyName("feeCcy")]
    public string FeeCurrency { get; init; } = string.Empty;

    /// <summary>撤单来源（仅已撤销的订单有值）；<c>31</c> 表示 post_only 单会吃单而被系统立即撤销。</summary>
    [JsonPropertyName("cancelSource")]
    public string CancelSource { get; init; } = string.Empty;

    /// <summary>委托数量（币数）。由 <see cref="OkxAccountService"/> 按合约面值从 <see cref="Size"/> 换算，不来自 JSON。</summary>
    [JsonIgnore]
    public decimal Quantity { get; set; }

    /// <summary>累计成交数量（币数）。由 <see cref="OkxAccountService"/> 按合约面值从 <see cref="AccumulatedFillSize"/> 换算，不来自 JSON。</summary>
    [JsonIgnore]
    public decimal ExecutedQuantity { get; set; }
}

/// <summary>
/// 条件单（algo）详情：查单与挂单列表共用。止损 / 止盈各自独立成单，一张只带一条腿
/// （OKX 同一请求同时给两条腿时只执行止损，所以不合并）。
/// </summary>
public sealed class OkxAlgoOrderDetails
{
    [JsonPropertyName("instId")]
    public string InstrumentId { get; init; } = string.Empty;
    [JsonPropertyName("algoId")]
    public string AlgoId { get; init; } = string.Empty;
    [JsonPropertyName("algoClOrdId")]
    public string AlgoClientOrderId { get; init; } = string.Empty;
    [JsonPropertyName("side")]
    public string Side { get; init; } = string.Empty;
    /// <summary>live / effective / canceled / order_failed 等；注意与普通单的词汇不同。</summary>
    [JsonPropertyName("state")]
    public string State { get; init; } = string.Empty;
    /// <summary>委托数量，单位是**张**。</summary>
    [JsonPropertyName("sz")]
    public string Size { get; init; } = string.Empty;
    [JsonPropertyName("slTriggerPx")]
    public string StopLossTriggerPrice { get; init; } = string.Empty;
    [JsonPropertyName("tpTriggerPx")]
    public string TakeProfitTriggerPrice { get; init; } = string.Empty;
    [JsonPropertyName("ordId")]
    public string OrderId { get; init; } = string.Empty;
    [JsonPropertyName("ordIdList")]
    public List<string> OrderIdList { get; init; } = [];

    /// <summary>触发后产生的子订单 ID（取最新一个）；尚未触发为空串。</summary>
    public string ChildOrderId => OrderIdList.LastOrDefault(id => id.Length > 0) ?? OrderId;

    /// <summary>转成统一的订单详情：订单 ID 取 <c>-algoId</c>，客户 ID 取 <c>algoClOrdId</c>；数量仍是张数，由调用方换算。</summary>
    internal OkxOrderDetails ToOrderDetails() => new()
    {
        InstrumentId = InstrumentId,
        OrderId = "-" + AlgoId,
        ClientOrderId = AlgoClientOrderId,
        Side = Side,
        OrderType = "conditional",
        State = State,
        Size = Size,
        StopLossTriggerPrice = StopLossTriggerPrice,
        TakeProfitTriggerPrice = TakeProfitTriggerPrice
    };
}

/// <summary>
/// 账单流水（<c>/api/v5/account/bills</c>）；这里只取资金费（type=8），收取为正、支付为负。
/// 金额取账户层的 <c>balChg</c>，它为 0 时取持仓层的 <c>posBalChg</c>（逐仓资金费可能只记在持仓层）。
/// 两个字段的归属文档没有逐仓资金费的样例，需用 OKX 模拟盘账单实测确认（见 docs/trading.md 的待验证项）。
/// </summary>
public sealed class OkxBill
{
    [JsonPropertyName("billId")]
    public string BillId { get; init; } = string.Empty;
    [JsonPropertyName("instId")]
    public string InstrumentId { get; init; } = string.Empty;
    /// <summary>账单生成时间（毫秒时间戳文本）。</summary>
    [JsonPropertyName("ts")]
    public string Timestamp { get; init; } = string.Empty;
    /// <summary>账户余额变动；USDT 本位永续的资金费以 USDT 结算。</summary>
    [JsonPropertyName("balChg")]
    public string BalanceChange { get; init; } = string.Empty;
    /// <summary>持仓层余额变动（逐仓）。</summary>
    [JsonPropertyName("posBalChg")]
    public string PositionBalanceChange { get; init; } = string.Empty;

    /// <summary>这条账单的资金费金额（USDT，收取为正）。</summary>
    internal decimal FundingAmount
    {
        get
        {
            var accountLevel = ParseAmount(BalanceChange);
            return accountLevel != 0 ? accountLevel : ParseAmount(PositionBalanceChange);
        }
    }

    /// <summary>空串表示该层没有变动；其余必须是合法数字（格式错误让异常上抛，不静默当成 0）。</summary>
    private static decimal ParseAmount(string text) =>
        text.Length == 0 ? 0 : decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
}