using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using Microsoft.Extensions.Logging.Abstractions;

namespace TestMarketAssistant.Analysis;

[TestClass]
public sealed class AnalysisToolEvidenceScopeTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public async Task ExecuteAsync_RecordsCompletionAndFailureWithoutCountingCancellation()
    {
        using var scope = new AnalysisToolEvidenceScope();
        var logger = NullLogger.Instance;
        var before = DateTime.UtcNow;

        var result = await ToolExecutor.ExecuteAsync("Quote", "BTC", logger, _ => Task.FromResult(12),
            evidenceSource: "Binance", toolName: "GetQuote");
        await Assert.ThrowsExactlyAsync<FriendlyException>(() => ToolExecutor.ExecuteAsync("Quote", "BTC", logger,
            _ => Task.FromException<int>(new InvalidOperationException("offline")),
            evidenceSource: "Binance", toolName: "GetQuote"));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => ToolExecutor.ExecuteAsync("Quote", "BTC", logger,
            _ => Task.FromException<int>(new OperationCanceledException()), evidenceSource: "Binance", toolName: "GetQuote"));

        var record = Assert.ContainsSingle(scope.Snapshot());
        Assert.AreEqual(12, result);
        Assert.AreEqual("GetQuote", record.Tool);
        Assert.AreEqual("Binance", record.Source);
        Assert.AreEqual(1, record.CompletedCount);
        Assert.AreEqual(1, record.FailedCount);
        Assert.IsInRange(before, DateTime.UtcNow, record.LastCompletedAtUtc);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task ParallelRuns_DoNotShareToolRecords()
    {
        static async Task<string?> RunAsync(string source)
        {
            using var scope = new AnalysisToolEvidenceScope();
            await Task.Yield();
            AnalysisToolEvidenceScope.Record("GetQuote", source, succeeded: true);
            return Assert.ContainsSingle(scope.Snapshot()).Source;
        }

        var sources = await Task.WhenAll(RunAsync("Binance"), RunAsync("DexScreener"));

        CollectionAssert.AreEqual(new[] { "Binance", "DexScreener" }, sources);
    }
}
