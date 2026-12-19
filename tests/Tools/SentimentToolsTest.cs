using MarketAssistant.Agents.Tools.Abstractions;
using MarketAssistant.Agents.Tools.AShare;
using MarketAssistant.Agents.Tools.Crypto;
using MarketAssistant.Applications.Market;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services;
using MarketAssistant.DataProviders;
using MarketAssistant.DataProviders.AShare;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.Services.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace TestMarketAssistant.Tools;

/// <summary>
/// ISentimentTools 接口测试（覆盖 A股 和 虚拟币 实现）
/// </summary>
[TestClass]
[TestCategory("Integration")]
public class SentimentToolsTest
{
    private ServiceProvider? _serviceProvider;
    private ILogger<SentimentToolsTest>? _logger;
    private string? _zhiTuApiToken;

    public TestContext? TestContext { get; set; }

    [TestInitialize]
    public void Setup()
    {
        // 从环境变量读取智兔 API 令牌（不在代码中硬编码，避免提交到仓库）
        _zhiTuApiToken = Environment.GetEnvironmentVariable("ZHITU_API_TOKEN");

        var services = new ServiceCollection();

        // 注册 A 股数据提供者（ZhiTuMarketClient 等，AShareSentimentTools 构造依赖）
        services.AddAShareDataProviders();
        // BinanceMarketDataService 重构后依赖 IMemoryCache
        services.AddMemoryCache();

        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        // 注册命名 HttpClient（含 BaseAddress 与弹性策略），与生产配置一致
        // AShareSentimentTools 依赖 "Cls" 与 "ZhiTu" 命名 HttpClient
        services.AddNamedMarketHttpClients();

        // CryptoSentimentTools 依赖 BinanceMarketDataService 与跨场所衍生品汇总
        services.AddSingleton<BinanceMarketDataService>();
        services.AddSingleton<OkxClient>();
        services.AddSingleton<HyperliquidClient>();
        services.AddSingleton<IVenueDerivativesSource, BinanceDerivativesSource>();
        services.AddSingleton<IVenueDerivativesSource, OkxDerivativesSource>();
        services.AddSingleton<IVenueDerivativesSource, HyperliquidDerivativesSource>();
        services.AddSingleton<CryptoDerivativesAggregator>();

        // 通过 Mock 注入带真实 ZhiTuApiToken 的 UserSetting（避免依赖本地 Preferences 存储）
        var userSetting = new UserSetting
        {
            ZhiTuApiToken = _zhiTuApiToken ?? ""
        };
        var userSettingServiceMock = new Mock<IUserSettingService>();
        userSettingServiceMock.Setup(x => x.CurrentSetting).Returns(userSetting);
        services.AddSingleton<IUserSettingService>(userSettingServiceMock.Object);

        // 注册被测试的服务
        services.AddKeyedSingleton<ISentimentTools, AShareSentimentTools>(MarketType.AShare);
        services.AddKeyedSingleton<ISentimentTools, AShareSentimentTools>(MarketType.AShare);
        services.AddKeyedSingleton<ISentimentTools, CryptoSentimentTools>(MarketType.Crypto);
        services.AddKeyedSingleton<ISentimentTools, CryptoSentimentTools>(MarketType.Crypto);

        _serviceProvider = services.BuildServiceProvider();
        _logger = _serviceProvider.GetRequiredService<ILogger<SentimentToolsTest>>();
    }

    [TestCleanup]
    public async Task Cleanup()
    {
        if (_serviceProvider != null)
        {
            await _serviceProvider.DisposeAsync();
        }
    }

    #region A股情绪数据测试

    [TestMethod]
    [TestCategory("Integration")]
    public async Task GetFundFlowAsync_AShare_ShouldReturnValidData()
    {
        // Arrange
        var service = (AShareSentimentTools)_serviceProvider!.GetRequiredKeyedService<ISentimentTools>(MarketType.AShare);

        // Act
        var sentimentData = await service.GetFundFlowAsync("SH600519");

        // Assert - 验证真实资金流向数据（关键字段非空 + 数值合理性，证明 API 真实返回而非空对象）
        Assert.IsNotNull(sentimentData, "资金流向数据不应为空");
        Assert.IsGreaterThan(0, sentimentData.Date, $"日期应大于 0，实际: {sentimentData.Date}");
        Assert.IsTrue(sentimentData.MainFundIn > 0 || sentimentData.MainFundOut > 0,
            $"主力流入({sentimentData.MainFundIn})或主力流出({sentimentData.MainFundOut})应至少有一个大于 0");
        Assert.IsTrue(sentimentData.MainFundDiff != 0 || sentimentData.SuperFundDiff != 0 || sentimentData.LargeFundDiff != 0,
            $"主力净流入({sentimentData.MainFundDiff})、超大单净流入({sentimentData.SuperFundDiff})、大单净流入({sentimentData.LargeFundDiff})应至少有一个非零");
        // 主力 = 特大单 + 大单，勾稽关系：MainFundDiff = SuperFundDiff + LargeFundDiff
        var expectedMainDiff = sentimentData.SuperFundDiff + sentimentData.LargeFundDiff;
        Assert.IsLessThan(1m, Math.Abs(expectedMainDiff - sentimentData.MainFundDiff),
            $"主力净流入({sentimentData.MainFundDiff})应等于超大单({sentimentData.SuperFundDiff})+大单({sentimentData.LargeFundDiff})={expectedMainDiff}");

        TestContext?.WriteLine($"SH600519 日期: {sentimentData.Date}, 主力净流入: {sentimentData.MainFundDiff}, " +
            $"超大单: {sentimentData.SuperFundDiff}, 大单: {sentimentData.LargeFundDiff}, " +
            $"中单: {sentimentData.MediumFundDiff}, 小单: {sentimentData.LittleFundDiff}, " +
            $"3日主力: {sentimentData.MainFund3}, 5日主力: {sentimentData.MainFund5}");
    }

