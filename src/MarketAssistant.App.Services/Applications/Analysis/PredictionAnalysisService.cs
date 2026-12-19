using System.Text.Json;
using System.Text.Json.Serialization;
using MarketAssistant.Agents;
using MarketAssistant.Agents.MarketAnalysis;
using MarketAssistant.Agents.MarketAnalysis.Models;
using MarketAssistant.Agents.TokenManagement;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Infrastructure.Providers;
using MarketAssistant.Services.Agents.Analysts;
using MarketAssistant.Services.Settings;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Analysis;

/// <summary>
/// 预测市场单次 AI 决策分析的输入：由页面从已加载的事件、市场与 outcome 组装。
/// 只携带标识与已展示的摘要，模型仍需通过只读工具实时取数。
/// </summary>
public sealed record PredictionAnalysisRequest
{
    public required string EventId { get; init; }
    public required string EventSlug { get; init; }
    public required string EventTitle { get; init; }
    public string? EventDescription { get; init; }
    public string? ResolutionSource { get; init; }
    public DateTimeOffset? EndDate { get; init; }
    public required string MarketId { get; init; }
    public required string MarketQuestion { get; init; }
    public string? MarketDescription { get; init; }
    public required int OutcomeIndex { get; init; }
    public required string OutcomeName { get; init; }
    public required string OutcomeId { get; init; }
    public decimal? OutcomePrice { get; init; }
    public decimal? BestBid { get; init; }
    public decimal? BestAsk { get; init; }
    public decimal? Spread { get; init; }
    public decimal? Liquidity { get; init; }
}

/// <summary>
/// 预测市场事件级扫描的输入：事件标识与全部候选市场摘要。
/// 只携带标识与已展示的摘要，模型仍需通过只读工具实时取数。
/// </summary>
public sealed record PredictionEventScanRequest
{
    public required string EventId { get; init; }
    public required string EventSlug { get; init; }
    public required string EventTitle { get; init; }
    public string? EventDescription { get; init; }
    public string? ResolutionSource { get; init; }
    public DateTimeOffset? EndDate { get; init; }
    public required IReadOnlyList<PredictionScanMarketInput> Markets { get; init; }
}

/// <summary>事件级扫描中的单个候选市场摘要。</summary>
public sealed record PredictionScanMarketInput
{
    public required string MarketId { get; init; }
    public required string MarketQuestion { get; init; }
    public required int OutcomeIndex { get; init; }
    public required string OutcomeName { get; init; }
    public required string OutcomeId { get; init; }
    public decimal? OutcomePrice { get; init; }
    public decimal? BestBid { get; init; }
    public decimal? BestAsk { get; init; }
    public decimal? Spread { get; init; }
    public decimal? Liquidity { get; init; }
}

/// <summary>
/// 一次预测市场 AI 运行及其结构化结果，附带实际使用的服务商与模型，供决策记录区分不同模型的表现。
/// </summary>
public sealed record PredictionAnalysisRun<T>(T Result, string ProviderId, string ModelId);

