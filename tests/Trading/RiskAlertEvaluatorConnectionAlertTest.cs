using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 行情连接告警归属某个交易环境：多场所各有自己的价格源后，「行情连接中断」必须说清是哪个环境、
/// 并只对该环境的联动门（告警 Scope）生效，不能再是一条含糊的全局告警。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class RiskAlertEvaluatorConnectionAlertTest
{
    private static (RiskAlertEvaluator Evaluator, List<AlertEvent> Alerts) CreateRig(TradingEnvironment environment)
    {
        var data = new Mock<TradingDataService>(environment, NullLogger<TradingDataService>.Instance);

        var alerts = new List<AlertEvent>();
        var alertCenter = new Mock<IAlertCenterService>();
        alertCenter.Setup(a => a.RaiseAlertAsync(It.IsAny<AlertEvent>(), It.IsAny<CancellationToken>()))
            .Callback<AlertEvent, CancellationToken>((alert, _) => alerts.Add(alert))
            .Returns(Task.CompletedTask);

        var client = new Mock<IExchangeClient>();
        var portfolio = new Mock<CryptoPortfolioService>(
            null!, null!, null!, null!, NullLogger<CryptoPortfolioService>.Instance);
        var liquidation = new LiquidationRiskEvaluator(
            client.Object, data.Object, alertCenter.Object, NullLogger<LiquidationRiskEvaluator>.Instance);
        var evaluator = new RiskAlertEvaluator(
            alertCenter.Object, data.Object, portfolio.Object, liquidation, NullLogger<RiskAlertEvaluator>.Instance);
        return (evaluator, alerts);
    }

    [TestMethod]
    public async Task InterruptedAndRestoredAlerts_ShouldNameTheEnvironmentAndBeScopedToIt()
    {
        var okxDemo = new TradingEnvironment(TradingVenue.Okx, TradingMode.FuturesTestnet);
        var (evaluator, alerts) = CreateRig(okxDemo);

        await evaluator.NotifyConnectionInterruptedSafeAsync();
        await evaluator.NotifyConnectionRestoredSafeAsync();

        Assert.HasCount(2, alerts);
        var displayName = TradingEnvironmentService.GetDisplayName(okxDemo);
        var scope = TradingEnvironmentKeys.From(okxDemo);
        Assert.AreEqual(AlertLevel.Critical, alerts[0].Level);
        Assert.AreEqual(AlertLevel.Info, alerts[1].Level);
        foreach (var alert in alerts)
        {
            Assert.AreEqual(scope, alert.Scope, "连接告警只应联动该环境自己的策略，不得是全局告警");
            StringAssert.Contains(alert.Content, displayName);
        }
    }

    [TestMethod]
    public async Task RestoredWithoutPriorInterruption_ShouldNotRaiseAnything()
    {
        var (evaluator, alerts) = CreateRig(new TradingEnvironment(TradingVenue.Hyperliquid, TradingMode.LiveFutures));

        await evaluator.NotifyConnectionRestoredSafeAsync();

        Assert.IsEmpty(alerts);
    }
}
