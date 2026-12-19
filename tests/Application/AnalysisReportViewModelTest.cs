using MarketAssistant.Agents.Analysts;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.ViewModels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class AnalysisReportViewModelTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void UpdateWithReport_ThenShowLegacyReport_ShouldNotReuseRunEvidence()
    {
        var viewModel = new AnalysisReportViewModel(NullLogger<AnalysisReportViewModel>.Instance);
        viewModel.UpdateWithReport(new MarketAnalysisReport
        {
            RunEvidence = new(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc),
                TimeSpan.FromSeconds(12), [new("协调分析师", "provider", "model-v2")],
                [new("Quote", "Binance", new DateTime(2026, 1, 1, 12, 0, 1, DateTimeKind.Utc), 1, 2)])
        });

        CollectionAssert.AreEqual(new[] { "协调分析师：provider / model-v2" }, viewModel.RunModelLines.ToArray());
        Assert.Contains("耗时", viewModel.RunEvidenceText);
        Assert.Contains("Binance", Assert.ContainsSingle(viewModel.RunToolLines));
        Assert.Contains("完成 1 / 失败 2", viewModel.RunToolLines[0]);

        viewModel.UpdateWithReport(new MarketAnalysisReport());

        Assert.IsEmpty(viewModel.RunModelLines);
        Assert.DoesNotContain("Binance", Assert.ContainsSingle(viewModel.RunToolLines));
        Assert.Contains("无法完整复现", viewModel.RunEvidenceText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void UpdateWithReport_WithFailureMarker_ShouldShowDeterministicFailureSeparatelyFromAiLimitations()
    {
        var viewModel = new AnalysisReportViewModel(NullLogger<AnalysisReportViewModel>.Instance);
        var report = new MarketAnalysisReport
        {
            AnalystMessages =
            [
                new ChatMessage(ChatRole.Assistant,
                    AnalystFailureMessages.BuildFailureText(AnalystNames.Technical, "行情请求超时"))
                {
                    AuthorName = AnalystNames.Technical
                }
            ],
            CoordinatorResult = new CoordinatorResult
            {
                QualityMetrics = new AnalysisQualityMetrics
                {
                    MissingDataDimensions = ["技术面"],
                    LimitationsNote = "AI 自评：新闻资料不足"
                }
            }
        };

        viewModel.UpdateWithReport(report);

        Assert.IsTrue(viewModel.HasAnalystRunRecords);
        Assert.HasCount(1, viewModel.FailedAnalystNotes);
        Assert.Contains("技术分析师", viewModel.FailedAnalystNotes[0]);
        Assert.Contains("行情请求超时", viewModel.FailedAnalystNotes[0]);
        Assert.HasCount(1, viewModel.MissingDataDimensions);
        Assert.IsFalse(viewModel.HasQualityMetrics);
        Assert.IsTrue(viewModel.HasQualityAssessment);
        Assert.AreEqual("AI 自评：新闻资料不足", viewModel.LimitationsNote);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void UpdateWithReport_WithoutAnalystMessages_ShouldMarkRunStateUnknown()
    {
        var viewModel = new AnalysisReportViewModel(NullLogger<AnalysisReportViewModel>.Instance);

        viewModel.UpdateWithReport(new MarketAnalysisReport());

        Assert.IsFalse(viewModel.HasAnalystRunRecords);
        Assert.IsFalse(viewModel.HasFailedAnalysts);
        Assert.Contains("无法确认", viewModel.AnalystRunStatusText);
    }
}
