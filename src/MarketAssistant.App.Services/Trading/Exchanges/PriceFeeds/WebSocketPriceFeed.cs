using System.Diagnostics;
using System.Net.WebSockets;
using System.Threading.Channels;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading.Exchanges.PriceFeeds;

/// <summary>
/// 基于原生 WebSocket 的价格源基类：负责连接、订阅差量、心跳、断线重连与中断 / 恢复事件。
/// 子类只描述「这个场所的线上协议」：符号映射、订阅与心跳报文、消息解析。
/// </summary>
/// <remarks>
/// 一次连接 = 三个并行循环（接收、心跳、订阅同步），任何一个结束或出错都会拆掉整条连接，按固定间隔重连，重连后订阅意图从头同步。
/// 所有发送都发生在这三个循环里：<see cref="SubscribeAsync"/> 只改订阅意图并发信号、不碰 socket，所以不会因连接状态抛出。
/// </remarks>
internal abstract class WebSocketPriceFeed(
    TradingEnvironment environment,
    PriceKind priceKind,
    Uri endpoint,
    TimeSpan heartbeatInterval,
    TimeSpan reconnectDelay,
    ILogger logger) : IVenuePriceFeed, IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>连续这么多个心跳间隔没有收到任何消息（含心跳应答），判定连接已死而不是静默。</summary>
    private const int MissedHeartbeatsBeforeDead = 3;

    private readonly string _displayName = TradingEnvironmentService.GetDisplayName(environment);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Dictionary<string, Dictionary<string, string>> _subscribers = new(StringComparer.Ordinal);
    private readonly Channel<bool> _syncSignal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private Task? _runTask;
    private CancellationTokenSource? _runCts;
    private long _lastReceivedTimestamp;

    /// <summary>当前需要的订阅：线上标识 → 应用符号。整体替换、从不原地修改，接收线程无锁读取。</summary>
    private volatile Dictionary<string, string> _desired = new(StringComparer.Ordinal);

    public TradingEnvironment Environment => environment;

    public PriceKind PriceKind => priceKind;

    public event Action<string, decimal>? PriceUpdated;

    public event Action? ConnectionInterrupted;

    public event Action? ConnectionRestored;

    protected ILogger Logger => logger;

    protected abstract string HeartbeatMessage { get; }

    /// <summary>应用符号（大写，如 BTCUSDT）→ 线上标识；本场所没有该标的返回 null，跳过且不影响其他标的。</summary>
    protected abstract string? ToWireSymbol(string instrumentSymbol);

    /// <summary>每次连接建立后无条件先发的报文（订阅全市场推送的协议在这里订阅）。</summary>
    protected virtual IEnumerable<string> ConnectMessages() => [];

    protected virtual IEnumerable<string> SubscribeMessages(IReadOnlyCollection<string> wireSymbols) => [];

    protected virtual IEnumerable<string> UnsubscribeMessages(IReadOnlyCollection<string> wireSymbols) => [];

    /// <summary>解析一条文本消息；对被订阅的标的调用 <see cref="Publish"/>。</summary>
    protected abstract void OnMessage(string text);

    /// <summary>该线上标识当前是否被订阅：解析端据此跳过无关标的，省掉数字解析。</summary>
    protected bool IsSubscribed(string wireSymbol) => _desired.ContainsKey(wireSymbol);

    protected void Publish(string wireSymbol, decimal price)
    {
        if (_desired.TryGetValue(wireSymbol, out var symbol))
            PriceUpdated?.Invoke(symbol, price);
    }

    public async Task SubscribeAsync(string subscriberKey, IEnumerable<string> instrumentSymbols)
    {
        var wanted = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var symbol in instrumentSymbols.Select(s => s.ToUpperInvariant()).Distinct())
        {
            var wireSymbol = ToWireSymbol(symbol);
            if (wireSymbol is null)
            {
                logger.LogWarning("{Environment} 不提供 {Symbol} 的行情推送，已跳过", _displayName, symbol);
                continue;
            }

            wanted[wireSymbol] = symbol;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _subscribers[subscriberKey] = wanted;
            await ApplyAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UnsubscribeAllAsync(string subscriberKey)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_subscribers.Remove(subscriberKey))
                await ApplyAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _subscribers.Clear();
            _desired = new Dictionary<string, string>(StringComparer.Ordinal);
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 同步释放：应用退出时容器同步释放单例，而 <see cref="IAsyncDisposable"/> 单例在同步释放下会抛异常、
    /// 并让其余单例都得不到释放。这里只发取消信号，不在 UI 线程上等待连接循环收尾（与既有 WebSocket 服务的约定一致）。
    /// </summary>
    public void Dispose() => _runCts?.Cancel();

    /// <summary>按各订阅方的集合重算并集：并集为空就断开，否则启动连接或通知同步循环补发订阅差量。调用方须持有 <c>_gate</c>。</summary>
    private async Task ApplyAsync()
    {
        var desired = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var subscriber in _subscribers.Values)
        {
            foreach (var (wireSymbol, symbol) in subscriber)
                desired[wireSymbol] = symbol;
        }

        _desired = desired;

        if (desired.Count == 0)
        {
            await StopAsync().ConfigureAwait(false);
            return;
        }

        if (_runTask is null)
        {
            _runCts = new CancellationTokenSource();
            _runTask = RunAsync(_runCts.Token);
            return;
        }

        _syncSignal.Writer.TryWrite(true);
    }

    private async Task StopAsync()
    {
        if (_runTask is null)
            return;

        await _runCts!.CancelAsync().ConfigureAwait(false);
        await _runTask.ConfigureAwait(false);
        _runCts.Dispose();
        _runCts = null;
        _runTask = null;
    }

    /// <summary>连接循环：连上 → 服务 → 断开 → 等待 → 重连，直到被取消。循环自己不抛，单次失败只记日志并重连。</summary>
    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var interrupted = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket();
                using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    connectTimeout.CancelAfter(ConnectTimeout);
                    await socket.ConnectAsync(endpoint, connectTimeout.Token).ConfigureAwait(false);
                }

                if (interrupted)
                {
                    interrupted = false;
                    ConnectionRestored?.Invoke();
                }

                await ServeConnectionAsync(socket, cancellationToken).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested)
                    logger.LogWarning("{Environment} 行情连接被对端关闭，{Delay} 后重连", _displayName, reconnectDelay);
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                    return;

                logger.LogWarning(ex, "{Environment} 行情连接断开，{Delay} 后重连", _displayName, reconnectDelay);
            }

            if (cancellationToken.IsCancellationRequested)
                return;

            if (!interrupted)
            {
                interrupted = true;
                ConnectionInterrupted?.Invoke();
            }

            try
            {
                await Task.Delay(reconnectDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>服务一条已建立的连接：三个循环中任何一个结束（对端关闭）或出错，就取消其余并结束。</summary>
    private async Task ServeConnectionAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref _lastReceivedTimestamp, Stopwatch.GetTimestamp());

        Task[] loops =
        [
            ReceiveLoopAsync(socket, connectionCts.Token),
            HeartbeatLoopAsync(socket, connectionCts.Token),
            SyncLoopAsync(socket, connectionCts.Token)
        ];

        await Task.WhenAny(loops).ConfigureAwait(false);
        await connectionCts.CancelAsync().ConfigureAwait(false);

        try
        {
            await Task.WhenAll(loops).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (connectionCts.IsCancellationRequested)
        {
            // 取消是上面主动拆连接造成的；真正的故障是其他异常类型，会照常抛给连接循环
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return;

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            Volatile.Write(ref _lastReceivedTimestamp, Stopwatch.GetTimestamp());
            OnMessage(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
        }
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var deadAfter = heartbeatInterval * MissedHeartbeatsBeforeDead;
        using var timer = new PeriodicTimer(heartbeatInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            var silentFor = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastReceivedTimestamp));
            if (silentFor > deadAfter)
                throw new TimeoutException($"{silentFor.TotalSeconds:F0} 秒内没有收到任何消息（含心跳应答）");

            await SendAsync(socket, HeartbeatMessage, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 订阅同步循环：先发连接即发报文，再把「当前意图」与「本连接已订阅」的差量发出去；
    /// 之后每收到一次意图变更信号就再对一次，意图在两次对账之间多次变化也只会按最新值同步一次。
    /// </summary>
    private async Task SyncLoopAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var remote = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in ConnectMessages())
            await SendAsync(socket, message, cancellationToken).ConfigureAwait(false);

        do
        {
            var desired = _desired;
            string[] added = [.. desired.Keys.Where(wireSymbol => !remote.Contains(wireSymbol))];
            string[] removed = [.. remote.Where(wireSymbol => !desired.ContainsKey(wireSymbol))];

            foreach (var message in UnsubscribeMessages(removed))
                await SendAsync(socket, message, cancellationToken).ConfigureAwait(false);

            foreach (var message in SubscribeMessages(added))
                await SendAsync(socket, message, cancellationToken).ConfigureAwait(false);

            remote.ExceptWith(removed);
            remote.UnionWith(added);
        }
        while (await _syncSignal.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
               && _syncSignal.Reader.TryRead(out _));
    }

    /// <summary>心跳循环与同步循环会同时发送，而 <see cref="ClientWebSocket"/> 不允许并发发送。</summary>
    private async Task SendAsync(ClientWebSocket socket, string message, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket
                .SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }
}
