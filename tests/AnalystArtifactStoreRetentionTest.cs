using MarketAssistant.Services.Agents.MarketAnalysis.Artifacts;

namespace TestMarketAssistant;

/// <summary>
/// 分析师产物保留期：超过 30 天的 Run 目录在启动清理时整个删除，期内的 Run 原样保留。
/// </summary>
[TestClass]
public sealed class AnalystArtifactStoreRetentionTest
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "artifact-retention-" + Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task PruneExpired_RemovesOnlyRunsOlderThanRetention()
    {
        var store = new FileAnalystArtifactStore(_root);
        var expiredRun = Guid.NewGuid();
        var withinRetentionRun = Guid.NewGuid();
        var recentRun = Guid.NewGuid();
        await store.SaveAsync(expiredRun, "FundamentalAnalyst", "过期产物");
        await store.SaveAsync(withinRetentionRun, "FundamentalAnalyst", "29 天前的产物");
        await store.SaveAsync(recentRun, "FundamentalAnalyst", "刚生成的产物");
        Directory.SetLastWriteTimeUtc(RunDirectory(expiredRun), DateTime.UtcNow.AddDays(-31));
        Directory.SetLastWriteTimeUtc(RunDirectory(withinRetentionRun), DateTime.UtcNow.AddDays(-29));

        var pruned = store.PruneExpired();

        Assert.AreEqual(1, pruned);
        Assert.IsNull(await store.GetAsync(expiredRun, "FundamentalAnalyst"), "超期 Run 应整个删除");
        Assert.AreEqual("29 天前的产物", await store.GetAsync(withinRetentionRun, "FundamentalAnalyst"));
        Assert.AreEqual("刚生成的产物", await store.GetAsync(recentRun, "FundamentalAnalyst"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void PruneExpired_BeforeAnyArtifactIsSaved_ReturnsZero()
    {
        var store = new FileAnalystArtifactStore(_root);

        Assert.AreEqual(0, store.PruneExpired());
    }

    private string RunDirectory(Guid runId) => Path.Combine(_root, runId.ToString("N"));
}
