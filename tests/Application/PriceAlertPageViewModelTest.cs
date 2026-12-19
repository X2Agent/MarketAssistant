using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Assets.Models;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.Applications.Favorites;
using MarketAssistant.Applications.PriceAlert;
using MarketAssistant.Applications.Settings;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.AShare;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Settings;
using MarketAssistant.ViewModels;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Application;

/// <summary>
/// 告警页结构：默认规则视图、经页头进入全部历史下钻、返回时才标记已读；
/// 无规则时创建表单默认展开引导新建。告警中心用替身，规则服务用临时库。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class PriceAlertPageViewModelTest
{
    private TemporaryDirectory _directory = null!;
    private string _dbPath = null!;
    private Mock<IAlertCenterService> _alertCenter = null!;
    private PriceAlertService _alertService = null!;

    [TestInitialize]
    public void Setup()
    {
        _directory = new TemporaryDirectory();
        _dbPath = Path.Combine(_directory.Path, "market.db");

        _alertCenter = new Mock<IAlertCenterService>();
        _alertCenter
            .Setup(service => service.GetRecentAlertsAsync(
                It.IsAny<MarketType>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<AlertEvent>)[]);
        _alertCenter
            .Setup(service => service.GetUnreadCountAsync(
                It.IsAny<MarketType>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(2);
        _alertCenter
            .Setup(service => service.MarkAllReadAsync(
                It.IsAny<MarketType>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _alertService = CreateAlertService();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        await _alertService.DisposeAsync();
        _directory.Dispose();
    }

    [TestMethod]
    public async Task HistoryDrilldown_ShouldMarkAllReadOnlyWhenLeavingHistory()
    {
        using var viewModel = CreateViewModel();

        Assert.IsTrue(viewModel.IsRulesVisible);
        Assert.IsFalse(viewModel.IsHistoryVisible);

        viewModel.ShowAllHistoryCommand.Execute(null);
        Assert.IsTrue(viewModel.IsHistoryVisible);
        Assert.IsFalse(viewModel.IsRulesVisible);
        _alertCenter.Verify(
            service => service.MarkAllReadAsync(
                It.IsAny<MarketType>(), It.IsAny<CancellationToken>()), Times.Never,
            "进入历史时不得标记已读，否则用户分不出哪些是新告警");

        viewModel.BackToRulesCommand.Execute(null);
        Assert.IsTrue(viewModel.IsRulesVisible);
        // BackToRules 经 MarkAllReadCommand 异步落标，轮询等待其执行
        for (var i = 0; i < 50; i++)
        {
            try
            {
                _alertCenter.Verify(
                    service => service.MarkAllReadAsync(
                        It.IsAny<MarketType>(), It.IsAny<CancellationToken>()), Times.Once);
                return;
            }
            catch (MockException) when (i < 49)
            {
                await Task.Delay(50);
            }
        }
    }

    [TestMethod]
    public async Task UnreadCount_ShouldSurfaceOnAllHistoryButton()
    {
        using var viewModel = CreateViewModel();

        Assert.IsTrue(await TestWait.WaitUntilAsync(() => viewModel.UnreadAlertCount == 2, TimeSpan.FromSeconds(2)), "等待条件超时未成立");

        Assert.AreEqual("全部历史（2 未读）", viewModel.AllHistoryButtonText);
    }

    [TestMethod]
    public async Task NoRules_CreateForm_ShouldDefaultToExpanded()
    {
        using var viewModel = CreateViewModel();

        Assert.IsTrue(await TestWait.WaitUntilAsync(() => viewModel.IsCreateFormExpanded, TimeSpan.FromSeconds(2)), "等待条件超时未成立");

        Assert.IsTrue(viewModel.IsCreateFormExpanded);
    }

    private PriceAlertPageViewModel CreateViewModel()
    {
        var settings = new Mock<IUserSettingService>();
        settings.SetupGet(service => service.CurrentSetting).Returns(new UserSetting());

        var marketContext = new MarketContext(
            settings.Object, new ServiceCollection().BuildServiceProvider());

        return new PriceAlertPageViewModel(
            _alertService,
            marketContext,
            Mock.Of<IDialogService>(),
            settings.Object,
            _alertCenter.Object,
            NullLogger<PriceAlertPageViewModel>.Instance);
    }

    private PriceAlertService CreateAlertService()
    {
        var favorites = new Mock<IFavoriteService>();
        favorites.Setup(service => service.GetFavoritesCodesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<FavoriteAsset>());
        var services = new ServiceCollection();
        services.AddKeyedSingleton(MarketType.Crypto, favorites.Object);
        services.AddKeyedSingleton(MarketType.AShare, favorites.Object);

        var settings = new Mock<IUserSettingService>();
        settings.SetupGet(service => service.CurrentSetting).Returns(new UserSetting());

        var httpFactory = Mock.Of<IHttpClientFactory>();
        var chainTokens = new ChainTokenMarketService(
            new DexScreenerClient(httpFactory, NullLogger<DexScreenerClient>.Instance),
            new GeckoTerminalClient(httpFactory, NullLogger<GeckoTerminalClient>.Instance),
            new MemoryCache(new MemoryCacheOptions()));

        return new PriceAlertService(
            new BinanceWebSocketService(NullLogger<BinanceWebSocketService>.Instance),
            _alertCenter.Object,
            settings.Object,
            new ClsQuoteClient(httpFactory),
            chainTokens,
            new AlertRuleSymbolResolver(services.BuildServiceProvider(), NullLogger<AlertRuleSymbolResolver>.Instance),
            NullLogger<PriceAlertService>.Instance,
            _dbPath,
            chainTokenPollingInterval: TimeSpan.FromHours(1));
    }

}
