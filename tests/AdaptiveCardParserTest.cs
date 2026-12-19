using AdaptiveCards;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Infrastructure.AdaptiveCards.Parsers;

namespace TestMarketAssistant;

[TestClass]
public sealed class AdaptiveCardParserTest
{
    private const string CryptoMetricsJson = """
        {
          "MarketCap": { "MarketCapScore": 8.0, "CirculatingAssessment": "流通率 92%，近期无大额解锁" },
          "Liquidity": { "LiquidityScore": 7.5, "VolumeDistributionNotes": "头部交易所占比约 70%" },
          "VolatilityRisk": { "RiskScore": 8.5, "MaxDrawdown": "近 90 天 -35%" },
          "MarketStructure": { "StructureScore": 6.0, "KeyObservations": "买盘略占优" }
        }
        """;

    private const string OnChainJson = """
        {
          "ContractSecurity": { "SecurityScore": 6.0, "RiskLevel": "warning", "KeyRisks": ["合约所有者权限未放弃", "卖出税率 5%"] },
          "HolderLiquidity": {
            "StructureScore": 4.5,
            "ConcentrationNote": "前十持有者合计 38%",
            "LiquidityRiskNote": "LP 仅 8% 已锁仓，62% 由未锁仓钱包持有"
          },
          "ProtocolValue": { "ProtocolScore": 7.0, "UsageAndRevenueNote": "TVL 4.2 亿美元", "ValuationNote": "市值/年化手续费约 21 倍" },
          "Ecosystem": { "EcosystemScore": 7.5, "ChainUsageNote": "DEX 成交量日环比 +12%", "StablecoinNote": "稳定币 7 日净流入" },
          "RedFlags": ["62% 的流动性由未锁仓钱包持有"]
        }
        """;

