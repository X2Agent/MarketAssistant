using Microsoft.Extensions.Logging;

namespace MarketAssistant.Infrastructure.Core;

/// <summary>后台周期任务的共享骨架：启动延迟、固定周期、单次失败隔离、取消静默退出。</summary>
internal static class BackgroundLoop
{
    /// <summary>
    /// 先等 <paramref name="startupDelay"/>，随后立即执行第一次，之后每隔 <paramref name="interval"/> 执行一次，直到取消。
    /// 单次执行失败只记日志、下个周期继续；取消时静默返回，不向外抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    /// <param name="name">循环名称，只用于失败日志，如“套利雷达扫描”。</param>
    public static async Task RunPeriodicAsync(
        string name,
        TimeSpan startupDelay,
        TimeSpan interval,
        Func<CancellationToken, Task> iterationAsync,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(startupDelay, cancellationToken);

            using var timer = new PeriodicTimer(interval);
            do
            {
                try
                {
                    await iterationAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "{Loop}周期异常，将在下个周期重试", name);
                }
            }
            while (await timer.WaitForNextTickAsync(cancellationToken));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
