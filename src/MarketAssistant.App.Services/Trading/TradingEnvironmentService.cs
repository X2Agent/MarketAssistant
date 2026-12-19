using MarketAssistant.Services.Settings;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 维护用户的「默认交易环境」（场所 × 模式）：页面筛选与新建策略的默认值，以及聊天侧工具省略环境时的取值。
/// 每个环境的运行时（见 <see cref="TradingRuntimes"/>）在构造时就绑定了固定环境，
/// 任何资金安全判断都不得读取这里的默认环境——它只表达"用户当前关注哪一个"，不决定订单发往哪里。
/// </summary>
public sealed class TradingEnvironmentService(
    IUserSettingService userSettingService,
    ILogger<TradingEnvironmentService> logger)
{
    // TradingEnvironment 是 8 字节对齐的 readonly record struct，字段读写本身原子，不需要锁。
    private TradingEnvironment _defaultEnvironment = new(
        userSettingService.CurrentSetting.CryptoTradingVenue,
        userSettingService.CurrentSetting.CryptoTradingMode);

    /// <summary>默认环境变化。订阅方需自行切回 UI 线程。</summary>
    public event Action<TradingEnvironment>? DefaultEnvironmentChanged;

    /// <summary>默认交易环境。取一次快照，后续判断都基于同一个值。</summary>
    public TradingEnvironment DefaultEnvironment => _defaultEnvironment;

    /// <summary>
    /// 设置默认环境并持久化，重启后保持一致。不影响任何运行时：各环境的监控与在途订单照常运行。
    /// </summary>
    /// <exception cref="FriendlyException">目标场所不支持该模式。</exception>
    public void ApplyDefaultEnvironment(TradingEnvironment environment)
    {
        if (!TradingEnvironmentKeys.IsSupported(environment))
        {
            throw new FriendlyException(
                $"{environment.Venue} 不支持 {environment.Mode} 环境，请先在设置中切换到受支持的组合");
        }

        if (_defaultEnvironment == environment)
            return;

        _defaultEnvironment = environment;

        userSettingService.UpdateSetting(setting =>
        {
            setting.CryptoTradingVenue = environment.Venue;
            setting.CryptoTradingMode = environment.Mode;
        });

        logger.LogInformation("默认交易环境已设为 {Environment} 并已持久化", environment);
        DefaultEnvironmentChanged?.Invoke(environment);
    }

    /// <summary>某场所支持的全部交易模式（按枚举声明顺序）。</summary>
    public static IReadOnlyList<TradingMode> SupportedModesOf(TradingVenue venue) =>
        [.. Enum.GetValues<TradingMode>().Where(mode => TradingEnvironmentKeys.IsSupported(venue, mode))];

    /// <summary>环境显示名，如 "Binance 实盘合约" / "OKX 模拟合约"。</summary>
    public static string GetDisplayName(TradingEnvironment environment) => (environment.Venue, environment.Mode) switch
    {
        (TradingVenue.Binance, TradingMode.LiveSpot) => "Binance 实盘现货",
        (TradingVenue.Binance, TradingMode.LiveFutures) => "Binance 实盘合约",
        (TradingVenue.Binance, TradingMode.FuturesTestnet) => "Binance Futures Testnet",
        (TradingVenue.Binance, TradingMode.SpotDemo) => "Binance 现货 Demo",
        (TradingVenue.Okx, TradingMode.LiveFutures) => "OKX 实盘合约",
        (TradingVenue.Okx, TradingMode.FuturesTestnet) => "OKX 模拟合约",
        (TradingVenue.Hyperliquid, TradingMode.LiveFutures) => "Hyperliquid 实盘永续",
        (TradingVenue.Hyperliquid, TradingMode.FuturesTestnet) => "Hyperliquid 测试网永续",
        _ => $"{environment.Venue} {environment.Mode}"
    };

    /// <summary>环境说明文案，展示给用户确认风险面。</summary>
    public static string GetDescription(TradingEnvironment environment) => (environment.Venue, environment.Mode) switch
    {
        (TradingVenue.Binance, TradingMode.LiveSpot) =>
            "订单会直接发送到 Binance 现货账户，请确认 API Key 权限与账户余额。",
        (TradingVenue.Binance, TradingMode.LiveFutures) =>
            "订单会直接发送到 Binance U本位合约账户，仅支持单向持仓模式。请确认 API Key 已开启合约权限。",
        (TradingVenue.Binance, TradingMode.FuturesTestnet) =>
            "订单会发送到 Binance Futures Testnet (demo-fapi.binance.com)。资产为虚拟资产，用于合约策略验证。",
        (TradingVenue.Binance, TradingMode.SpotDemo) =>
            "订单会发送到 Binance 现货 Demo 环境 (demo-api.binance.com)。使用实盘账户的虚拟余额，适合策略验证。",
        (TradingVenue.Okx, TradingMode.LiveFutures) =>
            "订单会直接发送到 OKX USDT 本位永续合约账户（净持仓模式）。请确认 API Key 已开启交易权限并绑定 IP 白名单。",
        (TradingVenue.Okx, TradingMode.FuturesTestnet) =>
            "订单会发送到 OKX 模拟交易（同一域名 + 模拟盘请求头）。资产为虚拟资产，用于合约策略验证。",
        (TradingVenue.Hyperliquid, TradingMode.LiveFutures) =>
            "订单会直接发送到 Hyperliquid 主网永续（Agent 钱包签名，逐仓）。USDC 按 1:1 记为 USDT，不支持追踪止损。Agent 钱包只能下单、撤单与调杠杆，不能提现或转账；账户须为标准（Manual）模式。",
        (TradingVenue.Hyperliquid, TradingMode.FuturesTestnet) =>
            "订单会发送到 Hyperliquid 测试网永续（Agent 钱包签名，逐仓）。USDC 按 1:1 记为 USDT，不支持追踪止损；资产为测试网虚拟资产，用于验证下单链路。",
        _ => "未登记描述的交易环境，请确认后再继续。"
    };
}
