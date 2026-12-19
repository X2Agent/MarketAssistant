using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 对冲开仓的人审确认：批准框展示的内容（两条腿按开仓顺序、各自环境与动作、实时重估、最坏损失）、
/// 以及确认服务的 fail-closed 语义——只有用户批准才开仓，拒绝、没有确认入口都不下单。
/// 确认服务接在真实的对冲服务上（假交易所），弹窗是替身。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class HedgeApprovalTest
{
    private static readonly TradingEnvironment BinanceFutures = new(TradingVenue.Binance, TradingMode.LiveFutures);
    private static readonly TradingEnvironment BinanceFuturesTestnet = new(TradingVenue.Binance, TradingMode.FuturesTestnet);
    private static readonly TradingEnvironment BinanceSpot = new(TradingVenue.Binance, TradingMode.LiveSpot);
    private static readonly TradingEnvironment OkxFutures = new(TradingVenue.Okx, TradingMode.LiveFutures);
    private static readonly TradingEnvironment OkxFuturesTestnet = new(TradingVenue.Okx, TradingMode.FuturesTestnet);

    private static readonly DateTimeOffset Deadline = DateTimeOffset.UtcNow.AddSeconds(60);

    private static HedgeConfirmationRequest FundingSpread(
        decimal? radarNetAnnualizedPercent = 38.5m, IReadOnlyList<string>? warnings = null) => new(
        HedgeKind.FundingSpread,
        "BTC",
        [
            new HedgeConfirmationLeg(OkxFutures, "BTCUSDT", OrderSide.Sell, 0.04m, 50_000m, 200m, 9.6m),
            new HedgeConfirmationLeg(BinanceFutures, "BTCUSDT", OrderSide.Buy, 0.04m, 50_010m, 200.04m, 9.6m)
        ],
        radarNetAnnualizedPercent,
        36.2m,
        4.5m,
        warnings ?? []);

    private static Mock<IDialogService> DialogAnswering(bool approved, Action<HedgeApprovalRequest, CancellationToken>? onShown = null)
    {
        var dialog = new Mock<IDialogService>();
        dialog.Setup(d => d.ShowHedgeApprovalAsync(It.IsAny<HedgeApprovalRequest>(), It.IsAny<CancellationToken>()))
            .Callback<HedgeApprovalRequest, CancellationToken>((request, token) => onShown?.Invoke(request, token))
            .ReturnsAsync(approved);
        return dialog;
    }

    [TestMethod]
    public void From_ShouldDescribeEachLegInOpeningOrderWithItsEnvironmentAndAction()
    {
        var request = HedgeApprovalRequest.From(FundingSpread(), Deadline);

        Assert.HasCount(2, request.Legs);
        var first = request.Legs[0];
        Assert.AreEqual("OKX 实盘合约", first.EnvironmentText);
        Assert.AreEqual("开空", first.ActionText);
        Assert.IsFalse(first.IsBuy);
        Assert.AreEqual(2_000m, first.NotionalUsd, "名义 = 数量 × 参考价");
        StringAssert.Contains(first.RequirementText, "占用保证金约 200.00 USDT");
        StringAssert.Contains(first.RequirementText, "强平距离粗估约 9.6%");
        var second = request.Legs[1];
        Assert.AreEqual("开多", second.ActionText);
        Assert.IsTrue(second.IsBuy);
        Assert.AreEqual(Deadline, request.Deadline);
    }

    [TestMethod]
    public void From_ShouldShowRadarExpectationAndRevaluedReturnSideBySide()
    {
        var request = HedgeApprovalRequest.From(FundingSpread(radarNetAnnualizedPercent: 38.5m), Deadline);

        StringAssert.Contains(request.RadarText, "+38.5%");
        StringAssert.Contains(request.RevaluedText, "+36.2%");
        StringAssert.Contains(request.WorstCaseText, "4.50 USDT");
        StringAssert.Contains(request.Summary, "BTC");
    }

    [TestMethod]
    public void From_ForAGroupNotCreatedFromTheRadar_ShouldSayThereIsNoRadarExpectation()
    {
        var request = HedgeApprovalRequest.From(FundingSpread(radarNetAnnualizedPercent: null), Deadline);

        StringAssert.Contains(request.RadarText, "没有雷达预期");
    }

    [TestMethod]
    public void From_ForASpotLeg_ShouldNameTheSpotFundsInsteadOfMarginAndLiquidation()
    {
        var confirmation = new HedgeConfirmationRequest(
            HedgeKind.SpotPerpCarry,
            "BTC",
            [
                new HedgeConfirmationLeg(OkxFutures, "BTCUSDT", OrderSide.Sell, 0.04m, 50_000m, 200m, 9.6m),
                new HedgeConfirmationLeg(BinanceSpot, "BTCUSDT", OrderSide.Buy, 0.04m, 50_000m, 2_000m, null)
            ],
            45m, 40m, 4.5m, []);

        var spot = HedgeApprovalRequest.From(confirmation, Deadline).Legs[1];

        Assert.AreEqual("买入现货", spot.ActionText);
        StringAssert.Contains(spot.RequirementText, "需要约 2,000.00 USDT 的现货资金");
        Assert.IsFalse(spot.RequirementText.Contains("强平"), "现货腿没有强平价");
    }

    [TestMethod]
    public void From_ShouldMarkTheRequestAsTestnetOnlyWhenEveryLegIsInATestEnvironment()
    {
        var live = HedgeApprovalRequest.From(FundingSpread(), Deadline);
        var testnet = HedgeApprovalRequest.From(
            new HedgeConfirmationRequest(
                HedgeKind.FundingSpread,
                "BTC",
                [
                    new HedgeConfirmationLeg(OkxFuturesTestnet, "BTCUSDT", OrderSide.Sell, 0.04m, 50_000m, 200m, 9.6m),
                    new HedgeConfirmationLeg(BinanceFuturesTestnet, "BTCUSDT", OrderSide.Buy, 0.04m, 50_000m, 200m, 9.6m)
                ],
                null, 36.2m, 4.5m, []),
            Deadline);

        Assert.IsFalse(live.IsTestnet);
        Assert.AreEqual("实盘（真实资金）", live.EnvironmentText);
        Assert.IsTrue(testnet.IsTestnet);
        Assert.AreEqual("测试环境（虚拟资金）", testnet.EnvironmentText);
    }

    [TestMethod]
    public void From_ShouldCarryTheRiskWarningsThrough()
    {
        string[] warnings = ["OKX 实盘合约 的 BTCUSDT 存在触发中的紧急告警，请先确认风险再批准"];

        var request = HedgeApprovalRequest.From(FundingSpread(warnings: warnings), Deadline);

        Assert.IsTrue(request.HasWarnings);
        Assert.AreSequenceEqual(warnings, request.Warnings.ToList());
        Assert.IsFalse(HedgeApprovalRequest.From(FundingSpread(), Deadline).HasWarnings);
    }

    [TestMethod]
    public async Task Confirmation_WhenTheUserApproves_ShouldShowBothLegsWithATimeoutAndThenOpenTheGroup()
    {
        using var rig = new HedgeRig(subscribeConfirmation: false);
        HedgeApprovalRequest? shown = null;
        var token = CancellationToken.None;
        var dialog = DialogAnswering(approved: true, (request, cancellationToken) => (shown, token) = (request, cancellationToken));
        var notifications = new Mock<INotificationService>();
        using var confirmation = new HedgeConfirmationService(
            rig.Service, dialog.Object, notifications.Object, NullLogger<HedgeConfirmationService>.Instance);

        var result = await rig.Service.OpenAsync(rig.FundingSpreadPlan());

        Assert.IsTrue(result.Success, result.Message);
        Assert.IsNotNull(shown);
        Assert.HasCount(2, shown.Legs);
        CollectionAssert.AreEquivalent(
            new[] { "Binance 实盘合约", "OKX 实盘合约" }, shown.Legs.Select(leg => leg.EnvironmentText).ToArray());
        Assert.IsTrue(token.CanBeCanceled, "超时要靠取消令牌主动关掉窗口，否则窗口留在屏幕上、用户点批准的结果被丢弃");
        Assert.IsTrue(shown.Deadline > DateTimeOffset.UtcNow.AddSeconds(50), "倒计时按 60 秒展示");
        notifications.Verify(n => n.ShowWarning(It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        Assert.IsNotEmpty(rig.Binance.Placed);
        Assert.IsNotEmpty(rig.Okx.Placed);
    }

    [TestMethod]
    public async Task Confirmation_WhenTheUserRefuses_ShouldNotPlaceAnyOrderAndWarnTheUser()
    {
        using var rig = new HedgeRig(subscribeConfirmation: false);
        var dialog = DialogAnswering(approved: false);
        var notifications = new Mock<INotificationService>();
        using var confirmation = new HedgeConfirmationService(
            rig.Service, dialog.Object, notifications.Object, NullLogger<HedgeConfirmationService>.Instance);

        var result = await rig.Service.OpenAsync(rig.FundingSpreadPlan());

        Assert.IsFalse(result.Success);
        Assert.IsTrue(result.UserDeclined);
        Assert.IsEmpty(rig.Binance.Placed, "拒绝时不能有任何订单发出");
        Assert.IsEmpty(rig.Okx.Placed);
        notifications.Verify(n => n.ShowWarning("已拒绝对冲开仓：BTC", It.IsAny<int>()), Times.Once);
    }

    [TestMethod]
    public async Task Confirmation_AfterTheServiceIsDisposed_ShouldRejectBecauseNobodyCanApprove()
    {
        using var rig = new HedgeRig(subscribeConfirmation: false);
        var dialog = DialogAnswering(approved: true);
        var confirmation = new HedgeConfirmationService(
            rig.Service, dialog.Object, Mock.Of<INotificationService>(), NullLogger<HedgeConfirmationService>.Instance);
        confirmation.Dispose();

        var result = await rig.Service.OpenAsync(rig.FundingSpreadPlan());

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Message, "没有确认入口");
        dialog.Verify(d => d.ShowHedgeApprovalAsync(It.IsAny<HedgeApprovalRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.IsEmpty(rig.Binance.Placed);
    }
}
