using System.Globalization;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Abstractions;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 对冲数量对齐：两条腿数量必须相同，而各场所步长不同——取步长的最小公倍数，并同时满足各场所最小数量与最小名义。
/// 纯计算，所有金额用整齐的数字，期望值可以手算。
/// </summary>
[TestClass]
public sealed class HedgeQuantityAlignerTest
{
    private static InstrumentRules Rules(decimal step, decimal minQuantity, decimal minNotional = 0) =>
        new(step, minQuantity, minNotional);

    private static decimal D(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("0.001", "0.01", "0.01")]
    [DataRow("0.00001", "0.001", "0.001")]
    [DataRow("0.1", "0.25", "0.5")]
    [DataRow("0.003", "0.002", "0.006")]
    [DataRow("1", "0.001", "1")]
    [DataRow("10000000", "1", "10000000")]
    public void CommonStep_ShouldBeTheLeastCommonMultiple(string left, string right, string expected)
    {
        var step = HedgeQuantityAligner.CommonStep([D(left), D(right)]);

        Assert.AreEqual(D(expected), step);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CommonStep_WithTrailingZerosInTheScale_ShouldNotInflateTheResult()
    {
        // 0.0100 与 0.01 是同一个值：位数不同不能让最小公倍数跟着放大
        Assert.AreEqual(0.01m, HedgeQuantityAligner.CommonStep([0.0100m, 0.01m]));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Align_ShouldFloorToACommonStepAndNeverExceedTheTargetNotional()
    {
        // 币安步长 0.001、OKX 步长 0.01：公共步长 0.01。10000 USDT / 60000 = 0.16666… → 0.16
        var result = HedgeQuantityAligner.Align(
            10_000m, [("币安", Rules(0.001m, 0.001m, 5m), 60_000m), ("OKX", Rules(0.01m, 0.01m), 60_000m)]);

        Assert.IsNull(result.Failure);
        Assert.AreEqual(0.16m, result.Quantity);
        Assert.AreEqual(0.01m, result.Step);
        Assert.IsLessThanOrEqualTo(10_000m, result.Quantity * 60_000m, "向下取整：不能超出用户确认的名义本金");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Align_ShouldReportTheLargestMinimumQuantityAcrossVenues()
    {
        var result = HedgeQuantityAligner.Align(
            10_000m, [("币安", Rules(0.001m, 0.001m), 60_000m), ("OKX", Rules(0.01m, 0.05m), 60_000m)]);

        Assert.AreEqual(0.05m, result.MinQuantity, "第一腿部分成交后据此判断第二腿是否还能开");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Align_BelowAVenuesMinimumQuantity_ShouldFailAndNameThatVenue()
    {
        // 名义太小：50 / 60000 = 0.00083 → 向下取到公共步长 0.01 即 0，低于任一场所的最小量
        var result = HedgeQuantityAligner.Align(
            50m, [("币安", Rules(0.001m, 0.001m), 60_000m), ("OKX", Rules(0.01m, 0.01m), 60_000m)]);

        Assert.AreEqual(0m, result.Quantity);
        StringAssert.Contains(result.Failure ?? string.Empty, "币安");
        StringAssert.Contains(result.Failure ?? string.Empty, "最小下单量");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Align_BelowAVenuesMinimumNotional_ShouldFailWithTheNotionalReason()
    {
        // Hyperliquid 最小名义 10 USDT：数量够，但 0.0001 × 60000 = 6 USDT 不到 10
        var result = HedgeQuantityAligner.Align(
            6m, [("币安", Rules(0.0001m, 0.0001m), 60_000m), ("Hyperliquid", Rules(0.0001m, 0.0001m, 10m), 60_000m)]);

        Assert.AreEqual(0m, result.Quantity);
        StringAssert.Contains(result.Failure ?? string.Empty, "Hyperliquid");
        StringAssert.Contains(result.Failure ?? string.Empty, "最小名义");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Align_ShouldCheckTheMinimumNotionalAgainstEachLegsOwnPrice()
    {
        // 两腿价差大：数量按均价 95000 折成 0.1，名义 9500 恰好等于 OKX 的最小名义（均价口径放行）；
        // 但 OKX 这条腿自己的价格是 90000，实际名义只有 9000，低于最小名义 9500，必须拒绝
        var result = HedgeQuantityAligner.Align(
            9_500m, [("币安", Rules(0.01m, 0.01m), 100_000m), ("OKX", Rules(0.01m, 0.01m, 9_500m), 90_000m)]);

        Assert.AreEqual(0m, result.Quantity);
        StringAssert.Contains(result.Failure ?? string.Empty, "OKX");
        StringAssert.Contains(result.Failure ?? string.Empty, "最小名义");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Align_WhenEveryLegMeetsItsOwnMinimumNotional_ShouldPass()
    {
        // 同样的价差，最小名义降到 9000：OKX 腿 0.1 × 90000 = 9000 恰好够
        var result = HedgeQuantityAligner.Align(
            9_500m, [("币安", Rules(0.01m, 0.01m), 100_000m), ("OKX", Rules(0.01m, 0.01m, 9_000m), 90_000m)]);

        Assert.IsNull(result.Failure);
        Assert.AreEqual(0.1m, result.Quantity);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Align_WithAVenueWhoseStepIsAMultipleOfTheOthers_ShouldUseTheCoarserStep()
    {
        // OKX 的 PEPE 一张 1000 万币：步长 10_000_000，币安步长 1 → 公共步长 10_000_000。
        // 1000 USDT / 0.00001 = 1 亿币，恰好 10 张
        var result = HedgeQuantityAligner.Align(
            1_000m, [("币安", Rules(1m, 1m), 0.00001m), ("OKX", Rules(10_000_000m, 10_000_000m), 0.00001m)]);

        Assert.IsNull(result.Failure);
        Assert.AreEqual(100_000_000m, result.Quantity);
        Assert.AreEqual(10_000_000m, result.Step);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("0.349", "0.01", "0.34")]
    [DataRow("0.5", "0.5", "0.5")]
    [DataRow("0.0049", "0.01", "0")]
    public void AlignDown_ShouldFloorToAWholeNumberOfSteps(string quantity, string step, string expected)
    {
        Assert.AreEqual(D(expected), HedgeQuantityAligner.AlignDown(D(quantity), D(step)));
    }
}
