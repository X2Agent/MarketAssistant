using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 交易 API 密钥加密存储接口，独立于 UserSetting，按「场所 × 模式」隔离密钥。
/// </summary>
/// <remarks>
/// <b>为什么键是二元组而不是 <see cref="TradingMode"/>：</b>币安与 OKX 的合约实盘都是
/// <c>LiveFutures</c>，同一个模式值对应两个完全不同的账户。若仍按模式存，
/// 两家的密钥会互相覆盖——切到 OKX 却拿着币安的密钥下单。
/// </remarks>
public interface ITradingCredentialStore
{
    /// <summary>
    /// 获取指定交易环境的 API 密钥。未配置时返回空串。
    /// </summary>
    (string ApiKey, string SecretKey) GetCredentials(TradingVenue venue, TradingMode mode);

    /// <summary>
    /// 设置指定交易环境的 API 密钥并加密持久化。
    /// </summary>
    void SetCredentials(TradingVenue venue, TradingMode mode, string apiKey, string secretKey);

    /// <summary>
    /// 指定交易环境是否已配置密钥
    /// </summary>
    bool IsConfigured(TradingVenue venue, TradingMode mode);

    /// <summary>
    /// 清除指定交易环境的密钥
    /// </summary>
    void ClearCredentials(TradingVenue venue, TradingMode mode);
}
