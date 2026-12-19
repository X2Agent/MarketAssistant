using Coachlight.Avalonia.Persistence;

namespace MarketAssistant.Services.Settings;

/// <summary>复用用户设置保存主窗口 Tour 的完成状态，避免另建进度文件。</summary>
public sealed class MainTourProgressStore(IUserSettingService userSettingService) : IProgressStore
{
    public const string TourId = "main-window";

    public bool IsCompleted(string tourId) =>
        tourId == TourId && userSettingService.CurrentSetting.OnboardingCompleted;

    public void MarkCompleted(string tourId)
    {
        if (tourId == TourId)
            userSettingService.UpdateSetting(setting => setting.OnboardingCompleted = true);
    }

    public void Reset(string tourId)
    {
        if (tourId == TourId)
            userSettingService.UpdateSetting(setting => setting.OnboardingCompleted = false);
    }
}
