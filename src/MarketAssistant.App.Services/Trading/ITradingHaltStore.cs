namespace MarketAssistant.Services.Trading;

/// <summary>
/// 紧急停止标记的持久化存储。停机是全局状态——与任何交易环境无关，所以它不挂在某个环境的
/// <see cref="TradingDataService"/> 上；抽成接口是为了让 <see cref="TradingHaltState"/> 的 fail-closed 行为可以用替身测试。
/// </summary>
public interface ITradingHaltStore
{
    /// <summary>读取停机标记；从未登记过时返回未停机。</summary>
    Task<(bool Halted, string Reason, DateTime? HaltedAtUtc)> LoadAsync(CancellationToken ct = default);

    /// <summary>登记停机。</summary>
    Task HaltAsync(string reason, CancellationToken ct = default);

    /// <summary>解除停机。</summary>
    Task ResumeAsync(CancellationToken ct = default);
}
