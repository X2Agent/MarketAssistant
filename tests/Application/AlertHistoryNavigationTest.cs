using CommunityToolkit.Mvvm.Messaging;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Settings;
using MarketAssistant.ViewModels;
using MarketAssistant.ViewModels.Trading;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace TestMarketAssistant.Application;

/// <summary>
/// 告警历史的「查看雷达」：只有套利雷达机会告警提供入口，点击后打开交易台的套利雷达页签（只是导航，不涉及下单）。
/// </summary>
[TestClass]
public sealed class AlertHistoryNavigationTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void IsOpportunity_ShouldOnlyBeTrueForOpportunitySource()
    {
        Assert.IsTrue(new AlertEvent { Source = AlertSource.Opportunity }.IsOpportunity);

        foreach (var source in new[] { AlertSource.PriceAlert, AlertSource.Risk, AlertSource.Signal, AlertSource.System })
            Assert.IsFalse(new AlertEvent { Source = source }.IsOpportunity, $"{source} 告警不应出现「查看雷达」");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ShowRadar_ShouldOpenTradingDeskOnRadarTab()
    {
        var alertCenter = new Mock<IAlertCenterService>();
        alertCenter
            .Setup(service => service.GetRecentAlertsAsync(
                It.IsAny<MarketType>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<AlertEvent>)[]);
        var settings = new Mock<IUserSettingService>();
        settings.SetupGet(service => service.CurrentSetting)
            .Returns(new UserSetting { CurrentMarketType = MarketType.Crypto });
        var marketContext = new MarketContext(settings.Object, new ServiceCollection().BuildServiceProvider());
        using var viewModel = new AlertHistoryViewModel(alertCenter.Object, marketContext);
        var opportunity = new AlertEvent { Source = AlertSource.Opportunity, MarketType = MarketType.Crypto };
        var recipient = new object();
        NavigationMessage? received = null;
        WeakReferenceMessenger.Default.Register<object, NavigationMessage>(recipient, (_, message) => received = message);

        try
        {
            viewModel.ShowRadarCommand.Execute(opportunity);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(recipient);
        }

        Assert.IsNotNull(received);
        Assert.AreEqual("Trading", received.PageName);
        Assert.AreEqual(TradingDeskTab.Radar, received.Parameter);
    }
}