/// <summary>
/// 预测市场专用 AI 分析编排：通过现有分析师工厂创建 <see cref="PredictionAnalystAgent"/>，
/// 以只读工具取数并返回结构化决策结果。服务本身不落库；页面拿到结果后交给
/// <see cref="PredictionRecordService"/> 记录，供结算后核对。
/// </summary>
public sealed class PredictionAnalysisService(
    IAnalystAgentFactory analystAgentFactory,
    IChatClientFactory chatClientFactory,
    ITokenUsageRecorder tokenUsageRecorder,
    IUserSettingService userSettingService,
    ILogger<PredictionAnalysisService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<PredictionAnalysisRun<PredictionAnalysisResult>> AnalyzeAsync(
        PredictionAnalysisRequest request,
        CancellationToken cancellationToken = default)
    {
        var snapshot = new MarketSnapshotContextProvider();
        snapshot.SetData("事件", $"{request.EventTitle}（slug: {request.EventSlug}, id: {request.EventId}）");
        snapshot.SetData("截止时间", request.EndDate?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "未知");
        snapshot.SetData("市场问题", request.MarketQuestion);
        snapshot.SetData("市场条件 ID（conditionId）", request.MarketId);
        snapshot.SetData("目标 outcome", $"{request.OutcomeName}（index: {request.OutcomeIndex}, tokenId: {request.OutcomeId}）");
        snapshot.SetData("当前概率", FormatProbability(request.OutcomePrice));
        snapshot.SetData("盘口", $"best bid {FormatProbability(request.BestBid)} / best ask {FormatProbability(request.BestAsk)} / spread {FormatProbability(request.Spread)} / 流动性 {FormatUsd(request.Liquidity)}");
        SetEventRules(snapshot, request.EventDescription, request.ResolutionSource);

        snapshot.SetSection("工具使用要求", """
            先调用预测数据工具核对事件详情、盘口与概率历史，再输出结论：
            - GetEventDetails：使用事件 slug 或 id 获取完整市场与规则；
            - GetOrderBook / GetProbabilityHistory：使用 conditionId、tokenId 与 outcome index；
            - GetResolutionState：使用 conditionId 判断是否已有结算信息；
            - 需要外部证据时再使用搜索工具。
            概率一律使用 0–1 的小数；缺失字段表示来源未提供，不得编造。
            """);

        var prompt = $"""
            请对以下预测市场 outcome 做研究性决策分析：
            - 事件：{request.EventSlug}（id: {request.EventId}）
            - 市场 conditionId：{request.MarketId}
            - outcome：{request.OutcomeName}（index: {request.OutcomeIndex}, tokenId: {request.OutcomeId}）
            请先调用预测数据工具获取事件规则、盘口与概率历史，再比较市场隐含概率与合理概率并给出结构化结论。
            """;

        var run = await RunAsync<PredictionAnalysisResult>(
            typeof(PredictionAnalystAgent), snapshot, prompt, "预测市场 AI 分析", cancellationToken);

        logger.LogInformation(
            "预测市场 AI 分析完成: {Slug}/{MarketId}/{OutcomeName}, 结论: {Verdict}, 置信度: {Confidence}%",
            request.EventSlug, request.MarketId, request.OutcomeName, run.Result.Verdict, run.Result.ConfidencePercentage);
        return run;
    }

    /// <summary>
    /// 事件级批量扫描：一次运行评估同一事件下的全部候选市场，返回逐市场边际与事件级结论。
    /// </summary>
    public async Task<PredictionAnalysisRun<PredictionEventScanResult>> ScanEventAsync(
        PredictionEventScanRequest request,
        CancellationToken cancellationToken = default)
    {
        var snapshot = new MarketSnapshotContextProvider();
        snapshot.SetData("事件", $"{request.EventTitle}（slug: {request.EventSlug}, id: {request.EventId}）");
        snapshot.SetData("截止时间", request.EndDate?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "未知");
        snapshot.SetData("候选市场数量", request.Markets.Count.ToString());
        SetEventRules(snapshot, request.EventDescription, request.ResolutionSource);

        var marketLines = request.Markets.Select(market =>
            $"- conditionId: {market.MarketId} | 问题: {market.MarketQuestion} | 目标 outcome: {market.OutcomeName}"
            + $"（index: {market.OutcomeIndex}, tokenId: {market.OutcomeId}）| 当前概率 {FormatProbability(market.OutcomePrice)}"
            + $" | best bid {FormatProbability(market.BestBid)} / best ask {FormatProbability(market.BestAsk)}"
            + $" / 价差 {FormatProbability(market.Spread)} / 流动性 {FormatUsd(market.Liquidity)}");
        snapshot.SetSection("候选市场清单", string.Join("\n", marketLines));

        snapshot.SetSection("工具使用要求", """
            先调用预测数据工具核对事件详情与每个市场的盘口，再输出结论：
            - GetEventDetails：使用事件 slug 或 id 获取完整市场与规则；
            - GetOrderBook / GetProbabilityHistory：使用 conditionId、tokenId 与 outcome index；
            - GetResolutionState：使用 conditionId 判断是否已有结算信息；
            - 需要外部证据时再使用搜索工具。
            Markets 列表必须与上方候选市场清单一一对应，MarketId 与 Question 原样回填。
            概率一律使用 0–1 的小数；缺失字段表示来源未提供，不得编造。
            """);

        var prompt = $"""
            请对以下预测市场事件做批量定价扫描：
            - 事件：{request.EventSlug}（id: {request.EventId}）
            - 候选市场：{request.Markets.Count} 个，conditionId 见上下文清单
            请先调用预测数据工具获取事件规则与每个市场的盘口，再逐市场比较隐含概率与合理概率，
            最后给出覆盖全部候选市场的结构化结论与事件级自洽性判断。
            """;

        var run = await RunAsync<PredictionEventScanResult>(
            typeof(PredictionScanAnalystAgent), snapshot, prompt, "预测市场事件扫描", cancellationToken);

        logger.LogInformation(
            "预测市场事件扫描完成: {Slug}, 市场数: {Count}, 结论: {Subject}",
            request.EventSlug, run.Result.Markets.Count, run.Result.Subject);
        return run;
    }

    /// <summary>两个入口共用的执行尾部：解析角色运行时、创建分析师、运行并解析校验结构化结果。</summary>
    private async Task<PredictionAnalysisRun<T>> RunAsync<T>(
        Type analystType,
        MarketSnapshotContextProvider snapshot,
        string prompt,
        string operationName,
        CancellationToken cancellationToken)
        where T : class
    {
        using var tokenUsageScope = tokenUsageRecorder.BeginScope(Guid.NewGuid());
        var runtime = AnalystModelAssignment.ResolveRuntime(
            userSettingService.CurrentSetting, chatClientFactory, logger, analystType, chatClientFactory.CreateRuntime());

        var agent = analystAgentFactory.CreateAnalyst(analystType, runtime, additionalProviders: [snapshot]);
        var response = await agent.RunAsync(
            [new ChatMessage(ChatRole.User, prompt)],
            session: null,
            options: null,
            cancellationToken);

        var rawText = response.Messages
            .LastOrDefault(message => message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(message.Text))?.Text
            ?? throw new InvalidOperationException($"{operationName}未返回结论正文");

        var result = LlmJsonExtractor.Deserialize<T>(rawText, JsonOptions)
            ?? throw new InvalidOperationException($"{operationName}返回为空");

        var errors = StructuredOutputValidator.Validate(result);
        if (errors.Count > 0)
            throw new InvalidOperationException($"{operationName}结果不符合约束: {string.Join("; ", errors)}");

        return new PredictionAnalysisRun<T>(result, runtime.ProviderId, runtime.ModelId);
    }

    /// <summary>事件规则与结算来源是外部内容，经围栏注入；两者都为空时不设置该小节。</summary>
    private static void SetEventRules(MarketSnapshotContextProvider snapshot, string? eventDescription, string? resolutionSource)
    {
        var parts = new[] { eventDescription, resolutionSource is { Length: > 0 } source ? $"结算来源：{source}" : null }
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .ToList();
        if (parts.Count > 0)
            snapshot.SetSection("事件规则与结算来源", ExternalDataFence.Wrap(string.Join("\n\n", parts), "预测市场事件规则"));
    }

    private static string FormatProbability(decimal? value)
        => value.HasValue ? (value.Value * 100).ToString("0.##") + "%" : "未提供";

    private static string FormatUsd(decimal? value)
        => value.HasValue ? "$" + value.Value.ToString("N2") : "未提供";
}
