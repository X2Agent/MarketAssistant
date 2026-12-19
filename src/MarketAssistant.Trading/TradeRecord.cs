using System.ComponentModel;

namespace MarketAssistant.Trading.Models;

/// <summary>
/// 交易执行记录（持久化模型）
/// </summary>
[Description("交易执行记录")]
public class TradeRecord
{
    [Description("记录唯一ID")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    [Description("关联策略ID")]
    public string StrategyId { get; set; } = string.Empty;
    [Description("交易对符号")]
    public string Symbol { get; set; } = string.Empty;
    [Description("交易方向")]
    public OrderSide Side { get; set; }
    [Description("订单类型")]
    public OrderType OrderType { get; set; }
    [Description("请求交易数量")]
    public decimal RequestedQty { get; set; }
    [Description("实际成交数量")]
    public decimal ExecutedQty { get; set; }
    [Description("请求价格（限价单）")]
    public decimal? RequestedPrice { get; set; }
    [Description("实际成交价格")]
    public decimal ExecutedPrice { get; set; }
    [Description("手续费")]
    public decimal Commission { get; set; }
    [Description("手续费币种")]
    public string CommissionAsset { get; set; } = string.Empty;
    [Description("订单状态：Pending/Filled/PartiallyFilled/Cancelled/Failed")]
    public TradeRecordStatus Status { get; set; }
    [Description("交易所订单ID")]
    public long ExchangeOrderId { get; set; }
    public bool ReduceOnly { get; set; }
    [Description("AI下单理由")]
    public string? AIReasoning { get; set; }
    [Description("创建时间")]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [Description("完成时间")]
    public DateTime? CompletedAt { get; set; }

    /// <summary>
    /// 成交滑点（相对信号价的百分比，绝对值）。市价单无法事前限制滑点，
    /// 成交后计算并落库，超过风控阈值时告警。
    /// </summary>
    [Description("成交滑点百分比")]
    public decimal? SlippagePercent { get; set; }

    /// <summary>
    /// 本笔成交实现的盈亏（USDT）。开仓成交为 0；平仓成交为 FIFO 结算结果。
    /// 策略绩效统计（胜率/盈亏比/最大回撤）以此列为数据基础。
    /// </summary>
    [Description("已实现盈亏")]
    public decimal RealizedPnl { get; set; }

    /// <summary>
    /// 是否为平仓成交（有已实现盈亏）。开仓成交为 0 盈亏，展示层据此隐藏"盈亏 0.00"，
    /// 避免把"尚未结算"误读成"打平"。
    /// </summary>
    public bool HasRealizedPnl => RealizedPnl != 0;

    /// <summary>是否有滑点数据（市价单成交后才有）。</summary>
    public bool HasSlippage => SlippagePercent.HasValue;

    /// <summary>是否已有成交。取消 / 失败且无成交的记录隐藏成交均价与手续费，避免显示“成交 0 @ 0”。</summary>
    public bool HasFill => ExecutedQty > 0;

    /// <summary>是否产生了手续费。</summary>
    public bool HasCommission => Commission > 0;

    /// <summary>创建时间的本地时间展示文本（库中与内存里的 <see cref="CreatedAt"/> 都是 UTC）。</summary>
    public string LocalTimeText => CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
}
