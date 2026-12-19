using MarketAssistant.Infrastructure.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace TestMarketAssistant.Infrastructure;

/// <summary>
/// <see cref="BackgroundLoop"/> 契约测试：套利雷达、指标告警评估两个后台服务共用这套骨架，
/// 要锁定的是“单次失败不让循环退出”与“取消时静默退出、不再执行下一轮”。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public class BackgroundLoopTest
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(10);

    [TestMethod]
    public async Task RunPeriodicAsync_IterationThrows_NextCycleStillRuns()
    {
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        var loop = BackgroundLoop.RunPeriodicAsync("测试循环", TimeSpan.Zero, Interval, _ =>
            Interlocked.Increment(ref calls) == 1
                ? throw new InvalidOperationException("第一次执行失败")
                : Task.CompletedTask,
            NullLogger.Instance, cancellation.Token);

        var ranAgain = await TestWait.WaitUntilAsync(() => Volatile.Read(ref calls) >= 3, TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await loop;

        Assert.IsTrue(ranAgain, "单次失败只记日志，后续周期要继续执行");
    }

    [TestMethod]
    public async Task RunPeriodicAsync_CancelledDuringStartupDelay_ExitsWithoutRunning()
    {
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        var loop = BackgroundLoop.RunPeriodicAsync("测试循环", TimeSpan.FromMinutes(1), Interval, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.CompletedTask;
        }, NullLogger.Instance, cancellation.Token);

        await cancellation.CancelAsync();
        await loop;

        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public async Task RunPeriodicAsync_CancelledWhileRunning_ExitsWithoutRunningAgain()
    {
        var calls = 0;
        var started = new TaskCompletionSource();
        using var cancellation = new CancellationTokenSource();
        var loop = BackgroundLoop.RunPeriodicAsync("测试循环", TimeSpan.Zero, Interval, async token =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, NullLogger.Instance, cancellation.Token);

        await started.Task;
        await cancellation.CancelAsync();
        await loop;

        Assert.AreEqual(1, calls);
    }
}
