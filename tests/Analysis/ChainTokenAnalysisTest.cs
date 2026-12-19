using System.Reflection;
using MarketAssistant.Agents.Analysts.Attributes;
using MarketAssistant.Agents.MarketAnalysis;
using MarketAssistant.Applications.ChainTokens;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Services.Agents.Analysts;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.DataProviders;
using static TestMarketAssistant.Application.ChainTokenFixtures;

namespace TestMarketAssistant.Analysis;

/// <summary>
/// DEX 链上代币（<c>chain:address</c> 键）的 AI 分析分叉：分析师选择、公共上下文注入与无池时的失败。
/// 核心验收：币安标的与 A 股的行为不变，分叉只由「标的是链上代币」触发。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class ChainTokenAnalysisTest
{
    private static MarketAnalysisWorkflow CreateWorkflow(MarketType market, ChainTokenMarketService? chainTokens = null)
    {
        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(new UserSetting
        {
            CurrentMarketType = market,
            EnabledAnalystRoles = AnalystTypeRegistry.GetConcreteAnalystTypes().ToDictionary(type => type.Name, _ => true)
        });
        var marketContext = new MarketContext(settingService.Object, Mock.Of<IServiceProvider>());
        return new MarketAnalysisWorkflow(
            settingService.Object,
            Mock.Of<IAnalystAgentFactory>(),
            Mock.Of<IChatClientFactory>(),
            NullLoggerFactory.Instance,
            new AnalysisReportCache(marketContext),
            marketContext,
            new InMemoryArtifactStore(),
            chainTokens ?? CreateMarketService(),
            NullLogger<MarketAnalysisWorkflow>.Instance);
    }

    private static ChainTokenMarketService PepeMarketService() => CreateMarketService(_ => StubHttpHandler.Json(
        $"[{PairJson("ethereum", PepePool, PepeAddress, "PEPE", "WETH", "0.000003413", 5_000_000m)}]"));

    // MAAI001：InvokingContext 构造函数标记为实验性，当前没有别的方式构造调用上下文（升级 MAF 时复核）。
#pragma warning disable MAAI001
    /// <summary>经 MAF 公开的 InvokingAsync 取得注入给分析师的系统消息文本，与分析师运行时的调用路径一致。</summary>
    private static async Task<string> RenderContextAsync(MarketSnapshotContextProvider provider)
    {
        var context = await provider.InvokingAsync(
            new AIContextProvider.InvokingContext(Mock.Of<AIAgent>(), Mock.Of<AgentSession>(), new AIContext()),
            CancellationToken.None);

        return string.Join("\n", (context.Messages ?? []).Select(message => message.Text));
    }
#pragma warning restore MAAI001

    [TestMethod]
    public void GetEnabledAnalysts_ChainToken_SkipsAnalystsThatNeedBinanceData()
    {
        var workflow = CreateWorkflow(MarketType.Crypto);

        var exchangeSymbol = workflow.GetEnabledAnalysts("BTCUSDT");
        var chainToken = workflow.GetEnabledAnalysts(PepeKey);

        Assert.Contains(typeof(MarketSentimentAnalystAgent), exchangeSymbol);
        Assert.Contains(typeof(CryptoMetricsAnalystAgent), exchangeSymbol);
        Assert.DoesNotContain(typeof(MarketSentimentAnalystAgent), chainToken);
        Assert.DoesNotContain(typeof(CryptoMetricsAnalystAgent), chainToken);
        foreach (var kept in new[]
                 {
                     typeof(TechnicalAnalystAgent), typeof(FundamentalAnalystAgent),
                     typeof(NewsEventAnalystAgent), typeof(OnChainAnalystAgent)
                 })
        {
            Assert.Contains(kept, chainToken, $"{kept.Name} 对链上代币仍然适用");
        }

        // 链上代币的选择结果 = 币安标的的选择结果去掉标 [RequiresCexListing] 的分析师，不多不少
        CollectionAssert.AreEquivalent(
            exchangeSymbol.Where(type => type.GetCustomAttribute<RequiresCexListingAttribute>() is null).ToList(),
            chainToken);
    }

    [TestMethod]
    public void GetEnabledAnalysts_AShareSymbol_IsNotAffectedByTheChainTokenRule()
    {
        var types = CreateWorkflow(MarketType.AShare).GetEnabledAnalysts("600519");

        Assert.Contains(typeof(MarketSentimentAnalystAgent), types, "A 股的情绪分析师照常运行");
        Assert.DoesNotContain(typeof(CryptoMetricsAnalystAgent), types);
    }

    [TestMethod]
    public void RequiresCexListing_IsMarkedOnlyOnAnalystsBuiltOnBinanceContractData()
    {
        var marked = AnalystTypeRegistry.GetConcreteAnalystTypes()
            .Where(type => type.GetCustomAttribute<RequiresCexListingAttribute>() is not null)
            .Select(type => type.Name)
            .Order(StringComparer.Ordinal)
            .ToList();

        // 新增分析师时判断它的数据是否只对币安标的成立：成立就标注，并同步更新这份名单
        CollectionAssert.AreEqual(
            new[] { nameof(CryptoMetricsAnalystAgent), nameof(MarketSentimentAnalystAgent) },
            marked);
    }

    [TestMethod]
    public async Task AddChainTokenContextAsync_WithMainPool_InjectsIdentityPoolAndRules()
    {
        var workflow = CreateWorkflow(MarketType.Crypto, PepeMarketService());
        var provider = new MarketSnapshotContextProvider();

        await workflow.AddChainTokenContextAsync(provider, PepeKey, CancellationToken.None);
        var text = await RenderContextAsync(provider);

        Assert.Contains("DEX 链上代币（没有币安交易对）", text);
        Assert.Contains(PepeAddress, text);
        Assert.Contains("工具的 chainId 参数填 ethereum", text, "链上工具的参数要能直接从上下文取值");
        Assert.Contains("链上自报，不可信", text, "名称与符号必须标注为不可信输入");
        Assert.Contains("uniswap · PEPE/WETH", text);
        Assert.Contains("流动性 $5,000,000", text);
        Assert.Contains("### 链上代币规则", text);
        Assert.Contains("没有币安交易对", text);
    }

    [TestMethod]
    public async Task AddChainTokenContextAsync_WithoutAnyPool_FailsBeforeAnalysisWithFriendlyMessage()
    {
        var workflow = CreateWorkflow(MarketType.Crypto);

        var exception = await Assert.ThrowsExactlyAsync<FriendlyException>(
            () => workflow.AddChainTokenContextAsync(new MarketSnapshotContextProvider(), PepeKey, CancellationToken.None));

        Assert.Contains("未找到该链上代币的可用交易对", exception.Message);
    }

    [TestMethod]
    public async Task AnalyzeAsync_ChainToken_ContactsDexDataAndStopsWhenThereIsNoPool()
    {
        var requests = new List<string>();
        var workflow = CreateWorkflow(MarketType.Crypto, CreateMarketService(request =>
        {
            lock (requests)
            {
                requests.Add(request.RequestUri!.AbsoluteUri);
            }

            return StubHttpHandler.Json("[]");
        }));
        var progress = new List<AnalysisProgressEventArgs>();
        workflow.ProgressChanged += (_, args) => progress.Add(args);

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => workflow.AnalyzeAsync(PepeKey));

        Assert.IsNotEmpty(requests, "链上代币的分析先到 DexScreener 确认标的存在");
        Assert.IsFalse(progress[^1].IsInProgress, "失败时仍要发布终态事件，UI 才会停止进度");
    }

    [TestMethod]
    public async Task AnalyzeAsync_ExchangeSymbol_NeverTouchesDexData()
    {
        var requests = new List<string>();
        var workflow = CreateWorkflow(MarketType.Crypto, CreateMarketService(request =>
        {
            lock (requests)
            {
                requests.Add(request.RequestUri!.AbsoluteUri);
            }

            return StubHttpHandler.Json("[]");
        }));

        // 模型运行时与分析师工厂都是空桩，流程必然在准备阶段失败；这里只关心失败之前没有碰过链上数据源
        Exception? failure = null;
        try
        {
            await workflow.AnalyzeAsync("BTCUSDT");
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        Assert.IsNotNull(failure);
        Assert.IsEmpty(requests, "公共上下文只对链上代币注入，币安标的的分析零额外请求");
    }
}
