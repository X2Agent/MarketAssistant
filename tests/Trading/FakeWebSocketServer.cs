using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace TestMarketAssistant.Trading;

/// <summary>
/// 回环地址上的最小 WebSocket 服务端：手工完成握手，之后由测试逐条收发文本，也能模拟对端突然断线。
/// 价格源的重连、心跳、订阅差量都靠它在不联网的前提下验证。
/// </summary>
internal sealed class FakeWebSocketServer : IAsyncDisposable
{
    private const string HandshakeGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(5);

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Channel<FakeWebSocketConnection> _connections = Channel.CreateUnbounded<FakeWebSocketConnection>();
    private readonly CancellationTokenSource _stopped = new();
    private readonly Task _acceptLoop;

    public FakeWebSocketServer()
    {
        _listener.Start();
        _acceptLoop = AcceptLoopAsync();
    }

    public Uri Endpoint => new($"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");

    /// <summary>等待下一条新连接（客户端每重连一次就会产生一条）。</summary>
    public async Task<FakeWebSocketConnection> AcceptConnectionAsync() =>
        await _connections.Reader.ReadAsync(_stopped.Token).AsTask().WaitAsync(DefaultWait);

    /// <summary>在给定时间内等待新连接；等不到返回 null（用来断言「没有重连」）。</summary>
    public async Task<FakeWebSocketConnection?> TryAcceptConnectionAsync(TimeSpan wait)
    {
        try
        {
            return await _connections.Reader.ReadAsync(_stopped.Token).AsTask().WaitAsync(wait);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopped.CancelAsync();
        _listener.Stop();
        await _acceptLoop;
        _stopped.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stopped.Token);
                _connections.Writer.TryWrite(await HandshakeAsync(client));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private static async Task<FakeWebSocketConnection> HandshakeAsync(TcpClient client)
    {
        var stream = client.GetStream();
        var request = new StringBuilder();
        var single = new byte[1];
        while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            await stream.ReadExactlyAsync(single);
            request.Append((char)single[0]);
        }

        var key = request.ToString().Split("\r\n")
            .Single(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            .Split(':', 2)[1].Trim();
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + HandshakeGuid)));
        var response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                       $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response));

        var socket = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
        return new FakeWebSocketConnection(socket, client);
    }
}

/// <summary>服务端视角的一条连接。</summary>
internal sealed class FakeWebSocketConnection(WebSocket socket, TcpClient client)
{
    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(5);

    /// <summary>收下一条完整的文本消息。</summary>
    public async Task<string> ReceiveTextAsync()
    {
        using var timeout = new CancellationTokenSource(DefaultWait);
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
    }

    public async Task SendTextAsync(string text)
    {
        using var timeout = new CancellationTokenSource(DefaultWait);
        await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, timeout.Token);
    }

    /// <summary>不走关闭握手直接切断连接，模拟网络断线 / 对端崩溃。</summary>
    public void Drop()
    {
        socket.Abort();
        client.Dispose();
    }

    /// <summary>一直收到客户端把连接关掉为止（客户端直接释放 socket，服务端会读到关闭帧或连接中断）。</summary>
    public async Task WaitUntilClosedAsync()
    {
        using var timeout = new CancellationTokenSource(DefaultWait);
        var buffer = new byte[1024];
        try
        {
            while ((await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token)).MessageType != WebSocketMessageType.Close)
            {
            }
        }
        catch (Exception ex) when (ex is WebSocketException or IOException)
        {
        }
    }
}
