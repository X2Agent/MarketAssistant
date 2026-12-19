using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Services.Trading.Exchanges;

/// <summary>
/// 给单个交易环境的客户端加上 API 健康度埋点：所有 IExchangeClient 调用都经过这里，
/// 失败计数在此记录，风控据此做 API 异常熔断。一个环境一个实例、一份健康度，
/// 某个场所的网络故障不会让其它环境的风控误熔断。
/// </summary>
public sealed class HealthTrackingExchangeClient(IExchangeClient inner, ApiHealthMonitor apiHealthMonitor) : IExchangeClient, IExchangeInstruments
{
    private readonly IExchangeClient _inner = inner;
    private readonly ApiHealthMonitor _apiHealthMonitor = apiHealthMonitor;

    public string ExchangeName => _inner.ExchangeName;

    public bool IsFutures => _inner.IsFutures;

    /// <summary>客户端订单 ID 长度上限（币安 36 / OKX 32）；不转发会让包装器恒返回接口默认值 36。</summary>
    public int ClientOrderIdMaxLength => _inner.ClientOrderIdMaxLength;

    /// <summary>该场所是否支持交易所侧追踪止损；不转发会让包装器恒返回接口默认值 true。</summary>
    public bool SupportsTrailingStop => _inner.SupportsTrailingStop;

    /// <summary>下单响应是否缺少手续费资产；不转发会让包装器恒返回接口默认值 false。</summary>
    public bool PlacementResponseOmitsCommission => _inner.PlacementResponseOmitsCommission;

    public Task<IReadOnlyList<string>> GetTradableSymbolsAsync(CancellationToken ct = default) =>
        _inner is IExchangeInstruments instruments
            ? instruments.GetTradableSymbolsAsync(ct)
            : throw new NotSupportedException($"{_inner.ExchangeName} 不支持查询可交易对");

    public Task<ExchangeAccountInfo> GetAccountInfoAsync(CancellationToken ct = default)
        => TrackAsync(client => client.GetAccountInfoAsync(ct), ct);

    public Task<ExchangeOrderResult> PlaceOrderAsync(
        string instrumentSymbol,
        OrderSide side,
        OrderType type,
        decimal quantity,
        decimal? price = null,
        string? clientOrderId = null,
        bool reduceOnly = false,
        string? positionSide = null,
        decimal? stopPrice = null,
        int? trailingDelta = null,
        CancellationToken ct = default)
        => TrackAsync(client => client.PlaceOrderAsync(
            instrumentSymbol, side, type, quantity, price, clientOrderId, reduceOnly,
            positionSide, stopPrice, trailingDelta, ct), ct);

    public Task<ExchangeOrderResult> GetOrderAsync(
        string instrumentSymbol,
        string orderId,
        CancellationToken ct = default)
        => TrackAsync(client => client.GetOrderAsync(instrumentSymbol, orderId, ct), ct);

    public Task<ExchangeOrderResult> GetOrderByClientOrderIdAsync(
        string instrumentSymbol,
        string clientOrderId,
        CancellationToken ct = default)
        => TrackAsync(client => client.GetOrderByClientOrderIdAsync(instrumentSymbol, clientOrderId, ct), ct);

    public Task<ExchangeOrderResult> CancelOrderAsync(
        string instrumentSymbol,
        string orderId,
        CancellationToken ct = default)
        => TrackAsync(client => client.CancelOrderAsync(instrumentSymbol, orderId, ct), ct);

    public Task<List<ExchangeOrderResult>> GetOpenOrdersAsync(
        string? instrumentSymbol = null,
        CancellationToken ct = default)
        => TrackAsync(client => client.GetOpenOrdersAsync(instrumentSymbol, ct), ct);

    public Task<IReadOnlyList<ExchangeOrderResult>> PlaceSpotOcoAsync(
        string instrumentSymbol,
        OrderSide side,
        decimal quantity,
        string? stopClientOrderId,
        decimal stopPrice,
        string? takeProfitClientOrderId,
        decimal takeProfitPrice,
        CancellationToken ct = default)
        => TrackAsync(client => client.PlaceSpotOcoAsync(
            instrumentSymbol, side, quantity, stopClientOrderId, stopPrice,
            takeProfitClientOrderId, takeProfitPrice, ct), ct);

    public Task<List<ExchangePosition>> GetPositionsAsync(
        string? instrumentSymbol = null,
        CancellationToken ct = default)
        => TrackAsync(client => client.GetPositionsAsync(instrumentSymbol, ct), ct);

    public Task SetLeverageAsync(string instrumentSymbol, int leverage, CancellationToken ct = default)
        => TrackAsync(client => TrackVoidAsync(client.SetLeverageAsync(instrumentSymbol, leverage, ct)), ct);

    /// <summary>把无返回值的调用包装为可埋点的 Task&lt;T&gt;。</summary>
    private static async Task<byte> TrackVoidAsync(Task task)
    {
        await task.ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// 记录一次交易所调用的成败。用户主动取消（ct.IsCancellationRequested）不算 API 故障；
    /// 业务错误（余额不足、参数非法）同样是"API 正常工作"的证据，
    /// 只有传输层故障（网络/超时/5xx）计入失败——把业务拒绝或主动取消也算故障会让风控误熔断。
    /// </summary>
    private async Task<T> TrackAsync<T>(Func<IExchangeClient, Task<T>> call, CancellationToken ct = default)
    {
        try
        {
            var result = await call(_inner).ConfigureAwait(false);
            _apiHealthMonitor.RecordSuccess();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (IsTransportFailure(ex, ct))
        {
            _apiHealthMonitor.RecordFailure();
            throw;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            _apiHealthMonitor.RecordSuccess();
            throw;
        }
    }

    /// <summary>
    /// 判定异常是否为传输层故障。交易所客户端会把 HttpRequestException 包装成
    /// FriendlyException，必须沿 InnerException 链递归判定；调用方主动取消不计为传输故障。
    /// </summary>
    private static bool IsTransportFailure(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return false;

        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current is System.Net.Http.HttpRequestException or TimeoutException or TaskCanceledException)
                return true;
        }

        return false;
    }
}
