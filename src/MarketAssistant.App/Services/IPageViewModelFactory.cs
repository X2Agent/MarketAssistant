using MarketAssistant.ViewModels;

namespace MarketAssistant.Services;

/// <summary>
/// 页面 ViewModel 工厂：导航触发时才实例化页面，替代散落的 Func 委托与 IServiceProvider 服务定位。
/// </summary>
public interface IPageViewModelFactory
{
    T Create<T>() where T : ViewModelBase;

    /// <summary>
    /// 创建需要运行时参数的 ViewModel（如绑定某个交易环境的运行时）：参数按类型匹配构造函数，其余依赖仍由容器解析。
    /// 这类 ViewModel 的参数无法由容器提供，因此不在容器里注册。
    /// </summary>
    T Create<T>(params object[] arguments) where T : ViewModelBase;

    ViewModelBase Create(Type viewModelType);
}
