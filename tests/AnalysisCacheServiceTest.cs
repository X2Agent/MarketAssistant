using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Services.Cache;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Settings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant;

/// <summary>
/// 分析缓存服务测试类，验证基本的读取和写入功能
/// </summary>
[TestClass]
public class AnalysisCacheServiceTest
{
    private Mock<ILogger<AnalysisCacheService>> _mockLogger = null!;
    private Mock<IUserSettingService> _mockSettingService = null!;
    private IMemoryCache _memoryCache = null!;
    private AnalysisCacheService _cacheService = null!;
    private MarketContext _marketContext = null!;
    private TemporaryDirectory _mcpDirectory = null!;
    private MCPServerConfigService _mcpConfigService = null!;

    [TestInitialize]
    public void Setup()
    {
        _mockLogger = new Mock<ILogger<AnalysisCacheService>>();
        _memoryCache = new MemoryCache(new MemoryCacheOptions());

        _mockSettingService = new Mock<IUserSettingService>();
        _mockSettingService.Setup(s => s.CurrentSetting).Returns(new UserSetting());
        var mockServiceProvider = new Mock<IServiceProvider>();
        _marketContext = new MarketContext(_mockSettingService.Object, mockServiceProvider.Object);

        _mcpDirectory = new TemporaryDirectory();
        _mcpConfigService = TestConfigServices.CreateMcpServerConfigService(_mcpDirectory);
        _cacheService = new AnalysisCacheService(
            _mockLogger.Object, _memoryCache, _marketContext, _mockSettingService.Object, _mcpConfigService);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _cacheService?.Dispose();
        _memoryCache?.Dispose();
        _mcpDirectory?.Dispose();
    }

    /// <summary>
    /// 测试缓存分析数据的写入功能
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task CacheAnalysisAsync_ShouldSaveDataSuccessfully()
    {
        // Arrange
        var assetSymbol = "AAPL";
        var analysisResult = CreateTestAnalysisReport(assetSymbol);

        // Act
        await _cacheService.CacheAnalysisAsync(assetSymbol, analysisResult);

        // Assert
        var cachedResult = await _cacheService.GetCachedAnalysisAsync(assetSymbol);
        Assert.IsNotNull(cachedResult);
        Assert.AreEqual(assetSymbol, cachedResult.AssetSymbol);
        Assert.AreEqual(InvestmentRating.Buy, cachedResult.CoordinatorResult.InvestmentRating);
    }

    /// <summary>
    /// 测试缓存分析数据的读取功能
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetCachedAnalysisAsync_ShouldReturnCorrectData()
    {
        // Arrange
        var assetSymbol = "MSFT";
        var analysisResult = CreateTestAnalysisReport(assetSymbol);
        await _cacheService.CacheAnalysisAsync(assetSymbol, analysisResult);

        // Act
        var result = await _cacheService.GetCachedAnalysisAsync(assetSymbol);

        // Assert
        Assert.IsNotNull(result);
        Assert.AreEqual(assetSymbol, result.AssetSymbol);
        Assert.AreEqual(8.5f, result.CoordinatorResult.OverallScore);
    }

    /// <summary>
    /// 测试读取不存在的缓存数据
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetCachedAnalysisAsync_WithNonExistentStock_ShouldReturnNull()
    {
        // Act
        var result = await _cacheService.GetCachedAnalysisAsync("NONEXISTENT");

        // Assert
        Assert.IsNull(result);
    }

    /// <summary>
    /// 测试缓存数据的覆盖写入功能
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task CacheAnalysisAsync_ShouldOverwriteExistingData()
    {
        // Arrange
        var assetSymbol = "GOOGL";
        var firstResult = CreateTestAnalysisReport(assetSymbol);
        firstResult.CoordinatorResult.InvestmentRating = InvestmentRating.Sell;
        var secondResult = CreateTestAnalysisReport(assetSymbol);
        secondResult.CoordinatorResult.InvestmentRating = InvestmentRating.Buy;

        // Act
        await _cacheService.CacheAnalysisAsync(assetSymbol, firstResult);
        await _cacheService.CacheAnalysisAsync(assetSymbol, secondResult);

        // Assert
        var cachedResult = await _cacheService.GetCachedAnalysisAsync(assetSymbol);
        Assert.IsNotNull(cachedResult);
        Assert.AreEqual(InvestmentRating.Buy, cachedResult.CoordinatorResult.InvestmentRating);
    }

