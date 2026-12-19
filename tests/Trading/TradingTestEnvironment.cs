using MarketAssistant.Applications.Settings;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 特征化测试共用：构造不触碰真实设置文件的默认交易环境服务。
/// </summary>
internal static class TradingTestEnvironment
{
    internal sealed record Context(
        TradingEnvironmentService Environment,
        Mock<IUserSettingService> Settings,
        UserSetting Setting);

    internal static Context Create(TradingMode mode, TradingVenue venue = TradingVenue.Binance)
    {
        var setting = new UserSetting { CryptoTradingMode = mode, CryptoTradingVenue = venue };
        var settings = new Mock<IUserSettingService>();
        settings.SetupGet(s => s.CurrentSetting).Returns(setting);
        // 与真实 UpdateSetting 一致：变更应用到当前设置对象，便于断言持久化的内容
        settings.Setup(s => s.UpdateSetting(It.IsAny<Action<UserSetting>>()))
            .Callback<Action<UserSetting>>(mutate => mutate(setting));

        var environment = new TradingEnvironmentService(settings.Object, NullLogger<TradingEnvironmentService>.Instance);
        return new Context(environment, settings, setting);
    }
}
