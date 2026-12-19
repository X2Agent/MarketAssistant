using System.Numerics;
using MarketAssistant.Trading.Abstractions;

namespace MarketAssistant.Services.Trading.Hedge;

/// <summary>对齐后的数量；对齐失败时 <see cref="Failure"/> 写明哪个场所的哪条规则拦住了。</summary>
public sealed record AlignedQuantity(decimal Quantity, decimal Step, decimal MinQuantity, string? Failure);

/// <summary>
/// 对冲数量对齐（纯计算）：两条腿的数量必须相同，而各场所的步长不同（币安 0.001、OKX 0.01、Hyperliquid 取决于合约小数位），
/// 所以数量取「各场所步长的最小公倍数」的整数倍，并同时满足各场所的最小数量与最小名义。
/// 数量一律向下取整——宁可少开一点，不可超出用户确认的名义本金。
/// </summary>
internal static class HedgeQuantityAligner
{
    /// <param name="notionalUsd">每条腿的目标名义本金</param>
    /// <param name="legs">各腿所在场所的名称、下单规则与参考价；名称只用于失败原因。折算数量取两腿参考价的均值，最小名义则按各腿自己的价格校验</param>
    public static AlignedQuantity Align(
        decimal notionalUsd, IReadOnlyList<(string Venue, InstrumentRules Rules, decimal Price)> legs)
    {
        var step = CommonStep(legs.Select(leg => leg.Rules.QuantityStep));
        var minQuantity = legs.Max(leg => leg.Rules.MinQuantity);
        var quantity = Math.Floor(notionalUsd / legs.Average(leg => leg.Price) / step) * step;

        foreach (var (venue, rule, price) in legs)
        {
            if (quantity < rule.MinQuantity)
                return Fail($"对冲数量 {quantity} 低于 {venue} 的最小下单量 {rule.MinQuantity}（名义本金 {notionalUsd:N0} USDT 太小）");

            // 用这条腿自己的价格：两腿价差大时，用均价会放行价格偏低、实际低于最小名义的那条腿
            if (quantity * price < rule.MinNotionalUsd)
                return Fail($"对冲名义 {quantity * price:N2} USDT 低于 {venue} 的最小名义 {rule.MinNotionalUsd} USDT");
        }

        return new AlignedQuantity(quantity, step, minQuantity, null);

        AlignedQuantity Fail(string reason) => new(0, step, minQuantity, reason);
    }

    /// <summary>
    /// 把数量向下对齐到 <paramref name="step"/> 的整数倍，用于第一腿部分成交后给第二腿定量。
    /// </summary>
    public static decimal AlignDown(decimal quantity, decimal step) => Math.Floor(quantity / step) * step;

    /// <summary>步长的最小公倍数：放大成整数后用 BigInteger 求，避免 decimal 小数位对不齐。</summary>
    internal static decimal CommonStep(IEnumerable<decimal> steps)
    {
        var list = steps.ToList();
        var scale = list.Max(DecimalPlaces);
        var factor = (decimal)BigInteger.Pow(10, scale);

        var lcm = list
            .Select(step => (BigInteger)decimal.Round(step * factor))
            .Aggregate((left, right) => left / BigInteger.GreatestCommonDivisor(left, right) * right);
        return (decimal)lcm / factor;
    }

    /// <summary>小数位数（不计末尾的零）。</summary>
    private static int DecimalPlaces(decimal value)
    {
        var normalized = value / 1.0000000000000000000000000000m;
        return (decimal.GetBits(normalized)[3] >> 16) & 0xFF;
    }
}
