using MarketAssistant.Agents.Tools.Crypto;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 链上代币（DEX，键 <c>chain:address</c>）不是币安交易对：交易侧入口必须 fail-closed——
/// 策略保存与 Agent 订单查询在触达交易所 / 存储之前就拒绝。下单入口的拒绝见 <see cref="TradeExecutorResilienceTest"/>。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed class ChainTokenTradingRejectionTest
{
    private const string ChainTokenKey = "ethereum:0x6982508145454ce325ddbe47a25d4ec3d2311933";

    [TestMethod]
    public async Task SaveStrategy_ChainTokenSymbol_IsRejectedBeforeReachingStorage()
    {
        // 存储依赖为 null：若拒绝被移除，会先在存储处抛 NullReferenceException 而不是 FriendlyException
        var service = new TradingStrategyService(null!);

        await Assert.ThrowsExactlyAsync<FriendlyException>(() =>
            service.SaveStrategyAsync(new TradingStrategy { Symbol = ChainTokenKey }));
    }

    [TestMethod]
    public async Task AgentOrderStatusTool_ChainTokenSymbol_IsRejectedBeforeCallingExchange()
    {
        var exchange = new Mock<IExchangeClient>();
        var tools = new CryptoTradingExecutionTools(null!, exchange.Object, NullLogger<CryptoTradingExecutionTools>.Instance);

        await Assert.ThrowsExactlyAsync<FriendlyException>(() => tools.GetOrderStatusAsync(ChainTokenKey, 1));

        exchange.Verify(client => client.GetOrderAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