    /// <summary>A 股红涨绿跌：Adaptive Card 里 Attention 渲染为红（看多）、Good 渲染为绿（看空）。</summary>
    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(OperationRecommendation.Buy, AdaptiveTextColor.Attention)]
    [DataRow(OperationRecommendation.Sell, AdaptiveTextColor.Good)]
    [DataRow(OperationRecommendation.Hold, AdaptiveTextColor.Default)]
    public void TechnicalCard_ShouldColorOperationDirectionRedUpGreenDown(
        OperationRecommendation direction,
        AdaptiveTextColor expectedColor)
    {
        var model = new TechnicalAnalysisResult
        {
            Strategy = new TradingStrategyRecommendation { OperationDirection = direction }
        };

        var card = new TechnicalCardParser().Parse(model);

        var title = Flatten(card.Body).OfType<AdaptiveTextBlock>().Single(block => block.Text.StartsWith("建议:"));
        Assert.AreEqual(expectedColor, title.Color);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(InvestmentRating.StrongBuy, "强烈买入", AdaptiveTextColor.Attention)]
    [DataRow(InvestmentRating.Buy, "买入", AdaptiveTextColor.Attention)]
    [DataRow(InvestmentRating.Hold, "持有", AdaptiveTextColor.Warning)]
    [DataRow(InvestmentRating.Reduce, "减持", AdaptiveTextColor.Good)]
    [DataRow(InvestmentRating.Sell, "卖出", AdaptiveTextColor.Good)]
    [DataRow(InvestmentRating.StrongSell, "强烈卖出", AdaptiveTextColor.Good)]
    public void CoordinatorCard_ShouldColorEveryInvestmentRatingRedUpGreenDown(
        InvestmentRating rating,
        string ratingText,
        AdaptiveTextColor expectedColor)
    {
        var card = new CoordinatorCardParser().Parse(new CoordinatorResult { InvestmentRating = rating });

        var ratingBlock = Flatten(card.Body).OfType<AdaptiveTextBlock>().Single(block => block.Text == ratingText);
        Assert.AreEqual(expectedColor, ratingBlock.Color);
    }

    /// <summary>
    /// 提示词示例就把期限词写进补充说明（「中期 6-12 个月」），展示文本不能再叠一层前缀。
    /// 页面、Markdown 导出、聊天卡片共用 <see cref="CoordinatorResult.DescribeTimeHorizon"/>，三处文本一致。
    /// </summary>
    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(Duration.MediumTerm, "中期 6-12 个月", "中期 6-12 个月", DisplayName = "补充说明已含期限词")]
    [DataRow(Duration.MediumTerm, "6-12 个月", "中期 (6-12 个月)", DisplayName = "补充说明不含期限词")]
    [DataRow(Duration.LongTerm, "", "长期", DisplayName = "无补充说明")]
    [DataRow(Duration.ShortTerm, "  ", "短期", DisplayName = "补充说明为空白")]
    public void CoordinatorResult_TimeHorizon_ShouldNotRepeatHorizonLabel(
        Duration horizon,
        string description,
        string expected)
    {
        var result = new CoordinatorResult { TimeHorizon = horizon, TimeHorizonDescription = description };

        Assert.AreEqual(expected, result.DescribeTimeHorizon());

        var card = new CoordinatorCardParser().Parse(result);
        var horizonFact = card.Body.OfType<AdaptiveFactSet>().SelectMany(set => set.Facts).Single(fact => fact.Title == "投资周期");
        Assert.AreEqual(expected, horizonFact.Value);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CryptoMetricsCard_ShouldRenderFourMetricsAndRiskBoxWhenVolatilityIsHigh()
    {
        Assert.IsTrue(new CryptoMetricsCardParser().TryParse(CryptoMetricsJson, out var card));

        var elements = Flatten(card!.Body).ToList();
        var texts = elements.OfType<AdaptiveTextBlock>().Select(block => block.Text).ToList();
        string[] expectedTexts =
        [
            "市值规模", "8.0", "流通率 92%，近期无大额解锁",
            "流动性", "7.5", "头部交易所占比约 70%",
            "波动风险", "8.5", "最大回撤：近 90 天 -35%",
            "市场结构", "6.0", "买盘略占优"
        ];
        foreach (var expected in expectedTexts)
        {
            Assert.Contains(expected, texts);
        }

        Assert.Contains(
            element => element is AdaptiveContainer { Style: AdaptiveContainerStyle.Attention },
            elements);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CryptoMetricsCard_ShouldOmitRiskBoxWhenVolatilityIsNotHigh()
    {
        var json = CryptoMetricsJson.Replace("8.5", "7.0");

        Assert.IsTrue(new CryptoMetricsCardParser().TryParse(json, out var card));

        Assert.DoesNotContain(
            element => element is AdaptiveContainer { Style: AdaptiveContainerStyle.Attention },
            Flatten(card!.Body).ToList());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CryptoMetricsCard_ShouldOmitMetricsWithoutScoreAndNote()
    {
        const string json = """{ "MarketCap": {}, "Liquidity": {}, "VolatilityRisk": {}, "MarketStructure": {} }""";

        Assert.IsTrue(new CryptoMetricsCardParser().TryParse(json, out var card));

        // 只剩标题行
        Assert.HasCount(1, card!.Body);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CryptoMetricsCard_ShouldRejectJsonWithoutRequiredKeys()
    {
        Assert.IsFalse(new CryptoMetricsCardParser().TryParse("""{ "MarketCap": {} }""", out _));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void OnChainCard_ShouldRenderFourAssessmentsAndRedFlags()
    {
        Assert.IsTrue(new OnChainCardParser().TryParse(OnChainJson, out var card));

        var elements = Flatten(card!.Body).ToList();
        var texts = elements.OfType<AdaptiveTextBlock>().Select(block => block.Text).ToList();
        string[] expectedTexts =
        [
            "合约安全", "6.0", "风险等级：警告\n合约所有者权限未放弃；卖出税率 5%",
            "持仓与流动性", "4.5", "前十持有者合计 38%\nLP 仅 8% 已锁仓，62% 由未锁仓钱包持有",
            "协议基本面", "7.0", "TVL 4.2 亿美元\n市值/年化手续费约 21 倍",
            "公链与稳定币", "7.5", "DEX 成交量日环比 +12%\n稳定币 7 日净流入",
            "• 62% 的流动性由未锁仓钱包持有"
        ];
        foreach (var expected in expectedTexts)
        {
            Assert.Contains(expected, texts);
        }

        Assert.Contains(
            element => element is AdaptiveContainer { Style: AdaptiveContainerStyle.Attention },
            elements);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void OnChainCard_ShouldOmitRiskBoxAndUnusedAssessmentsWhenThereIsNothingToShow()
    {
        const string json = """
            {
              "ContractSecurity": {},
              "HolderLiquidity": {},
              "ProtocolValue": { "ProtocolScore": 8.0, "UsageAndRevenueNote": "TVL 持续增长" },
              "Ecosystem": {},
              "RedFlags": []
            }
            """;

        Assert.IsTrue(new OnChainCardParser().TryParse(json, out var card));

        var elements = Flatten(card!.Body).ToList();
        var texts = elements.OfType<AdaptiveTextBlock>().Select(block => block.Text).ToList();
        Assert.Contains("协议基本面", texts);
        Assert.DoesNotContain("合约安全", texts);
        Assert.DoesNotContain("持仓与流动性", texts);
        Assert.DoesNotContain("公链与稳定币", texts);
        Assert.DoesNotContain(
            element => element is AdaptiveContainer { Style: AdaptiveContainerStyle.Attention },
            elements);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("safe", "风险等级：安全")]
    [DataRow("DANGER", "风险等级：高危")]
    [DataRow("unknown-level", "风险等级：unknown-level")]
    public void OnChainCard_ShouldTranslateKnownRiskLevelsAndKeepUnknownOnesVerbatim(string riskLevel, string expectedNote)
    {
        var json = $$"""
            { "ContractSecurity": { "RiskLevel": "{{riskLevel}}" }, "HolderLiquidity": {}, "ProtocolValue": {}, "Ecosystem": {} }
            """;

        Assert.IsTrue(new OnChainCardParser().TryParse(json, out var card));

        var texts = Flatten(card!.Body).OfType<AdaptiveTextBlock>().Select(block => block.Text).ToList();
        Assert.Contains(expectedNote, texts);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void OnChainCard_ShouldRejectJsonWithoutRequiredKeys()
    {
        Assert.IsFalse(new OnChainCardParser().TryParse("""{ "ContractSecurity": {} }""", out _));
    }

    /// <summary>两个 Crypto 专属解析器的必需键互不包含，卡片分发不会串台。</summary>
    [TestMethod]
    [TestCategory("Unit")]
    public void OnChainAndCryptoMetricsParsers_ShouldNotClaimEachOthersPayload()
    {
        Assert.IsFalse(new OnChainCardParser().TryParse(CryptoMetricsJson, out _));
        Assert.IsFalse(new CryptoMetricsCardParser().TryParse(OnChainJson, out _));
    }

    internal static IEnumerable<AdaptiveElement> Flatten(IEnumerable<AdaptiveElement> elements)
    {
        foreach (var element in elements)
        {
            yield return element;

            IEnumerable<AdaptiveElement> children = element switch
            {
                AdaptiveContainer container => container.Items,
                AdaptiveColumnSet columnSet => columnSet.Columns,
                _ => []
            };
            foreach (var child in Flatten(children))
            {
                yield return child;
            }
        }
    }
}
