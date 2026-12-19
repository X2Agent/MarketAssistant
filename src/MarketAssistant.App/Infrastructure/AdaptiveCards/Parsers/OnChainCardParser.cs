using AdaptiveCards;
using MarketAssistant.Agents.MarketAnalysis.Models;

namespace MarketAssistant.Infrastructure.AdaptiveCards.Parsers;

public class OnChainCardParser : BaseAdaptiveCardParser<OnChainAnalysisResult>
{
    protected override string[] RequiredKeys => ["ContractSecurity", "HolderLiquidity", "ProtocolValue", "Ecosystem"];

    public override AdaptiveCard Parse(OnChainAnalysisResult model)
    {
        var card = new AdaptiveCard("1.5")
        {
            FallbackText = "链上分析：合约安全、持仓与流动性、协议基本面、公链生态与稳定币评估，请查看完整报告。",
            Speak = "链上分析已生成。"
        };
        AddHeader(card.Body, "链上分析", AdaptiveTextColor.Accent, "avares://MarketAssistant/Assets/Images/icon_shield.svg");

        // 四项评估两两并排：评分看板 + 说明文字
        (string Label, float? Score, string? Note)[] metrics =
        [
            ("合约安全", model.ContractSecurity.SecurityScore, DescribeContractSecurity(model.ContractSecurity)),
            ("持仓与流动性", model.HolderLiquidity.StructureScore,
                JoinNotes(model.HolderLiquidity.ConcentrationNote, model.HolderLiquidity.LiquidityRiskNote)),
            ("协议基本面", model.ProtocolValue.ProtocolScore,
                JoinNotes(model.ProtocolValue.UsageAndRevenueNote, model.ProtocolValue.ValuationNote)),
            ("公链与稳定币", model.Ecosystem.EcosystemScore,
                JoinNotes(model.Ecosystem.ChainUsageNote, model.Ecosystem.StablecoinNote))
        ];
        foreach (var pair in metrics.Chunk(2))
        {
            var row = new AdaptiveColumnSet();
            foreach (var metric in pair)
            {
                AddMetricColumn(row, metric);
            }

            if (row.Columns.Count > 0)
            {
                card.Body.Add(row);
            }
        }

        var redFlags = model.RedFlags.Where(flag => !string.IsNullOrWhiteSpace(flag)).ToList();
        if (redFlags.Count > 0)
        {
            AddRiskBox(card.Body, "链上风险提示", null, redFlags);
        }

        return card;
    }

    private static string? DescribeContractSecurity(OnChainContractSecurity security)
    {
        var level = security.RiskLevel?.Trim().ToLowerInvariant() switch
        {
            "safe" => "安全",
            "warning" => "警告",
            "danger" => "高危",
            _ => security.RiskLevel
        };
        var levelNote = string.IsNullOrWhiteSpace(level) ? null : $"风险等级：{level}";
        var risksNote = security.KeyRisks.Count == 0
            ? null
            : string.Join("；", security.KeyRisks.Where(risk => !string.IsNullOrWhiteSpace(risk)));
        return JoinNotes(levelNote, risksNote);
    }

    private static string? JoinNotes(params string?[] notes)
    {
        var present = notes.Where(note => !string.IsNullOrWhiteSpace(note)).ToList();
        return present.Count == 0 ? null : string.Join("\n", present);
    }

    /// <summary>模型约定无数据时评分与说明都为 null，该项整列省略。</summary>
    private void AddMetricColumn(AdaptiveColumnSet row, (string Label, float? Score, string? Note) metric)
    {
        if (metric.Score is null && string.IsNullOrWhiteSpace(metric.Note))
        {
            return;
        }

        var column = new AdaptiveColumn { Width = "50%" };
        if (metric.Score is { } score)
        {
            AddScoreHeader(column.Items, metric.Label, score.ToString("F1"));
        }
        else
        {
            AddSectionHeader(column.Items, metric.Label);
        }

        if (!string.IsNullOrWhiteSpace(metric.Note))
        {
            column.Items.Add(new AdaptiveTextBlock { Text = metric.Note, Wrap = true, Size = AdaptiveTextSize.Small });
        }

        row.Columns.Add(column);
    }
}
