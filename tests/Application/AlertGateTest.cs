using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Infrastructure.Core;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class AlertGateTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void Activate_ShouldGateSymbolUntilDeactivated()
    {
        var gate = new AlertGate();

        Assert.IsFalse(gate.IsGated(MarketType.Crypto, "BTCUSDT"));

        gate.Activate(MarketType.Crypto, "btcusdt");
        Assert.IsTrue(gate.IsGated(MarketType.Crypto, "BTCUSDT"));

        gate.Deactivate(MarketType.Crypto, "BTCUSDT");
        Assert.IsFalse(gate.IsGated(MarketType.Crypto, "BTCUSDT"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void MultipleActivations_ShouldRequireMatchingDeactivations()
    {
        var gate = new AlertGate();

        gate.Activate(MarketType.Crypto, "BTCUSDT");
        gate.Activate(MarketType.Crypto, "BTCUSDT");
        gate.Deactivate(MarketType.Crypto, "BTCUSDT");

        // 还有一条生效中的告警，仍处于联动状态
        Assert.IsTrue(gate.IsGated(MarketType.Crypto, "BTCUSDT"));

        gate.Deactivate(MarketType.Crypto, "BTCUSDT");
        Assert.IsFalse(gate.IsGated(MarketType.Crypto, "BTCUSDT"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void Gate_ShouldBePerMarketAndSymbol()
    {
        var gate = new AlertGate();

        gate.Activate(MarketType.Crypto, "BTCUSDT");

        Assert.IsFalse(gate.IsGated(MarketType.AShare, "BTCUSDT"));
        Assert.IsFalse(gate.IsGated(MarketType.Crypto, "ETHUSDT"));
        Assert.IsFalse(gate.IsGated(MarketType.Crypto, ""));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ScopedGate_ShouldOnlyGateItsOwnScope()
    {
        // 强平预警属于具体账户：OKX 账户的门只拦 OKX 环境的订单
        var gate = new AlertGate();
        gate.Activate(MarketType.Crypto, "BTCUSDT", "crypto-okx-live-futures");

        Assert.IsTrue(gate.IsGated(MarketType.Crypto, "BTCUSDT", "crypto-okx-live-futures"));
        Assert.IsFalse(gate.IsGated(MarketType.Crypto, "BTCUSDT", "crypto-live-futures"), "另一个环境不受影响");
        Assert.IsFalse(gate.IsGated(MarketType.Crypto, "BTCUSDT"), "不带作用域的查询只看标的级门，不看某个环境的门");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SymbolLevelGate_ShouldGateEveryScope()
    {
        // 标的级门（如价格告警，作用域为空）对所有交易环境生效，与此前行为一致
        var gate = new AlertGate();
        gate.Activate(MarketType.Crypto, "BTCUSDT");

        Assert.IsTrue(gate.IsGated(MarketType.Crypto, "BTCUSDT", "crypto-okx-live-futures"));
        Assert.IsTrue(gate.IsGated(MarketType.Crypto, "BTCUSDT", "crypto-live-futures"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DeactivatingOneScope_ShouldNotReleaseAnotherScope()
    {
        var gate = new AlertGate();
        gate.Activate(MarketType.Crypto, "BTCUSDT", "crypto-okx-live-futures");
        gate.Activate(MarketType.Crypto, "BTCUSDT", "crypto-live-futures");

        gate.Deactivate(MarketType.Crypto, "BTCUSDT", "crypto-okx-live-futures");

        Assert.IsFalse(gate.IsGated(MarketType.Crypto, "BTCUSDT", "crypto-okx-live-futures"));
        Assert.IsTrue(gate.IsGated(MarketType.Crypto, "BTCUSDT", "crypto-live-futures"), "解除一个环境的门不得放开另一个环境");
    }
}

[TestClass]
public sealed class AShareTradingHoursTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void Weekend_ShouldNotBeTradingSession()
    {
        // 2026-01-03（周六）14:00 北京时间 = 06:00 UTC
        var saturdayAfternoonUtc = new DateTime(2026, 1, 3, 6, 0, 0, DateTimeKind.Utc);

        Assert.IsFalse(AShareTradingHours.IsTradingSession(saturdayAfternoonUtc));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void MorningSession_ShouldBeTradingSession()
    {
        // 2026-01-05（周一）10:00 北京时间 = 02:00 UTC
        var mondayMorningUtc = new DateTime(2026, 1, 5, 2, 0, 0, DateTimeKind.Utc);

        Assert.IsTrue(AShareTradingHours.IsTradingSession(mondayMorningUtc));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void LunchBreak_ShouldNotBeTradingSession()
    {
        // 2026-01-05（周一）12:30 北京时间 = 04:30 UTC
        var lunchBreakUtc = new DateTime(2026, 1, 5, 4, 30, 0, DateTimeKind.Utc);

        Assert.IsFalse(AShareTradingHours.IsTradingSession(lunchBreakUtc));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void AfternoonSession_ShouldBeTradingSession()
    {
        // 2026-01-05（周一）14:59 北京时间 = 06:59 UTC
        var nearCloseUtc = new DateTime(2026, 1, 5, 6, 59, 0, DateTimeKind.Utc);

        Assert.IsTrue(AShareTradingHours.IsTradingSession(nearCloseUtc));

        // 15:01 已收盘
        var afterCloseUtc = new DateTime(2026, 1, 5, 7, 1, 0, DateTimeKind.Utc);
        Assert.IsFalse(AShareTradingHours.IsTradingSession(afterCloseUtc));
    }
}