    /// <summary>
    /// 进入分析师的 MCP 数据源会改变分析输入：勾选的分析师、工具白名单、服务器连接、启停任一变化，旧报告都不能再命中。
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("targets", DisplayName = "分析师目标变化")]
    [DataRow("whitelist", DisplayName = "工具白名单变化")]
    [DataRow("connection", DisplayName = "服务器连接变化")]
    [DataRow("disabled", DisplayName = "服务器被停用")]
    public async Task GetCachedAnalysisAsync_WhenMcpAnalystSourceChanges_ShouldInvalidate(string change)
    {
        var server = AddMcpServer("链上数据", ["OnChainAnalystAgent"], ["query_pool"]);
        await _cacheService.CacheAnalysisAsync("BTC", CreateTestAnalysisReport("BTC"));
        Assert.IsNotNull(await _cacheService.GetCachedAnalysisAsync("BTC"), "未改动配置时必须命中缓存");

        switch (change)
        {
            case "targets":
                server.AnalystTargets = ["OnChainAnalystAgent", "FundamentalAnalystAgent"];
                break;
            case "whitelist":
                server.AllowedTools = ["query_pool", "query_wallet"];
                break;
            case "connection":
                server.Arguments = "-y another-data-server";
                break;
            default:
                server.IsEnabled = false;
                break;
        }
        _mcpConfigService.AddOrUpdateConfig(server);

        Assert.IsNull(await _cacheService.GetCachedAnalysisAsync("BTC"));
    }

    /// <summary>只服务对话的 MCP 服务器（没有勾选任何分析师）不影响分析结果，改动它不应使报告缓存失效。</summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetCachedAnalysisAsync_WhenChatOnlyMcpServerChanges_ShouldKeepCache()
    {
        var chatOnly = AddMcpServer("搜索", [], ["web_search"]);
        await _cacheService.CacheAnalysisAsync("BTC", CreateTestAnalysisReport("BTC"));

        chatOnly.AllowedTools = ["web_search", "fetch_page"];
        chatOnly.Arguments = "-y other-search-server";
        _mcpConfigService.AddOrUpdateConfig(chatOnly);

        Assert.IsNotNull(await _cacheService.GetCachedAnalysisAsync("BTC"));
    }

    /// <summary>开启“允许全部工具”也改变了分析师能看到的工具，必须使旧报告失效。</summary>
    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetCachedAnalysisAsync_WhenAllowAllToolsToggles_ShouldInvalidate()
    {
        var server = AddMcpServer("链上数据", ["OnChainAnalystAgent"], ["query_pool"]);
        await _cacheService.CacheAnalysisAsync("BTC", CreateTestAnalysisReport("BTC"));

        server.AllowAllTools = true;
        _mcpConfigService.AddOrUpdateConfig(server);

        Assert.IsNull(await _cacheService.GetCachedAnalysisAsync("BTC"));
    }

    private MCPServerConfig AddMcpServer(string name, string[] analystTargets, string[] allowedTools)
    {
        var config = new MCPServerConfig
        {
            Name = name,
            Command = "npx",
            Arguments = "-y data-server",
            AnalystTargets = [.. analystTargets],
            AllowedTools = [.. allowedTools]
        };
        _mcpConfigService.AddOrUpdateConfig(config);
        return config;
    }

    private MarketAnalysisReport CreateTestAnalysisReport(string assetSymbol)
    {
        return new MarketAnalysisReport
        {
            AssetSymbol = assetSymbol,
            AnalystMessages =
            [
                new(ChatRole.Assistant, "Test content") { AuthorName = "TestAnalyst" }
            ],
            CoordinatorResult = new CoordinatorResult
            {
                InvestmentRating = InvestmentRating.Buy,
                OverallScore = 8.5f,
                TargetPrice = "180-200美元"
            }
        };
    }
}