    #endregion

    #region 虚拟币情绪数据测试

    [TestMethod]
    [TestCategory("Integration")]
    public async Task GetFundingRateAsync_Crypto_ShouldReturnValidData()
    {
        // Arrange
        var service = (CryptoSentimentTools)_serviceProvider!.GetRequiredKeyedService<ISentimentTools>(MarketType.Crypto);

        // Act
        var fundingRateHistory = await service.GetFundingRateAsync("BTC");

        // Assert
        Assert.IsNotNull(fundingRateHistory);
        Assert.IsNotNull(fundingRateHistory.Symbol);
        Assert.Contains("BTC", fundingRateHistory.Symbol, $"期望符号包含 BTC，实际为 {fundingRateHistory.Symbol}");
        Assert.IsGreaterThan(0, fundingRateHistory.CurrentFundingTime, "当前费率时间应大于 0");
        Assert.IsGreaterThan(0, fundingRateHistory.NextFundingTime, "下次结算时间应大于 0");
        Assert.IsGreaterThan(fundingRateHistory.CurrentFundingTime, fundingRateHistory.NextFundingTime, "下次结算时间应晚于当前时间");
        Assert.IsNotNull(fundingRateHistory.History);
        Assert.IsNotEmpty(fundingRateHistory.History, "历史数据应至少有 1 条记录");
        Assert.IsLessThanOrEqualTo(30, fundingRateHistory.History.Count, "历史数据不应超过请求的 limit");

        _logger?.LogInformation(
            "当前费率: {CurrentRate}%, 平均费率: {AverageRate}%, 历史记录数: {Count}",
            fundingRateHistory.CurrentRate,
            fundingRateHistory.AverageRate,
            fundingRateHistory.History.Count);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task GetGlobalLongShortRatioAsync_Crypto_ShouldReturnValidData()
    {
        // Arrange
        var service = (CryptoSentimentTools)_serviceProvider!.GetRequiredKeyedService<ISentimentTools>(MarketType.Crypto);

        // Act
        var result = await service.GetGlobalLongShortRatioAsync("BTC");

        // Assert
        Assert.IsNotNull(result);
        Assert.Contains("BTC", result.Symbol, $"Symbol 应包含 BTC，实际: {result.Symbol}");
        Assert.IsGreaterThan(0, result.CurrentLongRatio, $"当前多头占比应 > 0，实际: {result.CurrentLongRatio}");
        Assert.IsGreaterThan(0, result.CurrentShortRatio, $"当前空头占比应 > 0，实际: {result.CurrentShortRatio}");
        // 多头 + 空头占比应接近 100%
        Assert.IsLessThan(1m, Math.Abs(result.CurrentLongRatio + result.CurrentShortRatio - 100m),
            $"多头({result.CurrentLongRatio}) + 空头({result.CurrentShortRatio}) 占比应接近 100%");
        Assert.IsNotEmpty(result.History, "历史数据不应为空");

        // 验证历史数据点的不变式：多空占比互补 + 时间戳递增有效
        foreach (var point in result.History)
        {
            Assert.IsTrue(point.LongRatio > 0 && point.ShortRatio > 0,
                $"历史点多空占比应 > 0，Long={point.LongRatio}, Short={point.ShortRatio}");
            Assert.IsLessThan(1m, Math.Abs(point.LongRatio + point.ShortRatio - 100m),
                $"历史点多空占比应互补，Long={point.LongRatio}, Short={point.ShortRatio}");
            Assert.IsGreaterThan(0, point.Timestamp, $"历史点时间戳应 > 0，实际: {point.Timestamp}");
        }

        _logger?.LogInformation("全球多空比: {Symbol} 当前多={Long}% 空={Short}% 比率={Ratio} 历史={Count}",
            result.Symbol, result.CurrentLongRatio, result.CurrentShortRatio, result.CurrentRatio, result.History.Count);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task GetTopTraderAccountRatioAsync_Crypto_ShouldReturnValidData()
    {
        // Arrange
        var service = (CryptoSentimentTools)_serviceProvider!.GetRequiredKeyedService<ISentimentTools>(MarketType.Crypto);

        // Act
        var result = await service.GetTopTraderAccountRatioAsync("BTC");

        // Assert
        Assert.IsNotNull(result);
        Assert.Contains("BTC", result.Symbol, $"Symbol 应包含 BTC，实际: {result.Symbol}");
        Assert.IsTrue(result.CurrentLongRatio > 0 && result.CurrentShortRatio > 0,
            $"头部账户多空占比应 > 0，多={result.CurrentLongRatio}, 空={result.CurrentShortRatio}");
        Assert.IsLessThan(1m, Math.Abs(result.CurrentLongRatio + result.CurrentShortRatio - 100m),
            $"头部账户多空占比应接近 100%，多={result.CurrentLongRatio}, 空={result.CurrentShortRatio}");
        Assert.IsNotEmpty(result.History, "历史数据不应为空");

        foreach (var point in result.History)
        {
            Assert.IsTrue(point.LongRatio > 0 && point.ShortRatio > 0,
                $"历史点多空占比应 > 0，Long={point.LongRatio}, Short={point.ShortRatio}");
        }

        _logger?.LogInformation("头部账户多空比: {Symbol} 多={Long}% 空={Short}% 历史={Count}",
            result.Symbol, result.CurrentLongRatio, result.CurrentShortRatio, result.History.Count);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task GetTopTraderPositionRatioAsync_Crypto_ShouldReturnValidData()
    {
        // Arrange
        var service = (CryptoSentimentTools)_serviceProvider!.GetRequiredKeyedService<ISentimentTools>(MarketType.Crypto);

        // Act
        var result = await service.GetTopTraderPositionRatioAsync("BTC");

        // Assert
        Assert.IsNotNull(result);
        Assert.Contains("BTC", result.Symbol, $"Symbol 应包含 BTC，实际: {result.Symbol}");
        Assert.IsTrue(result.CurrentLongRatio > 0 && result.CurrentShortRatio > 0,
            $"头部持仓多空占比应 > 0，多={result.CurrentLongRatio}, 空={result.CurrentShortRatio}");
        Assert.IsLessThan(1m, Math.Abs(result.CurrentLongRatio + result.CurrentShortRatio - 100m),
            $"头部持仓多空占比应接近 100%，多={result.CurrentLongRatio}, 空={result.CurrentShortRatio}");
        Assert.IsNotEmpty(result.History, "历史数据不应为空");

        foreach (var point in result.History)
        {
            Assert.IsTrue(point.LongRatio > 0 && point.ShortRatio > 0,
                $"历史点多空占比应 > 0，Long={point.LongRatio}, Short={point.ShortRatio}");
        }

        _logger?.LogInformation("头部持仓多空比: {Symbol} 多={Long}% 空={Short}% 历史={Count}",
            result.Symbol, result.CurrentLongRatio, result.CurrentShortRatio, result.History.Count);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task GetOpenInterestAsync_Crypto_ShouldReturnValidData()
    {
        // Arrange
        var service = (CryptoSentimentTools)_serviceProvider!.GetRequiredKeyedService<ISentimentTools>(MarketType.Crypto);

        // Act
        var result = await service.GetOpenInterestAsync("BTC");

        // Assert
        Assert.IsNotNull(result);
        Assert.Contains("BTC", result.Symbol, $"Symbol 应包含 BTC，实际: {result.Symbol}");
        Assert.IsGreaterThan(0, result.CurrentOpenInterest, $"当前持仓量应 > 0，实际: {result.CurrentOpenInterest}");
        Assert.IsGreaterThan(0, result.CurrentOpenInterestValue, $"当前持仓价值应 > 0，实际: {result.CurrentOpenInterestValue}");
        Assert.IsGreaterThan(0, result.CurrentTimestamp, $"当前时间戳应 > 0，实际: {result.CurrentTimestamp}");
        Assert.IsTrue(result.History.Count > 0, "历史数据不应为空");

        // 验证历史数据点：持仓量与持仓价值均 > 0
        foreach (var point in result.History)
        {
            Assert.IsGreaterThan(0, point.SumOpenInterest, $"历史点持仓量应 > 0，实际: {point.SumOpenInterest}");
            Assert.IsGreaterThan(0, point.SumOpenInterestValue, $"历史点持仓价值应 > 0，实际: {point.SumOpenInterestValue}");
            Assert.IsGreaterThan(0, point.Timestamp, $"历史点时间戳应 > 0，实际: {point.Timestamp}");
        }

        _logger?.LogInformation("持仓量: {Symbol} 当前={OI} 价值={Value} 历史={Count}",
            result.Symbol, result.CurrentOpenInterest, result.CurrentOpenInterestValue, result.History.Count);
    }

    #endregion
}
