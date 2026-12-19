using System.ComponentModel;

namespace MarketAssistant.Trading.Models;

/// <summary>
/// 交易场所。<see cref="TradingMode"/> 只表达"实盘/测试网/现货/合约"这一语义轴，
/// 不表达是哪家交易所；两者组合才是完整的交易环境（见 <see cref="TradingEnvironment"/>）。
/// </summary>
/// <remarks>
/// <b>取值不可变更：</b>会随环境分区键与凭证持久化。新增场所追加在末尾。
/// </remarks>
public enum TradingVenue
{
    /// <summary>币安。当前支持现货与合约的实盘 / 测试网 / Demo 四种模式。</summary>
    [Description("币安")]
    Binance = 0,

    /// <summary>OKX。当前只支持合约（见 docs/trading.md 第九节）。</summary>
    [Description("OKX")]
    Okx = 1,

    /// <summary>
    /// Hyperliquid。只做永续：主网（<see cref="TradingMode.LiveFutures"/>）是实盘、
    /// 测试网（<see cref="TradingMode.FuturesTestnet"/>）是模拟，与币安、OKX 一样各有下单适配器与 Agent 钱包凭证。
    /// 数值 2 已被凭证与环境键占用，不得调整。
    /// </summary>
    [Description("Hyperliquid")]
    Hyperliquid = 2
}

/// <summary>
/// 完整的交易环境：场所 × 模式。
/// </summary>
/// <remarks>
/// <para>
/// <b>用二元组而不是把场所塞进 <see cref="TradingMode"/>：</b>后者会变成"场所 × 模式"的隐性笛卡尔积，
/// 加第三个交易所就要再加两个枚举值，且所有"现货与合约共用一套密钥"之类的配对逻辑会越来越扭曲。
/// </para>
/// <para>
/// <b>组合的合法性由使用方判定，不由本类型强制：</b>例如 OKX 目前只有合约，
/// 所以 <c>(Okx, LiveSpot)</c> 是"不支持的组合"而不是"不可能的值"——
/// 它必须能表达出来，才能让 <c>TradingEnvironmentKeys.From</c> 明确抛错，
/// 而不是因为构造不出而静默落到某个默认分区。
/// </para>
/// </remarks>
public readonly record struct TradingEnvironment(TradingVenue Venue, TradingMode Mode)
{
    /// <summary>是否为虚拟资金环境（测试网 / Demo），不计入净值，启动与创建策略时不需要实盘二次确认。</summary>
    public bool IsTestnet => Mode is TradingMode.FuturesTestnet or TradingMode.SpotDemo;

    /// <summary>是否为合约（永续）环境。合约买卖方向需要结合持仓判断开平仓。</summary>
    public bool IsFutures => Mode is TradingMode.LiveFutures or TradingMode.FuturesTestnet;

    public override string ToString() => $"{Venue}/{Mode}";
}
