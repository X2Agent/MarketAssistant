namespace TestMarketAssistant;

/// <summary>等后台异步工作落定的共享等待，供需要“发起后等结果”的测试使用。</summary>
internal static class TestWait
{
    /// <summary>
    /// 每 10 毫秒检查一次条件，超时返回 false。
    /// 不在这里直接让用例失败：调用方可能要先放行挂起的请求、等后台收尾再断言，否则失败时后台还占着数据库文件。
    /// </summary>
    public static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        using var timeoutSource = new CancellationTokenSource(timeout);
        while (!condition())
        {
            if (timeoutSource.IsCancellationRequested)
                return false;

            await Task.Delay(10);
        }

        return true;
    }
}
