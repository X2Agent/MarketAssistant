using System.Net;
using System.Text;
using Moq;

namespace TestMarketAssistant.DataProviders;

/// <summary>
/// 按请求返回预设响应的 HttpMessageHandler 桩，并记录收到的请求（不访问真实网络）。
/// </summary>
internal sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

    public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _responder = (request, _) => Task.FromResult(responder(request));
    }

    public StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder;
    }

    public List<string> RequestUrls { get; } = [];

    public List<string> RequestBodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);

        // 并发请求的测试（如雷达按币种并行取数）会同时进入这里；AbsoluteUri 保持线上实际发送的转义形式
        lock (RequestUrls)
        {
            RequestUrls.Add(request.RequestUri!.AbsoluteUri);
            RequestBodies.Add(body);
        }

        return await _responder(request, cancellationToken);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>
    /// 所有命名客户端都走同一个桩，由 baseAddressOf 按客户端名给出主机，便于桩按主机路由。
    /// </summary>
    public IHttpClientFactory CreateFactory(Func<string, Uri> baseAddressOf)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns((string name) => new HttpClient(this, disposeHandler: false) { BaseAddress = baseAddressOf(name) });
        return factory.Object;
    }
}
