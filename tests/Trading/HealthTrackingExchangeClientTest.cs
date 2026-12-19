using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Exchanges;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 健康度包装器的契约（特征化测试）：能力无损转发、参数无损转发，
/// 以及作为统一埋点的 API 健康度分类；一个环境一份健康度，互不串扰。
/// </summary>
[TestClass]
public sealed class HealthTrackingExchangeClientTest
{
    private sealed record Rig(
        HealthTrackingExchangeClient Client,
        Mock<IExchangeClient> Inner,
        ApiHealthMonitor Health);

    private static Rig CreateRig()
    {
        var inner = new Mock<IExchangeClient>();
        var health = new ApiHealthMonitor();
        return new Rig(new HealthTrackingExchangeClient(inner.Object, health), inner, health);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Capabilities_ShouldComeFromTheInnerClientNotTheInterfaceDefaults()
    {
        // 接口默认值是 36 位 ID、支持追踪止损、下单响应带手续费（币安口径）；包装器若不转发，
        // OKX / Hyperliquid 环境下也会按币安的能力生成条件单 ID、把追踪止损发给不支持的交易所
        var rig = CreateRig();
        rig.Inner.SetupGet(c => c.ExchangeName).Returns("okx");
        rig.Inner.SetupGet(c => c.IsFutures).Returns(true);
        rig.Inner.SetupGet(c => c.ClientOrderIdMaxLength).Returns(32);
        rig.Inner.SetupGet(c => c.SupportsTrailingStop).Returns(false);
        rig.Inner.SetupGet(c => c.PlacementResponseOmitsCommission).Returns(true);

        Assert.AreEqual("okx", rig.Client.ExchangeName);
        Assert.IsTrue(rig.Client.IsFutures);
        Assert.AreEqual(32, rig.Client.ClientOrderIdMaxLength);
        Assert.IsFalse(rig.Client.SupportsTrailingStop);
        Assert.IsTrue(rig.Client.PlacementResponseOmitsCommission);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task PlaceOrder_ShouldForwardEveryArgumentUntouched()
    {
        var rig = CreateRig();
        var expected = new ExchangeOrderResult { OrderId = "1", Status = "NEW" };
        rig.Inner.Setup(c => c.PlaceOrderAsync(
                "BTCUSDT", OrderSide.Sell, OrderType.StopMarket, 0.5m, 100m, "MCabc", true, "BOTH", 95m, 150,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var actual = await rig.Client.PlaceOrderAsync(
            "BTCUSDT", OrderSide.Sell, OrderType.StopMarket, 0.5m, 100m, "MCabc", true, "BOTH", 95m, 150);

        Assert.AreSame(expected, actual);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Health_ShouldCountTransportFailuresOnly_EvenWhenWrappedInFriendlyException()
    {
        var rig = CreateRig();
        rig.Inner.SetupSequence(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FriendlyException("币安请求失败", new HttpRequestException("network down")))
            .ThrowsAsync(new FriendlyException("账户余额不足"))
            .ReturnsAsync(new ExchangeAccountInfo());

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => rig.Client.GetAccountInfoAsync());
        Assert.AreEqual(1, rig.Health.FailureCount, "包装在 FriendlyException 里的传输故障必须计入 API 故障");
        Assert.AreEqual(1, rig.Health.ConsecutiveFailures);

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => rig.Client.GetAccountInfoAsync());
        Assert.AreEqual(1, rig.Health.FailureCount, "业务拒绝是 API 正常工作的证据，不得计入故障");
        Assert.AreEqual(0, rig.Health.ConsecutiveFailures, "业务拒绝同样打断连续失败计数");

        await rig.Client.GetAccountInfoAsync();
        Assert.AreEqual(0, rig.Health.ConsecutiveFailures);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Health_ShouldStayIsolatedPerEnvironmentClient()
    {
        // 一个环境一份健康度：某个场所的网络故障不能让另一个环境的风控误熔断
        var failing = CreateRig();
        var healthy = CreateRig();
        failing.Inner.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network down"));
        healthy.Inner.Setup(c => c.GetAccountInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeAccountInfo());

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => failing.Client.GetAccountInfoAsync());
        await healthy.Client.GetAccountInfoAsync();

        Assert.AreEqual(1, failing.Health.ConsecutiveFailures);
        Assert.AreEqual(0, healthy.Health.FailureCount);
        Assert.AreEqual(0, healthy.Health.ConsecutiveFailures);
    }
}
