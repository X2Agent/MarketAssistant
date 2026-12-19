using MarketAssistant.Trading.Models;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 对冲组模型的状态判定：监控、记账、对账与平仓都只认「持有中 / 孤腿」，这条边界只在模型里定义一次。
/// </summary>
[TestClass]
public sealed class HedgeModelsTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void IsHeld_ShouldBeTrueOnlyForTheStatesThatStillHoldPositions()
    {
        var heldStates = Enum.GetValues<HedgeState>()
            .Where(state => new HedgeGroup
            {
                Id = "group",
                Kind = HedgeKind.FundingSpread,
                BaseAsset = "BTC",
                NotionalUsd = 100,
                OpenedAt = DateTimeOffset.UtcNow,
                State = state
            }.IsHeld)
            .ToArray();

        CollectionAssert.AreEquivalent(new[] { HedgeState.Open, HedgeState.Orphaned }, heldStates);
        CollectionAssert.AreEquivalent(HedgeGroup.HeldStates.ToArray(), heldStates);
    }
}
