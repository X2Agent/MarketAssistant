using MarketAssistant.Applications.AlertCenter.Channels;
using MarketAssistant.Applications.Settings;
using MarketAssistant.DataProviders.Polymarket;
using MarketAssistant.Infrastructure.Http;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using System.Net;
using System.Threading.RateLimiting;

namespace MarketAssistant.Services;

/// <summary>
/// App.Services 业务服务注册扩展中的命名 HttpClient 部分：各客户端的基址、超时与弹性策略集中在此，
/// 与注册根拆开是为了让两边都保持在文件规模护栏之内。
/// </summary>
public static partial class BusinessServiceCollectionExtensions
{
    // ─────────────────────────────────────────────────────────────────────────
    // 命名 HttpClient（公开别名便于单元测试与外部宿主复用）
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 注册 Binance / CoinGecko / Cls 等命名 HttpClient，含标准弹性策略。
    /// </summary>
    public static IServiceCollection AddNamedMarketHttpClients(this IServiceCollection services) =>
        AddHttpClientsCore(services);

    private static IServiceCollection AddHttpClientsCore(IServiceCollection services)
    {
        services.AddHttpClient("Binance", client =>
        {
            client.BaseAddress = new Uri("https://api.binance.com");
            client.Timeout = TimeSpan.FromSeconds(30);
        }).AddStandardResilienceHandler(options =>
        {
            // 币安 REST API 限流：IP 维度 6000 weight/min，单连接并发过高易触发 429。
            // 桌面端场景下限制并发请求数即可，配合标准重试/熔断策略。
            ConfigureBinanceRateLimiter(options);
        });

        // 现货公共行情只读主机：与 api.binance.com 的行情响应一致，但不受地区限制（后者在部分出口 IP 返回 451）。
        // 签名交易、账户与时间同步仍走上面的 Binance 客户端。
        services.AddHttpClient("BinanceMarketData", client =>
        {
            client.BaseAddress = new Uri("https://data-api.binance.vision");
            client.Timeout = TimeSpan.FromSeconds(30);
        }).AddStandardResilienceHandler(options =>
        {
            ConfigureBinanceRateLimiter(options);
        });

        services.AddHttpClient("BinanceFutures", client =>
        {
            client.BaseAddress = new Uri("https://fapi.binance.com");
            client.Timeout = TimeSpan.FromSeconds(30);
        }).AddStandardResilienceHandler(options =>
        {
            ConfigureBinanceRateLimiter(options);
        });

        // 合约 Testnet（demo-fapi.binance.com）—— 与现货 Testnet 完全独立，需单独 API Key
        services.AddHttpClient("BinanceFuturesTestnet", client =>
        {
            client.BaseAddress = new Uri("https://demo-fapi.binance.com");
            client.Timeout = TimeSpan.FromSeconds(30);
        }).AddStandardResilienceHandler(options =>
        {
            ConfigureBinanceRateLimiter(options);
        });

        // 现货 Demo（demo-api.binance.com）—— 使用实盘账户的虚拟余额，需在 binance.com 申请 Demo API Key
        services.AddHttpClient("BinanceSpotDemo", client =>
        {
            client.BaseAddress = new Uri("https://demo-api.binance.com");
            client.Timeout = TimeSpan.FromSeconds(30);
        }).AddStandardResilienceHandler(options =>
        {
            ConfigureBinanceRateLimiter(options);
        });

        // CoinGecko API Key 通过 DelegatingHandler 注入，避免 DataProviders 反向依赖 App.Services
        services.AddTransient<CoinGeckoApiKeyHandler>();

        services.AddHttpClient("CoinGecko", client =>
        {
            client.BaseAddress = new Uri("https://api.coingecko.com/api/v3/");
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        })
        .AddHttpMessageHandler<CoinGeckoApiKeyHandler>()
        .AddStandardResilienceHandler();

        services.AddHttpClient("ZhiTu", client =>
        {
            client.BaseAddress = new Uri("https://api.zhituapi.com");
            client.Timeout = TimeSpan.FromSeconds(25);
        }).AddStandardResilienceHandler(options =>
        {
            // 智兔对不覆盖的标的返回 503（"redis history miss"）与 404 语义相同——是「没有数据」而非瞬时抖动。
            // 默认 3 次指数退避（1s/3s/7s）会把一次确定失败放大成 15 秒等待，故只重试 1 次且用固定短退避：
            // 真实网络抖动仍有一次补救，确定失败约 1.3 秒内交给兜底数据源（新浪）。
            options.Retry.MaxRetryAttempts = 1;
            options.Retry.BackoffType = DelayBackoffType.Constant;
            options.Retry.UseJitter = false;
            options.Retry.Delay = TimeSpan.FromMilliseconds(500);
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
            // 总超时必须覆盖一次完整尝试 + 退避 + 重试尝试
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(25);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(25);
        });

        services.AddHttpClient("Cls", client =>
        {
            client.BaseAddress = new Uri("https://x-quote.cls.cn");
            client.Timeout = TimeSpan.FromSeconds(10);
        }).AddStandardResilienceHandler();

        // 东方财富搜索接口（新闻搜索等，返回 JSONP）
        services.AddHttpClient("EastMoneySearch", client =>
        {
            client.BaseAddress = new Uri("https://search-api-web.eastmoney.com/");
            client.Timeout = TimeSpan.FromSeconds(10);
        }).AddStandardResilienceHandler();

        // 飞书自定义机器人（告警推送）：地址由用户配置，无 BaseAddress；
        // 短超时 + 重试一次，避免告警主链被外部服务拖住
        services.AddHttpClient(FeishuWebhookClient.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }).AddStandardResilienceHandler(options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(5);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(12);
            options.Retry.MaxRetryAttempts = 1;
        });

        // 新浪财经资金流接口（热门股票资金流排行）
        // 原 push2.eastmoney.com 端点在部分网络环境下 TLS 重协商被中断，改用新浪接口
        services.AddHttpClient("SinaFinance", client =>
        {
            client.BaseAddress = new Uri("https://vip.stock.finance.sina.com.cn");
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Referrer = new Uri("https://vip.stock.finance.sina.com.cn/");
        }).AddStandardResilienceHandler();

        // 新浪指数简版行情（顶栏行情条 A 股三大指数）
        // hq.sinajs.cn 强制校验 Referer，缺失返回 403；响应为 GBK 编码（客户端侧解码）
        services.AddHttpClient("SinaHq", client =>
        {
            client.BaseAddress = new Uri("https://hq.sinajs.cn");
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Referrer = new Uri("https://finance.sina.com.cn/");
        }).AddStandardResilienceHandler();

        // 新浪 K 线历史（智兔不覆盖基金/ETF 时的 A 股 K 线兜底数据源）
        // quotes.sina.cn 实测无需 Referer、无限流；datalen 上限 1900 由 SinaKLineClient 钳制
        services.AddHttpClient("SinaKLine", client =>
        {
            client.BaseAddress = new Uri("https://quotes.sina.cn");
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.Referrer = new Uri("https://finance.sina.com.cn/");
        }).AddStandardResilienceHandler();

        // alternative.me 恐惧贪婪指数（顶栏行情条 Crypto 市场情绪指标，免费无需 Key）
        services.AddHttpClient("AlternativeMe", client =>
        {
            client.BaseAddress = new Uri("https://api.alternative.me/");
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler();

        // Polymarket 公共只读 API：Gamma 负责事件/市场，CLOB 负责盘口，Data API v2 负责概率历史与结算。
        services.AddHttpClient(PolymarketClient.GammaClientName, client =>
        {
            client.BaseAddress = new Uri("https://gamma-api.polymarket.com");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler();

        services.AddHttpClient(PolymarketClient.ClobClientName, client =>
        {
            client.BaseAddress = new Uri("https://clob.polymarket.com");
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler();

        services.AddHttpClient(PolymarketClient.DataClientName, client =>
        {
            client.BaseAddress = new Uri("https://data-api.polymarket.com");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler();

        // OKX v5 与 Hyperliquid /info 公共行情（免 Key）：跨场所永续合约汇总的数据源。
        // OKX 用官方文档指定的 REST 域名 openapi.okx.com（仅国际站账号可用；美国/澳洲站是 us.okx.com，欧盟站是 eea.okx.com，当前未支持）。
        services.AddHttpClient("Okx", client =>
        {
            client.BaseAddress = new Uri("https://openapi.okx.com/");
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler();

        services.AddHttpClient("Hyperliquid", client =>
        {
            client.BaseAddress = new Uri("https://api.hyperliquid.xyz/");
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler();

        // OKX v5 交易（余额 / 持仓 / 下单 / 查单）：带签名，模拟盘靠请求头区分，域名与实盘相同。
        // 必须与上面的公共行情客户端分开注册：同名重复注册会叠两层弹性管道，而下单 / 撤单 / 设杠杆是非幂等写请求，
        // 超时后只能按 clOrdId 回查，不能被管道自动重发（重发会让同一笔单落地两次）；读请求仍可安全重试。
        services.AddHttpClient("OkxTrading", client =>
        {
            client.BaseAddress = new Uri("https://openapi.okx.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }).AddStandardResilienceHandler(options => options.Retry.DisableForUnsafeHttpMethods());

        // Hyperliquid 交易（主网与测试网共用）：SDK 用绝对地址发请求，这里只负责超时与重试策略。
        // 与上面的公共行情客户端分开注册，理由同 OkxTrading：下单 / 撤单 / 设杠杆是非幂等写请求，
        // 而 SDK 的所有请求（含只读查询）都是 POST——超时后只能按 cloid 回查，不能被弹性管道自动重发。
        services.AddHttpClient(HyperliquidSdk.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler(options => options.Retry.DisableForUnsafeHttpMethods());

        // 雪球选股 API（支持全部 38 个筛选指标，Cookie 跨请求共享）
        services.AddSingleton<CookieContainer>();
        services.AddHttpClient("Xueqiu", client =>
        {
            client.BaseAddress = new Uri("https://xueqiu.com");
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        })
        .ConfigurePrimaryHttpMessageHandler(sp => new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = sp.GetRequiredService<CookieContainer>()
        })
        .AddStandardResilienceHandler();

        // 虚拟币新闻 RSS 源（CoinTelegraph 等）
        services.AddHttpClient("CryptoNewsRss", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        }).AddStandardResilienceHandler();

        // 同花顺快讯接口
        services.AddHttpClient("AShareTelegram", client =>
        {
            client.BaseAddress = new Uri("https://news.10jqka.com.cn");
            client.Timeout = TimeSpan.FromSeconds(10);
        }).AddStandardResilienceHandler();

        // 虚拟币快讯接口（Odaily，唯一来源）
        services.AddHttpClient("CryptoTelegram", client =>
        {
            client.BaseAddress = new Uri("https://api.odaily.news");
            client.Timeout = TimeSpan.FromSeconds(10);
        }).AddStandardResilienceHandler();

        // Web3 链上数据：DexScreener（多链 DEX 行情，免费无 Key）与 GoPlus（安全审计/蜜罐检测，免费有限速）
        services.AddHttpClient("DexScreener", client =>
        {
            client.BaseAddress = new Uri("https://api.dexscreener.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }).AddStandardResilienceHandler();

        // GeckoTerminal（链上代币 K 线，免费无 Key）：限速见 ConfigureGeckoTerminalResilience
        services.AddHttpClient("GeckoTerminal", client =>
        {
            client.BaseAddress = new Uri("https://api.geckoterminal.com/api/v2/");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json;version=20230302");
        }).AddStandardResilienceHandler(ConfigureGeckoTerminalResilience);

        services.AddHttpClient("GoPlus", client =>
        {
            client.BaseAddress = new Uri("https://api.gopluslabs.io/");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }).AddStandardResilienceHandler();

        // DefiLlama（协议 TVL/手续费/DEX 量/稳定币，免费无 Key）：api.llama.fi 为基址，稳定币走 stablecoins.llama.fi 的绝对地址。
        // /protocols 响应约 10 MB，超时给足；标准弹性管线的单次尝试超时默认 10 秒，这里单独放宽到与客户端超时一致。
        services.AddHttpClient("DefiLlama", client =>
        {
            client.BaseAddress = new Uri("https://api.llama.fi/");
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        }).AddStandardResilienceHandler(options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(30);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(60);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(90);
        });

        // 监控地址余额（免 Key 公共服务）：EVM 的 publicnode 每条链一个主机，由客户端传绝对地址；
        // Solana 用官方公共 RPC（不接受批量请求）；BTC 用 Blockstream 的 Esplora 接口
        services.AddHttpClient("EvmRpc", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler();

        services.AddHttpClient("SolanaRpc", client =>
        {
            client.BaseAddress = new Uri("https://api.mainnet-beta.solana.com/");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler();

        services.AddHttpClient("Blockstream", client =>
        {
            client.BaseAddress = new Uri("https://blockstream.info/api/");
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler();

        // 汇率（open.er-api.com，免 Key，按日更新）：资产总览把美元资产折算成人民币基准
        services.AddHttpClient("ExchangeRate", client =>
        {
            client.BaseAddress = new Uri("https://open.er-api.com/");
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MarketAssistant/1.0");
        }).AddStandardResilienceHandler();

        services.AddHttpClient("GitHub", client =>
        {
            client.BaseAddress = new Uri(AppInfo.GitHubApiBaseUrl);
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(AppInfo.UserAgent);
            client.DefaultRequestHeaders.Accept.Add(
                new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        }).AddStandardResilienceHandler();

        // 专用于下载 Release 二进制文件的 HttpClient，不带 GitHub API 专用 Accept 头
        services.AddHttpClient("GitHubDownload", client =>
        {
            client.Timeout = TimeSpan.FromMinutes(10);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(AppInfo.UserAgent);
        });

        services.AddHttpClient("Ollama", client => client.Timeout = TimeSpan.FromMinutes(3))
            .AddResilienceHandler("retry", pipeline => pipeline.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 3,
                Delay = TimeSpan.FromSeconds(1),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true
            }));

        // OpenAI SDK 已提供请求重试；此客户端只负责匿名传输，避免叠加 HttpClient resilience 重试。
        services.AddHttpClient("AnonymousOpenAI", client =>
        {
            client.Timeout = TimeSpan.FromMinutes(3);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.DefaultRequestHeaders.UserAgent.ParseAdd(AppInfo.UserAgent);
        });

        return services;
    }

    /// <summary>
    /// 为 GeckoTerminal 配置令牌桶限流并取消 429 重试。
    /// 实测免费额度远低于文档标称的 30 次/分：空闲后可连发 3–4 次，持续约 7–8 次/分，
    /// 故容量 3、每 8 秒补 1 个、排队上限 2；超出排队即被拒绝。429 的 Retry-After 恒为 0、重试只会放大限流，
    /// 由客户端转为友好提示。
    /// </summary>
    private static void ConfigureGeckoTerminalResilience(HttpStandardResilienceOptions options)
    {
        var limiter = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
        {
            TokenLimit = 3,
            TokensPerPeriod = 1,
            ReplenishmentPeriod = TimeSpan.FromSeconds(8),
            QueueLimit = 2,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            AutoReplenishment = true
        });

        options.RateLimiter = new HttpRateLimiterStrategyOptions
        {
            RateLimiter = args => limiter.AcquireAsync(1, args.Context.CancellationToken)
        };
        options.Retry.ShouldHandle = args => ValueTask.FromResult(
            args.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests
            && HttpClientResiliencePredicates.IsTransient(args.Outcome));
    }

    /// <summary>
    /// 为币安 HttpClient 配置并发限流：最多 10 个并发请求，排队上限 50。
    /// 币安 REST API 限流为 IP 维度 6000 weight/min，桌面端控制并发即可避免触发 429。
    /// </summary>
    private static void ConfigureBinanceRateLimiter(HttpStandardResilienceOptions options)
    {
        options.Retry.DisableForUnsafeHttpMethods();
        var limiter = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = 10,
            QueueLimit = 50,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });

        options.RateLimiter = new HttpRateLimiterStrategyOptions
        {
            RateLimiter = args => limiter.AcquireAsync(1, args.Context.CancellationToken)
        };
    }
}
