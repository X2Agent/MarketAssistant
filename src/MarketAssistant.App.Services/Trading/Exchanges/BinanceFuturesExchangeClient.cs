using MarketAssistant.Applications.Crypto;
using MarketAssistant.Trading.Abstractions;
using System.Globalization;

namespace MarketAssistant.Services.Trading.Exchanges;

/// <summary>
/// Binance 合约交易所适配器，继承自 BinanceExchangeClient 并覆写 GetPositionsAsync 和 SetLeverageAsync。
/// 单向模式下所有订单 positionSide 默认为 BOTH。
/// </summary>
public sealed class BinanceFuturesExchangeClient(
    BinanceFuturesAccountService accountService,
    string exchangeName) : BinanceExchangeClient(accountService, exchangeName, "BOTH"), IExchangeReadiness, IFundingIncomeSource
{
    private readonly BinanceFuturesAccountService _futuresAccountService = accountService;

    /// <summary>监控启动前确认账户是单向持仓模式（本应用的合约开平仓判定只支持单向）。</summary>
    public Task EnsureReadyAsync(CancellationToken ct) => _futuresAccountService.EnsureOneWayModeAsync(ct);

    /// <summary>该合约自 <paramref name="since"/> 起实际收付的资金费（USDT 本位，收取为正）。</summary>
    public async Task<IReadOnlyList<FundingPayment>> GetFundingIncomeAsync(
        string instrumentSymbol, DateTimeOffset since, CancellationToken ct)
    {
        var income = await _futuresAccountService.GetFundingIncomeAsync(instrumentSymbol, since, ct);
        return [.. income
            .Select(item => new FundingPayment(
                DateTimeOffset.FromUnixTimeMilliseconds(item.Time),
                decimal.Parse(item.Income, NumberStyles.Float, CultureInfo.InvariantCulture)))
            .OrderBy(payment => payment.SettledAt)];
    }

    /// <inheritdoc />
    public override async Task<List<ExchangePosition>> GetPositionsAsync(
        string? instrumentSymbol = null, CancellationToken ct = default)
    {
        var positions = await _futuresAccountService.GetPositionInfoAsync(instrumentSymbol, ct);
        if (positions.Any(p => p.PositionSide is "LONG" or "SHORT"))
            throw new FriendlyException("合约交易仅支持单向持仓模式，当前账户使用双向持仓");

        return [.. positions
            .Where(p => decimal.TryParse(p.PositionAmt, NumberStyles.Number, CultureInfo.InvariantCulture, out var amt) && amt != 0)
            .Select(p => new ExchangePosition
            {
                Symbol = p.Symbol,
                PositionSide = p.PositionSide,
                PositionAmt = decimal.TryParse(p.PositionAmt, NumberStyles.Number, CultureInfo.InvariantCulture, out var amt) ? amt : 0,
                EntryPrice = decimal.TryParse(p.EntryPrice, NumberStyles.Number, CultureInfo.InvariantCulture, out var ep) ? ep : 0,
                MarkPrice = decimal.TryParse(p.MarkPrice, NumberStyles.Number, CultureInfo.InvariantCulture, out var mp) ? mp : 0,
                UnRealizedProfit = decimal.TryParse(p.UnRealizedProfit, NumberStyles.Number, CultureInfo.InvariantCulture, out var up) ? up : 0,
                Leverage = decimal.TryParse(p.Leverage, NumberStyles.Number, CultureInfo.InvariantCulture, out var lev) ? lev : 0,
                MarginType = p.MarginType == "isolated" ? "isolated" : "cross",
                MaxQty = decimal.TryParse(p.PositionAmt, NumberStyles.Number, CultureInfo.InvariantCulture, out var pa) ? Math.Abs(pa) : 0,
                // 强平价：全仓低风险或双向持仓下交易所可能不返回，缺失按 0 处理（调用方据此跳过距离计算）
                LiquidationPrice = decimal.TryParse(p.LiquidationPrice, NumberStyles.Number, CultureInfo.InvariantCulture, out var lp) ? lp : 0
            })];
    }

    /// <summary>
    /// 设置合约杠杆倍数。合约交易前必须设置杠杆，否则使用默认值（通常 20x），有强平风险。
    /// </summary>
    public override async Task SetLeverageAsync(string instrumentSymbol, int leverage, CancellationToken ct = default)
    {
        if (leverage < 1 || leverage > 125)
            throw new ArgumentOutOfRangeException(nameof(leverage), "合约杠杆倍数必须在 1-125 之间");

        await _futuresAccountService.SetLeverageAsync(instrumentSymbol, leverage, ct);
    }
}
