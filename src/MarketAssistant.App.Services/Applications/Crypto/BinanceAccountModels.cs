using System.Text.Json.Serialization;

namespace MarketAssistant.Applications.Crypto;

#region 响应模型

/// <summary>
/// 币安账户信息（现货结构）
/// </summary>
public class BinanceAccountInfo
{
    public int MakerCommission { get; set; }
    public int TakerCommission { get; set; }
    public int BuyerCommission { get; set; }
    public int SellerCommission { get; set; }
    public bool CanTrade { get; set; }
    public bool CanWithdraw { get; set; }
    public bool CanDeposit { get; set; }
    public long UpdateTime { get; set; }
    public string AccountType { get; set; } = string.Empty;
    public List<BinanceBalance> Balances { get; set; } = [];
}

/// <summary>
/// 币安账户余额
/// </summary>
public class BinanceBalance
{
    public string Asset { get; set; } = string.Empty;
    public string Free { get; set; } = string.Empty;
    public string Locked { get; set; } = string.Empty;
}

/// <summary>
/// 币安订单响应
/// </summary>
public class BinanceOrderResponse
{
    public string Symbol { get; set; } = string.Empty;
    public long OrderId { get; set; }
    public string ClientOrderId { get; set; } = string.Empty;
    public long TransactTime { get; set; }
    public string Price { get; set; } = string.Empty;

    /// <summary>
    /// 成交均价（合约 avgPrice 字段）。市价单 Price 为 0 时可用此值作为实际成交价。
    /// </summary>
    public string AvgPrice { get; set; } = string.Empty;

    public string OrigQty { get; set; } = string.Empty;
    public string ExecutedQty { get; set; } = string.Empty;
    public string CummulativeQuoteQty { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string TimeInForce { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Side { get; set; } = string.Empty;

    /// <summary>
    /// 条件单触发价（StopMarket/TakeProfitMarket 订单）。
    /// </summary>
    public string StopPrice { get; set; } = string.Empty;

    /// <summary>
    /// 成交流水（仅 POST /api/v3/order 响应包含，查询接口不返回）。
    /// 用于汇总手续费。
    /// </summary>
    public List<BinanceFill> Fills { get; set; } = [];
}

/// <summary>
/// Binance 单笔成交流水
/// </summary>
public class BinanceFill
{
    public string Price { get; set; } = string.Empty;
    public string Qty { get; set; } = string.Empty;
    public string Commission { get; set; } = string.Empty;
    public string CommissionAsset { get; set; } = string.Empty;
}

/// <summary>
/// 币安现货 OCO（orderList）响应：orderListId + 两腿订单明细。
/// 撤销任一成员单即撤销整个列表；任一腿成交后交易所自动撤销另一腿。
/// </summary>
public class BinanceOcoResponse
{
    public long OrderListId { get; set; }
    public string ContingencyType { get; set; } = string.Empty;
    public string ListStatusType { get; set; } = string.Empty;
    [JsonPropertyName("orderReports")]
    public List<BinanceOrderResponse> Orders { get; set; } = [];
}

#endregion
