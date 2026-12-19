using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace MarketAssistant.Agents.MarketAnalysis.Models;

[Description("链上分析师的结构化分析结果，包含代币合约安全、持仓与流动性结构、DeFi 协议基本面、公链生态与稳定币评估，以及需要协调分析师重点提示的硬性风险")]
public sealed class OnChainAnalysisResult
{
    [Description("代币合约安全评估（DEX 长尾币、迷因币适用；BTC、ETH 等主流币无需审计合约，各字段置空）")]
    public OnChainContractSecurity ContractSecurity { get; set; } = new();

    [Description("持仓集中度与流动性撤池风险评估")]
    public OnChainHolderLiquidity HolderLiquidity { get; set; } = new();

    [Description("DeFi 协议基本面评估（TVL、手续费与协议收入、估值倍数）；非 DeFi 协议的代币各字段置空")]
    public OnChainProtocolAssessment ProtocolValue { get; set; } = new();

    [Description("公链生态与稳定币评估（链上使用量、手续费趋势、稳定币流通与锚定）")]
    public OnChainEcosystemAssessment Ecosystem { get; set; } = new();

    [Description("硬性红旗：蜜罐、可随意增发或拉黑、流动性可被撤池、稳定币脱锚等需要在最终报告风险提示中突出的事项，没有则为空列表")]
    public List<string> RedFlags { get; set; } = [];
}

[Description("代币合约安全评估")]
public sealed class OnChainContractSecurity
{
    [Range(1, 10)]
    [Description("合约安全评分，10 分表示未发现已知合约风险；主流币不适用或无数据时设为null")]
    public float? SecurityScore { get; set; }

    [Description("审计工具给出的综合风险等级：safe、warning 或 danger；未执行审计时设为null")]
    public string? RiskLevel { get; set; }

    [Description("关键合约风险项（蜜罐、可增发、可拉黑、买卖税率等），最多 5 条，没有则为空列表")]
    public List<string> KeyRisks { get; set; } = [];
}

[Description("持仓集中度与流动性结构评估")]
public sealed class OnChainHolderLiquidity
{
    [Range(1, 10)]
    [Description("持仓分散度与流动性稳固程度的综合评分，10 分表示最稳固；无数据时设为null")]
    public float? StructureScore { get; set; }

    [Description("持仓集中度解读：前十持有者占比（区分合约与钱包）、创建者与所有者持仓，无数据时设为null")]
    public string? ConcentrationNote { get; set; }

    [Description("流动性撤池风险解读：LP 锁仓与钱包持有占比、池子规模与成交深度；DEX 链上代币另含多窗口涨跌与买卖笔数反映的买卖压力，无数据时设为null")]
    public string? LiquidityRiskNote { get; set; }
}

[Description("DeFi 协议基本面评估")]
public sealed class OnChainProtocolAssessment
{
    [Range(1, 10)]
    [Description("协议基本面综合评分（TVL 趋势、手续费与收入、估值），无数据时设为null")]
    public float? ProtocolScore { get; set; }

    [Description("使用量与收入解读：TVL 及涨跌、手续费、协议收入的水平与趋势，无数据时设为null")]
    public string? UsageAndRevenueNote { get; set; }

    [Description("估值解读：市值/TVL、市值/年化手续费；数据源没有市值时说明无法计算，无数据时设为null")]
    public string? ValuationNote { get; set; }
}

[Description("公链生态与稳定币评估")]
public sealed class OnChainEcosystemAssessment
{
    [Range(1, 10)]
    [Description("公链生态活跃度综合评分（DEX 成交量、手续费、TVL 趋势），无数据时设为null")]
    public float? EcosystemScore { get; set; }

    [Description("公链使用量解读：TVL、DEX 成交量与链上手续费的水平与趋势，无数据时设为null")]
    public string? ChainUsageNote { get; set; }

    [Description("稳定币解读：相关稳定币的流通量变化与锚定偏离，无数据时设为null")]
    public string? StablecoinNote { get; set; }
}
