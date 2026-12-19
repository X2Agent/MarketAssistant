using System.Collections.Concurrent;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Market;

namespace TestMarketAssistant.Application;

/// <summary>
/// 可预设已结算费率、可按场所注入故障或挂起的资金费来源。
/// 记录每次取数的场所、合约与窗口，供断言「评估只取一次」与「窗口口径」；返回时不按窗口截取，窗口过滤是被测代码的责任。
/// 评估是并行的，所以记录用线程安全的队列；预设（<see cref="Add"/>、<see cref="FailingVenues"/>）必须在取数开始之前完成。
/// </summary>
internal sealed class FakeSettledFundingSource : ISettledFundingSource
{
    private readonly Dictionary<(string Venue, string Contract), List<SettledFunding>> _series = [];

    private readonly ConcurrentQueue<(string Venue, string Contract, DateTimeOffset Start, DateTimeOffset End)> _requests = new();

    private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new();

    /// <summary>按到达顺序的取数记录；并行评估时不同记录之间的先后不确定，同一条记录里收取侧总在支付侧之前。</summary>
    public IReadOnlyList<(string Venue, string Contract, DateTimeOffset Start, DateTimeOffset End)> Requests => [.. _requests];

    /// <summary>该场所的任何取数都失败，模拟接口故障（与「窗口内没有结算」是两回事）。</summary>
    public HashSet<string> FailingVenues { get; } = [];

    public void Add(string venue, string contract, params SettledFunding[] settled) => _series[(venue, contract)] = [.. settled];

    /// <summary>让该场所的取数记下请求后一直挂起，直到对返回值调用 SetResult；用来观察哪些请求同时在途。</summary>
    public TaskCompletionSource Hold(string venue) =>
        _gates[venue] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<IReadOnlyList<SettledFunding>> GetSettledFundingAsync(
        string venue, string contract, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken = default)
    {
        _requests.Enqueue((venue, contract, start, end));
        if (FailingVenues.Contains(venue))
            throw new HttpRequestException($"{venue} 暂不可用");

        if (_gates.TryGetValue(venue, out var gate))
            await gate.Task;

        return _series.TryGetValue((venue, contract), out var series) ? [.. series] : [];
    }
}

/// <summary>雷达相关测试共用的机会构造：腿与结构的形态和扫描器真实产出的一致。</summary>
internal static class RadarTestData
{
    /// <summary>跨所费率差，默认空 Hyperliquid（收取）/ 多 Binance（支付）。</summary>
    public static ArbitrageOpportunity FundingSpread(
        string symbol, decimal grossAnnualizedPercent, OpportunityLeg? incomeLeg = null, OpportunityLeg? payLeg = null)
    {
        var income = incomeLeg ?? new OpportunityLeg("Hyperliquid", symbol);
        var pay = payLeg ?? new OpportunityLeg("Binance", symbol + "USDT");
        return new ArbitrageOpportunity
        {
            Kind = ArbitrageKind.FundingSpread,
            Symbol = symbol,
            Structure = $"空 {income.Venue} / 多 {pay.Venue}",
            Summary = $"{symbol} 两个场所的年化资金费相差 {grossAnnualizedPercent:0.#}%",
            Analysis = ArbitrageCostModel.AnalyzeFundingCarry(new FundingCarryInput(
                ArbitrageKind.FundingSpread, grossAnnualizedPercent, 5.5m, 5.5m, 10_000m, 2m, null, null, null, null)),
            Sources = [pay.Venue, income.Venue],
            IncomeLeg = income,
            PayLeg = pay
        };
    }

    /// <summary>现货 + 永续：多头腿是现货，只有收取侧一条永续腿。</summary>
    public static ArbitrageOpportunity SpotPerpCarry(string symbol, decimal grossAnnualizedPercent, OpportunityLeg incomeLeg) =>
        new()
        {
            Kind = ArbitrageKind.SpotPerpCarry,
            Symbol = symbol,
            Structure = $"现货 + 空 {incomeLeg.Venue}",
            Summary = $"{symbol} 现货加永续空头，年化资金费 {grossAnnualizedPercent:0.#}%",
            Analysis = ArbitrageCostModel.AnalyzeFundingCarry(new FundingCarryInput(
                ArbitrageKind.SpotPerpCarry, grossAnnualizedPercent, 5.5m, 5.5m, 10_000m, 2m, null, null, null, null)),
            Sources = [incomeLeg.Venue, "Binance 现货"],
            IncomeLeg = incomeLeg
        };

    public static ArbitrageOpportunity CexDex(string symbol, decimal dexPrice, decimal poolLiquidityUsd) =>
        new()
        {
            Kind = ArbitrageKind.CexDexSpread,
            Symbol = symbol,
            Structure = "买 Binance / 卖 ethereum DEX",
            Summary = $"Binance 现货 $100 vs ethereum 主池 ${dexPrice}",
            Analysis = ArbitrageCostModel.AnalyzeCexDex(new CexDexInput(100m, dexPrice, "ethereum", 10m, 0m, 0m, poolLiquidityUsd, 10_000m)),
            Sources = ["Binance 现货", "DexScreener", "GoPlus"]
        };
}
