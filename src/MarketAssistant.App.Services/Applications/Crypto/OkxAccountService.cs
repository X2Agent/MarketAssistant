using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using MarketAssistant.Applications.Cache;
using MarketAssistant.DataProviders.Derivatives;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Crypto;

/// <summary>
/// OKX v5 账户与交易服务（USDT 本位永续，净持仓模式）。
/// 只做 HTTP 与字段映射；错误码的语义判定集中在一处，由 <see cref="OkxExchangeClient"/> 决定如何呈现。
/// 条件单（algo）在 <c>OkxAccountService.Algo.cs</c>，响应 DTO 在 <c>OkxAccountModels.cs</c>。
/// </summary>
/// <remarks>
/// <para>
/// <b>错误不走 HTTP 状态码</b>：业务错误是 HTTP 200 + <c>code</c> 非 "0"（写请求则在 <c>data[0].sCode</c> 里）。
/// 两处都要校验——只看 <c>code</c> 会把"下单被拒"当成成功。
/// </para>
/// <para>
/// <b>符号用 <c>BTC-USDT-SWAP</c></b>，与应用内部的 <c>BTCUSDT</c> 不同，转换只在 <see cref="ToInstrument"/> 一处。
/// </para>
/// <para>
/// <b>数量单位是"张"，不是币</b>：<c>sz</c> / <c>pos</c> / <c>accFillSz</c> / <c>lotSz</c> 都按张计，
/// 一张 = 面值 × 乘数 个币（BTC-USDT-SWAP 为 0.01 币，PEPE-USDT-SWAP 为 10,000,000 币）。
/// 应用全程按币数记账、风控与对账，所以换算只在本类边界做：出站币数→张数，入站张数→币数。
/// </para>
/// <para>
/// <b>异常形状是资金安全契约</b>：业务拒绝抛 <see cref="OkxApiException"/>（无内层异常，调用方据此记"明确被拒"）；
/// 服务端故障 / 超时抛 <see cref="HttpRequestException"/>（请求可能已落地，调用方必须回查再决定），
/// 业务码说明结果未知的（50004 / 50013 / 50026，见 <see cref="OutcomeUnknownCodes"/>）同样归入后者，
/// 不论它们出现在外层 <c>code</c>、逐单 <c>sCode</c> 还是非 2xx 的响应体里。
/// 发请求之前的本地校验失败抛无内层异常的 <see cref="FriendlyException"/>（订单从未发出）。
/// </para>
/// </remarks>
public sealed partial class OkxAccountService(
    OkxAuthService authService,
    OkxClient publicClient,
    IMemoryCache memoryCache,
    IHttpClientFactory httpClientFactory,
    Microsoft.Extensions.Logging.ILogger<OkxAccountService> logger)
{
    /// <summary>带签名的交易专用客户端：与公共行情客户端分开注册，不对非幂等写请求自动重发。</summary>
    private const string HttpClientName = "OkxTrading";

    /// <summary>合约规格缓存时长：面值与步长几乎不变，下单热路径不应每次都请求；新上线合约最迟 1 小时后可交易。</summary>
    private static readonly TimeSpan InstrumentCacheDuration = TimeSpan.FromHours(1);

    /// <summary>
    /// 说明「结果未知」的业务码：50004 超时（OKX 明说不代表请求失败）、50013 系统繁忙、50026 系统错误。
    /// 请求可能已经落地，不能当作明确拒单；限频（50011）等其余码是明确的拒绝。
    /// </summary>
    private static readonly HashSet<string> OutcomeUnknownCodes = ["50004", "50013", "50026"];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    /// <summary>应用内部符号（BTCUSDT）→ OKX 合约名（BTC-USDT-SWAP）。</summary>
    /// <remarks>
    /// OKX 的永续**没有千倍合约命名**（PEPE 就是 PEPE-USDT-SWAP），所以这里不做 1000 前缀探测；
    /// 与币安适配器的 <c>UsdtContractCandidates</c> 不同，不要照搬那套回退逻辑。
    /// </remarks>
    internal static string ToInstrument(string symbol)
    {
        var upper = symbol.ToUpperInvariant();
        if (DerivativeContractNames.IsOkxLinearSwap(upper))
            return upper;

        if (upper.EndsWith("USDT", StringComparison.Ordinal))
            return upper[..^4] + DerivativeContractNames.OkxLinearSwapSuffix;

        return upper + DerivativeContractNames.OkxLinearSwapSuffix;
    }

    /// <summary>OKX 合约名（BTC-USDT-SWAP）→ 应用内部符号（BTCUSDT）。</summary>
    internal static string FromInstrument(string instrumentId)
    {
        var upper = instrumentId.ToUpperInvariant();
        if (DerivativeContractNames.IsOkxLinearSwap(upper))
            return upper[..^DerivativeContractNames.OkxLinearSwapSuffix.Length] + "USDT";

        return upper;
    }

    // ---------- 张数与币数 ----------

    /// <summary>每张合约对应的币数 = 面值 × 乘数。</summary>
    internal static decimal CoinsPerContract(OkxSwapInstrument instrument) =>
        instrument.ContractValue * instrument.ContractMultiplier;

    /// <summary>币数 → 张数，向下取整到下单步长（宁可少下不可超量，与币安适配器的步长取整同口径）。</summary>
    internal static decimal ToContracts(OkxSwapInstrument instrument, decimal coins) =>
        Math.Floor(coins / CoinsPerContract(instrument) / instrument.LotSize) * instrument.LotSize;

    /// <summary>
    /// 全部永续合约规格（合约名 → 规格），内存缓存。规格是交易所事实，不落库（见 docs/local-storage.md 的存储原则）。
    /// </summary>
    private async Task<IReadOnlyDictionary<string, OkxSwapInstrument>> GetInstrumentsAsync(CancellationToken cancellationToken) =>
        (await memoryCache.GetOrCreateAsync(CacheKeys.OkxSwapInstruments, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = InstrumentCacheDuration;
            var instruments = await publicClient.GetSwapInstrumentsAsync(cancellationToken);
            return instruments.ToDictionary(instrument => instrument.InstrumentId, StringComparer.Ordinal);
        }))!;

    /// <summary>当前环境可交易的 USDT 本位永续，复用公共合约规格缓存。</summary>
    public async Task<IReadOnlyList<string>> GetTradableSymbolsAsync(CancellationToken cancellationToken = default)
    {
        var instruments = await GetInstrumentsAsync(cancellationToken);
        return [.. instruments.Values
            .Where(instrument => instrument.State == "live" && DerivativeContractNames.IsOkxLinearSwap(instrument.InstrumentId))
            .Select(instrument => FromInstrument(instrument.InstrumentId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(symbol => symbol, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>按合约名取规格；没有该合约是调用方给错了标的，属于明确的拒绝（订单尚未发送）。</summary>
    private static OkxSwapInstrument Find(IReadOnlyDictionary<string, OkxSwapInstrument> instruments, string instrumentId) =>
        instruments.TryGetValue(instrumentId, out var instrument)
            ? instrument
            : throw new FriendlyException($"OKX 没有合约 {instrumentId}，无法换算下单数量");

    /// <summary>价格取整到合约的价格步长（四舍五入）；没有价格或规格里没有步长时原样返回。</summary>
    private static decimal? RoundToTick(OkxSwapInstrument instrument, decimal? price) =>
        price is { } value ? ExchangeSymbolFilterCache.RoundPriceToTick(value, instrument.TickSize) ?? value : null;

    /// <summary>下单规则（币数口径）：步长与最小数量由「张」按面值折算；OKX 永续没有最小名义金额限制。</summary>
    public async Task<InstrumentRules> GetInstrumentRulesAsync(string symbol, CancellationToken cancellationToken)
    {
        var instrument = Find(await GetInstrumentsAsync(cancellationToken), ToInstrument(symbol));
        var coinsPerContract = CoinsPerContract(instrument);
        return new InstrumentRules(
            instrument.LotSize * coinsPerContract,
            Math.Max(instrument.MinSize, instrument.LotSize) * coinsPerContract,
            0);
    }

    /// <summary>入站：把订单的委托量与成交量从张数换算成币数，写入 <see cref="OkxOrderDetails.Quantity"/> 等字段。</summary>
    private static OkxOrderDetails WithCoinQuantities(
        OkxOrderDetails details, IReadOnlyDictionary<string, OkxSwapInstrument> instruments)
    {
        var coinsPerContract = CoinsPerContract(Find(instruments, details.InstrumentId));
        details.Quantity = ParseDecimal(details.Size) * coinsPerContract;
        details.ExecutedQuantity = ParseDecimal(details.AccumulatedFillSize) * coinsPerContract;
        return details;
    }

    // ---------- 账户与持仓 ----------

    /// <summary>
    /// 开盘前校验账户配置，对应本适配器下单的三个前提：合约账户模式、净持仓（<c>posSide=net</c>）、
    /// 逐仓且自动划转保证金（<c>tdMode=isolated</c>，与币安适配器同口径，风控的强平距离依赖逐仓强平价）。
    /// 不满足时 OKX 只会逐笔拒单并给出晦涩的错误码（51000、50072 等），在监控启动时挡住更早、更明确。
    /// 只对文档明确的坏状态拒绝；配置只提示、不代为切换——切换需要平仓撤单，后果由用户自己决定。
    /// </summary>
    public async Task EnsureAccountConfigAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<OkxAccountConfig>(HttpMethod.Get, "/api/v5/account/config", null, cancellationToken);
        EnsureSuccess(response, "查询账户配置");
        var config = response.Data.FirstOrDefault()
                     ?? throw new InvalidOperationException("OKX 账户配置响应缺少 data");

        if (config.AccountLevel == "1")
        {
            throw new FriendlyException(
                "OKX 账户当前是现货模式，不能交易永续合约。请先在 OKX 把账户模式切换为「合约模式」后重试");
        }

        if (config.AccountLevel is "3" or "4")
        {
            throw new FriendlyException(
                "OKX 账户当前是跨币种保证金 / 组合保证金模式，这两种模式不再支持逐仓（OKX 错误码 50072），而本应用按逐仓下单。" +
                "请先在 OKX 把账户模式切换为「合约模式」后重试");
        }

        if (config.PositionMode != "net_mode")
        {
            throw new FriendlyException(
                "OKX 账户当前是开平仓（双向持仓）模式，本应用只支持买卖（净持仓）模式。" +
                "请在 OKX 的交易设置里把持仓模式改为「买卖模式」（net_mode）后重试；切换前需平掉全部持仓并撤销挂单");
        }

        if (config.ContractIsolatedMode == "autonomy")
        {
            throw new FriendlyException(
                "OKX 账户的合约逐仓保证金是手动划转（autonomy），本应用不会划转保证金，开仓会因保证金为空被拒。" +
                "请在 OKX 的交易设置里把合约逐仓保证金改为自动划转（automatic）后重试");
        }
    }

    public async Task<ExchangeAccountInfo> GetAccountInfoAsync(CancellationToken cancellationToken)
    {
        var response = await SendAsync<OkxBalanceData>(
            HttpMethod.Get, "/api/v5/account/balance", null, cancellationToken);
        EnsureSuccess(response, "查询账户余额");

        var balances = new List<ExchangeBalance>();
        foreach (var detail in response.Data.SelectMany(data => data.Details))
        {
            if (ParseDecimal(detail.Equity) <= 0)
                continue;

            balances.Add(new ExchangeBalance
            {
                Asset = detail.Currency.ToUpperInvariant(),
                // OKX 的 availBal 是可用，frozenBal 是冻结；equity 含未实现盈亏，不用它冒充可用余额
                Free = ParseDecimal(detail.AvailableBalance),
                Locked = ParseDecimal(detail.FrozenBalance)
            });
        }

        return new ExchangeAccountInfo { CanTrade = true, Balances = balances };
    }

    public async Task<List<ExchangePosition>> GetPositionsAsync(string? symbol, CancellationToken cancellationToken)
    {
        var path = symbol is null
            ? "/api/v5/account/positions?instType=SWAP"
            : $"/api/v5/account/positions?instType=SWAP&instId={Uri.EscapeDataString(ToInstrument(symbol))}";

        var response = await SendAsync<OkxPositionData>(HttpMethod.Get, path, null, cancellationToken);
        EnsureSuccess(response, "查询持仓");

        // 账户里手动开的币本位 / USDC 本位永续不归本应用管：它们的面值是美元张，按币数换算会得到错误的持仓数量
        var held = response.Data
            .Where(data => DerivativeContractNames.IsOkxLinearSwap(data.InstrumentId) && ParseDecimal(data.Position) != 0)
            .ToList();
        if (held.Count == 0)
            return [];

        var instruments = await GetInstrumentsAsync(cancellationToken);
        return
        [
            .. held.Select(data =>
            {
                // 净持仓模式（posSide=net）用正负表达多空；方向字段仍写 BOTH，与应用"单向持仓"的语义一致。
                // pos 是张数，按面值折回币数，与币安的持仓数量同口径
                var quantity = ParseDecimal(data.Position) * CoinsPerContract(Find(instruments, data.InstrumentId));
                return new ExchangePosition
                {
                    Symbol = FromInstrument(data.InstrumentId),
                    PositionSide = "BOTH",
                    PositionAmt = quantity,
                    EntryPrice = ParseDecimal(data.AveragePrice),
                    MarkPrice = ParseDecimal(data.MarkPrice),
                    UnRealizedProfit = ParseDecimal(data.UnrealizedPnl),
                    Leverage = ParseDecimal(data.Leverage),
                    MarginType = string.Equals(data.MarginMode, "isolated", StringComparison.OrdinalIgnoreCase)
                        ? "isolated"
                        : "cross",
                    MaxQty = Math.Abs(quantity),
                    // 净持仓模式下 liqPx 可能为空：缺失按 0 处理，调用方据此跳过强平距离计算
                    LiquidationPrice = ParseDecimal(data.LiquidationPrice)
                };
            })
        ];
    }

    public async Task SetLeverageAsync(string symbol, int leverage, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new
        {
            instId = ToInstrument(symbol),
            lever = leverage.ToString(CultureInfo.InvariantCulture),
            // 逐仓：与"强平价可计算"这一前提一致；全仓下 liqPx 常为空
            mgnMode = "isolated"
        });

        var response = await SendAsync<OkxLeverageData>(HttpMethod.Post, "/api/v5/account/set-leverage", body, cancellationToken);
        EnsureSuccess(response, "设置杠杆");
    }

    // ---------- 下单与查单 ----------

    /// <summary>
    /// 下单。<paramref name="quantity"/> 是币数，内部换算成张数；限价与条件单触发价按合约的价格步长取整
    /// （价格不是步长整数倍时 OKX 会拒单）；止损 / 止盈条件单走独立的 algo 接口。
    /// </summary>
    public async Task<OkxOrderResult> PlaceOrderAsync(
        string symbol,
        OrderSide side,
        OrderType type,
        decimal quantity,
        decimal? price,
        string? clientOrderId,
        bool reduceOnly,
        decimal? stopPrice,
        CancellationToken cancellationToken)
    {
        var instrumentId = ToInstrument(symbol);
        var instrument = Find(await GetInstrumentsAsync(cancellationToken), instrumentId);
        var contracts = ToContracts(instrument, quantity);

        // 折算后不足下限时明确拒绝，而不是发一张 sz=0 或低于 minSz 的单让交易所报晦涩的错。
        // 减仓单只要求不小于一个步长：平残余持仓不能被「最小下单量」挡住（减少敞口的动作不拦）
        var minimumContracts = reduceOnly ? instrument.LotSize : Math.Max(instrument.MinSize, instrument.LotSize);
        if (contracts < minimumContracts)
        {
            throw new FriendlyException(
                $"{FromInstrument(instrumentId)} 下单数量 {quantity} 低于 OKX 的最小下单量" +
                $"（{minimumContracts} 张 = {minimumContracts * CoinsPerContract(instrument)} 币，下单步长 {instrument.LotSize} 张）");
        }

        if (type is OrderType.StopMarket or OrderType.TakeProfitMarket)
        {
            return await PlaceAlgoOrderAsync(
                instrumentId, side, type, contracts, RoundToTick(instrument, stopPrice), clientOrderId, reduceOnly, cancellationToken);
        }

        var body = BuildOrderBody(
            instrumentId, side, type, contracts, RoundToTick(instrument, price), clientOrderId, reduceOnly);
        var response = await SendAsync<OkxOrderAck>(HttpMethod.Post, "/api/v5/trade/order", body, cancellationToken);
        var ack = EnsureAccepted(response, "下单");
        return new OkxOrderResult(ack.OrderId);
    }

    /// <summary>
    /// 构造常规单（市价 / 限价 / post_only）请求体。<paramref name="contracts"/> 已是张数。
    /// 止损 / 止盈**不走这个接口**：它们是 <c>order-algo</c>，见 <see cref="BuildAlgoOrderBody"/>。
    /// 本地校验失败一律抛无内层异常的 <see cref="FriendlyException"/>：订单尚未发出，是明确的拒绝；
    /// 抛其它异常类型会被执行链当成「结果未知」而冻结交易对。
    /// </summary>
    internal static string BuildOrderBody(
        string instrumentId, OrderSide side, OrderType type, decimal contracts,
        decimal? price, string? clientOrderId, bool reduceOnly)
    {
        var body = new Dictionary<string, object>
        {
            ["instId"] = instrumentId,
            ["tdMode"] = "isolated",
            ["side"] = side == OrderSide.Buy ? "buy" : "sell",
            ["posSide"] = "net",
            ["ordType"] = type switch
            {
                OrderType.Market => "market",
                OrderType.Limit => "limit",
                // PostOnlyLimit：OKX 用 ordType=post_only；价格穿越盘口时订单被系统立即撤销（cancelSource=31），
                // 不是返回错误码，由 OkxExchangeClient 回查后映射成 PostOnlyWouldTakeException
                OrderType.PostOnlyLimit => "post_only",
                // 追踪止损在 OKX 是 move_stop，语义与币安的 TRAILING_STOP_MARKET 不同；v1 不支持
                OrderType.TrailingStopMarket => throw new FriendlyException("OKX 适配器不支持追踪止损（见 docs/trading.md 第九节）"),
                _ => throw new FriendlyException($"OKX 适配器只支持合约，不支持订单类型 {type}")
            },
            ["sz"] = FormatSize(contracts)
        };

        if (type is OrderType.Limit or OrderType.PostOnlyLimit)
        {
            if (price is not > 0)
                throw new FriendlyException($"限价单缺少价格: {instrumentId}");

            body["px"] = price.Value.ToString(CultureInfo.InvariantCulture);
        }

        // 文档类型是 Boolean：与 algo 接口一样发 JSON 布尔
        if (reduceOnly)
            body["reduceOnly"] = true;

        if (!string.IsNullOrEmpty(clientOrderId))
            body["clOrdId"] = clientOrderId;

        return JsonSerializer.Serialize(body);
    }

    /// <summary>
    /// 查单（币数口径）。订单 ID 为负数表示条件单（algo），见 <see cref="OkxOrderResult"/>。
    /// </summary>
    public Task<OkxOrderDetails> GetOrderAsync(string symbol, string orderId, CancellationToken cancellationToken) =>
        orderId.StartsWith('-')
            ? GetAlgoOrderAsync(orderId[1..], cancellationToken)
            : GetPlainOrderAsync(ToInstrument(symbol), orderId, cancellationToken);

    private async Task<OkxOrderDetails> GetPlainOrderAsync(string instrumentId, string orderId, CancellationToken cancellationToken)
    {
        var path = $"/api/v5/trade/order?instId={Uri.EscapeDataString(instrumentId)}&ordId={Uri.EscapeDataString(orderId)}";
        var response = await SendAsync<OkxOrderDetails>(HttpMethod.Get, path, null, cancellationToken);
        EnsureSuccess(response, "查询订单");
        var details = response.Data.FirstOrDefault()
                      ?? throw new InvalidOperationException($"OKX 查不到订单 {orderId}");
        return WithCoinQuantities(details, await GetInstrumentsAsync(cancellationToken));
    }

    /// <summary>
    /// 按客户订单 ID 查单。查不到时**抛异常**而不是返回 null：契约要求调用方按"状态未知"处理，
    /// 查不到不能证明没下成。只覆盖常规单——条件单的唯一入口是 <see cref="GetOrderAsync"/> 的负数 ID。
    /// </summary>
    public async Task<OkxOrderDetails> GetOrderByClientOrderIdAsync(string symbol, string clientOrderId, CancellationToken cancellationToken)
    {
        var path = $"/api/v5/trade/order?instId={Uri.EscapeDataString(ToInstrument(symbol))}" +
                   $"&clOrdId={Uri.EscapeDataString(clientOrderId)}";
        var response = await SendAsync<OkxOrderDetails>(HttpMethod.Get, path, null, cancellationToken);

        // 51603 = 订单不存在：明确抛错（与"查询失败"同属状态未知，但原因不同）
        if (response.Code == "51603")
        {
            throw new OkxApiException(response.Code, $"OKX 查不到该客户订单 ID（{clientOrderId}），下单结果未知");
        }

        EnsureSuccess(response, "按客户订单 ID 查询订单");
        var details = response.Data.FirstOrDefault()
                      ?? throw new InvalidOperationException($"OKX 查不到客户订单 ID {clientOrderId}");
        return WithCoinQuantities(details, await GetInstrumentsAsync(cancellationToken));
    }

    /// <summary>撤单。撤单成功不回订单详情，回查一次以拿到状态（与币安"撤单返回订单体"的口径对齐）。</summary>
    public async Task<OkxOrderDetails> CancelOrderAsync(string symbol, string orderId, CancellationToken cancellationToken)
    {
        if (orderId.StartsWith('-'))
            return await CancelAlgoOrderAsync(symbol, orderId[1..], cancellationToken);

        var body = JsonSerializer.Serialize(new { instId = ToInstrument(symbol), ordId = orderId });
        var response = await SendAsync<OkxOrderAck>(HttpMethod.Post, "/api/v5/trade/cancel-order", body, cancellationToken);
        EnsureAccepted(response, "撤单");

        return await GetOrderAsync(symbol, orderId, cancellationToken);
    }

    /// <summary>当前全部挂单：常规挂单 + 条件单（algo 单独一套接口，不合并就看不到保护单）。</summary>
    public async Task<List<OkxOrderDetails>> GetOpenOrdersAsync(string? symbol, CancellationToken cancellationToken)
    {
        var instrumentFilter = symbol is null ? string.Empty : $"&instId={Uri.EscapeDataString(ToInstrument(symbol))}";
        var response = await SendAsync<OkxOrderDetails>(
            HttpMethod.Get, $"/api/v5/trade/orders-pending?instType=SWAP{instrumentFilter}", null, cancellationToken);
        EnsureSuccess(response, "查询挂单");

        var algoOrders = await GetOpenAlgoOrdersAsync(instrumentFilter, cancellationToken);
        var instruments = await GetInstrumentsAsync(cancellationToken);
        return
        [
            .. response.Data.Concat(algoOrders)
                .Where(order => DerivativeContractNames.IsOkxLinearSwap(order.InstrumentId))
                .Select(order => WithCoinQuantities(order, instruments))
        ];
    }

    // ---------- HTTP 与错误 ----------

    private async Task<OkxResponse<TData>> SendAsync<TData>(
        HttpMethod method, string path, string? body, CancellationToken cancellationToken)
    {
        using var httpClient = httpClientFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        // 签名覆盖 method + path(含 query) + body，三者必须与实际发送完全一致
        await authService.AddAuthHeadersAsync(request, path, body ?? string.Empty, cancellationToken);

        using var response = await httpClient.SendAsync(request, cancellationToken);
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // 401/403 等是鉴权或权限问题，仍按业务错误解析出 code（OKX 的 401 也带 code）
            logger.LogWarning("OKX 请求失败: {Method} {Path} HTTP {StatusCode} {Payload}",
                method, path, (int)response.StatusCode, payload);
            var (code, errorMessage) = ReadError(payload);
            var message = $"OKX 请求失败（HTTP {(int)response.StatusCode}）：{errorMessage}";

            // 服务端故障 / 超时：请求可能已经落地，必须按传输故障抛出，让调用方走"回查再决定"的路径
            // （与币安适配器同口径）；其余状态码（鉴权、限频、参数）是明确的拒绝。
            // 状态码是 4xx 但业务码说明「结果未知」的同样按传输故障处理
            if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout
                || OutcomeUnknownCodes.Contains(code))
            {
                throw new HttpRequestException(message, null, response.StatusCode);
            }

            throw new OkxApiException(((int)response.StatusCode).ToString(CultureInfo.InvariantCulture), message);
        }

        var parsed = JsonSerializer.Deserialize<OkxResponse<TData>>(payload, JsonOptions)
                     ?? throw new InvalidOperationException($"OKX 响应无法解析: {path}");
        return parsed;
    }

    /// <summary>从非 2xx 的响应体取出业务码与说明；响应体不是 JSON（网关页等）时码为空、说明取前 200 个字符。</summary>
    private static (string Code, string Message) ReadError(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var code = root.TryGetProperty("code", out var codeElement) ? codeElement.GetString() ?? string.Empty : string.Empty;
            var message = root.TryGetProperty("msg", out var messageElement) ? messageElement.GetString() ?? payload : payload;
            return (code, message);
        }
        catch (JsonException)
        {
            return (string.Empty, payload.Length > 200 ? payload[..200] : payload);
        }
    }

    private static void EnsureSuccess<TData>(OkxResponse<TData> response, string action)
    {
        if (response.Code != "0")
            throw Rejection(response.Code, $"OKX {action}失败（{response.Code}）：{response.Message}");
    }

    /// <summary>
    /// 校验写请求（下单 / 撤单 / 挂条件单 / 撤条件单）的回执：逐单 <c>sCode</c> 与外层 <c>code</c> 任一非 "0" 都是拒绝，
    /// 先看逐单码（它比外层码更具体）。<c>code</c> 为 "0" 却没有 data 属协议异常，按"状态未知"抛非拒绝异常。
    /// </summary>
    private static OkxOrderAck EnsureAccepted(OkxResponse<OkxOrderAck> response, string action)
    {
        var ack = response.Data.FirstOrDefault();
        if (ack?.StatusCode is not null and not "0")
            throw Rejection(ack.StatusCode, $"OKX {action}失败（{ack.StatusCode}）：{ack.StatusMessage}");

        EnsureSuccess(response, action);
        return ack ?? throw new InvalidOperationException($"OKX {action}响应缺少 data");
    }

    /// <summary>
    /// 业务拒绝与「结果未知」的分界：超时 / 系统繁忙类的码不代表请求没有落地，按传输故障抛出（带上码和说明），
    /// 让执行链回查订单再决定；其余是明确的拒绝（<see cref="OkxApiException"/>，无内层异常）。
    /// </summary>
    private static Exception Rejection(string code, string message) =>
        OutcomeUnknownCodes.Contains(code)
            ? new HttpRequestException(message)
            : new OkxApiException(code, message);

    /// <summary>张数 → 请求里的 <c>sz</c> 文本。</summary>
    private static string FormatSize(decimal contracts) => contracts.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// OKX 的数值是文本，用 <see cref="NumberStyles.Float"/> 同时接受科学计数法。
    /// 缺失或空串按 0（净持仓模式下强平价缺失是有意行为）；格式非法必须抛出，不能静默当成 0 参与资金计算。
    /// </summary>
    private static decimal ParseDecimal(string? text) =>
        string.IsNullOrWhiteSpace(text) ? 0m
        : decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new FriendlyException($"OKX 返回了无法解析的数值「{text}」");
}
