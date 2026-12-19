# MarketAssistant.DataProviders — AGENTS.md

外部数据提供者层：封装币安、OKX、Hyperliquid、CoinGecko、A 股、Web3/链上等外部 HTTP 客户端。仅依赖 `Core`，不依赖 `Agents` 或业务层；业务编排在 `App.Services`。目录按数据源组织（`AShare/`、`Derivatives/`、`Web3/`、`Polymarket/`，Binance/CoinGecko 客户端在项目根），新增文件按此归属，不再维护逐文件目录树。

## 网络与客户端

- 所有外部 HTTP 调用走**命名 HttpClient**（如 `CreateClient("Binance")`），基址、超时、弹性策略由 `App.Services/Services/BusinessServiceCollectionExtensions.HttpClients.cs` 注册；客户端不要自建 `HttpClient` 或手写 retry。WebSocket 客户端负责断线后的重连与恢复。
- 密钥由上层注入，**禁止硬编码**；客户端不感知设置服务。客户端只把网络/协议错误包装为可读的 `FriendlyException`（或保留传输异常形状供交易链判定），不在客户端做业务降级；取消必须照常传播。
- 外部响应模型默认留在本层；成为跨模块工具契约的一部分时再评估是否上移。A 股的泛型反序列化方法统一处理字符集、JSONP、字符串数值、`null` 与 `--` 占位，Tool/业务层不得绕过本层自己 `GetStringAsync` 后手解析。
- 以下约定来自实测，**字段名/类型写错通常不报错而是静默失效**；改端点或新增字段前先用真实响应核对，不凭文档猜。

## 外部 API 要点

| 服务 | 必须保持的行为 |
|---|---|
| **Binance** | 三个命名客户端分工：`BinanceMarketData`（现货公共行情 → `data-api.binance.vision`）、`BinanceFutures`（合约 → `fapi.binance.com`）、`Binance`（签名交易/账户/时间同步 → `api.binance.com`）。现货公共行情与 WebSocket（`data-stream.binance.vision`）**必须走只读行情主机/命名客户端 `"BinanceMarketData"`**，不能回退到签名客户端 `"Binance"`：受限出口会返回 451，导致行情、盘口、K 线与选币求交整体不可用。`BinanceMarketDataService.SpotClientName` 是私有实现细节，不要在外部引用。 |
| **OKX** | 基址 `https://openapi.okx.com/`。错误走 HTTP 200 + `code` 字段：合约不存在 `51001` → `null`，其余业务错误抛出，不能与“没有该合约”混淆。`instruments` / `open-interest` / `mark-price` 可一次取全市场；`funding-rate` 只接受单个 `instId`，传 `instType=SWAP` 不带 `instId` 会 400。`funding-rate-history` 每页最多 100 条、**最新在前**，用 `after` 向更早翻页并本地过滤窗口。周期取 `nextFundingTime − fundingTime`，`fundingRate` 是下一次结算预测值。数量单位是**张**（一张 = `ctVal × ctMult` 个币，`lotSz` 是张数步长），换算只在交易客户端边界做；合约名不带千倍前缀；批量接口只认 `-USDT-SWAP`（排除 `-USD-SWAP`/`-USDC-SWAP`）。 |
| **Hyperliquid** | `HyperliquidClient` 以 `POST info {"type":"metaAndAssetCtxs"}` 取整张合约表（整表短时缓存，不逐币请求），`isDelisted=true` 的合约不进入结果；`funding` 是**每小时**费率，`openInterest` 按币数 × `markPx` 折算名义值；千倍合约名带 `k` 前缀；`fundingHistory` 的 `coin` 必须是行情表里存在的名字，未知返回 500。限速按 IP 加权。 |
| **CoinGecko / AlternativeMe** | CoinGecko 免费版约 24 req/min，限流内置在 `CoinGeckoApiService`；选币候选固定拉 250 条并带多日涨跌幅，稳定币判定在业务层。AlternativeMe 仅提供恐惧贪婪指数，不承担行情。 |
| **DexScreener** | **价格必须来自显式选定的池**：`token-pairs/v1` 选池（只认 `baseToken.address == 目标代币`），再按池地址经 `latest/dex/pairs/{链}/{池,池}` 取价；`tokens/v1/{链}/{地址}` 每币只回一个交易对且不保证是最大池，且超过 30 个地址时静默返回 `[]`。搜索接口结果跨链混排、夹带同名山寨，空结果只能当“无数据”。Curve 类池的 `pairAddress` 是复合串。 |
| **GeckoTerminal** | 用于链上交易对 OHLCV；请求必须带 `Accept: application/json;version=20230302` 与 `token=` 参数确保价格对应目标代币。实际限速远低于标称，`TokenBucketRateLimiter`（容量 3、每 8 秒补 1、排队上限 2）与“429 不重试”注册在宿主 `HttpClients.cs`；429 抛 `FriendlyException`，404（池未收录）返回空列表，二者必须可区分。只有日线与小时/分钟线，周线/月线由上层从日线聚合；返回**最新在前**，客户端转升序；数值可能是科学计数法。网络名经 `ChainRegistry` 转换。 |
| **GoPlus** | EVM 与 Solana 端点响应结构不同，分别建模映射，不要合并字段。标志位是字符串，**缺失表示未知，只有明确的 `"0"` 才是无风险**；`owner_address` 为空串才表示无所有者；`is_in_cex` 与 `fake_token` 是对象；Solana 的 `trusted_token` 是数字、标志位是字符串。持仓集中度字段（`owner_percent` / `creator_percent` / `holders` / `lp_holders`）只是数据，不改变风险等级判定；可信代币豁免与风险判定在 `App.Services/CryptoOnChainTools`。限流很严（如 `code=4029`），失败必须向外抛出，不能当作“无风险”。 |
| **DefiLlama** | `api.llama.fi`，缓存 30/10 分钟。`/summary/*` 与 `/overview/*` 必须带 `excludeTotalDataChart=true&excludeTotalDataChartBreakdown=true`；协议不存在时 `/summary/*` 返回 400，未收录链名 `/overview/{链}` 返回 500，两者视为“无该口径数据”并缓存，其余非 2xx 抛错且不缓存；链名先用 `/v2/chains` 解析。`/protocols` 的 `category` 含 `CEX`/`Chain`，不是协议；`parentProtocol` 按去掉前缀的父 slug 归并。`mcap`、`price` 为 `null` 表示无值，不当 0。 |
| **A 股** | 财联社（`Cls`）、智兔（`ZhiTu`，Token 由调用方注入，禁止硬编码）、新浪（`SinaHq` 五档，GBK + Referer；`SinaKLine` 历史 K 线）、东方财富搜索（JSONP）各自保留网关特性。智兔 K 线不覆盖基金/ETF，由新浪 K 线兜底；资金流接口时间字段是字符串，窗口参数必须成对且有限制。具体端点以客户端注释和白名单为准。 |
| **预测市场** | Polymarket 的三个公开主机分工固定（免 API Key）：Gamma 找事件/市场，CLOB 盘口按 outcome tokenId，Data API v2 取概率历史与结算。历史用 `start/end/bucket_seconds` 并按 `pagination.next_cursor` 取完，不能把第一页当完整窗口；结算 `condition` 逗号分隔最多 20 个。只读，不接钱包或订单。 |
| **钱包 RPC** | EVM 公共 RPC 一次批量取多链余额，单次最多约 300 条且**必须逐代币读 `decimals()`**（BSC 的 USDT/USDC 是 18 位）；TRON 复用 `EvmRpcClient` 的 TRON 端点，只查已确认存在的 USDT/USDC，不接受自选代币（无可靠的免费代币发现源）。Solana 公共 RPC 不接受批量，逐个取 `getTokenAccountsByOwner`（含 Token-2022），会包含垃圾空投币；BTC 走 Blockstream，`mempool.space` 超时不用。公共 RPC 会暴露 IP 与查询地址的对应关系，隐私说明由上层展示。 |

## 衍生品与链上口径

- **资金费率始终是“每个结算周期的费率”**：当期费率是下一次结算的预测值（Binance `lastFundingRate`、OKX `fundingRate`、Hyperliquid `funding`），不是已实现；横向比较必须折算年化（`费率 × 8760 ÷ 周期小时数`）。已结算历史走各自历史接口（Binance `fundingRate`、OKX `funding-rate-history`、Hyperliquid `fundingHistory`），累计时按每周期费率直接相加。
- **结算周期以场所字段为准，禁止假设 8 小时**：Binance 以 `fundingInfo.fundingIntervalHours` 为准，但该端点只列出调整过周期/费率的合约，其他退回 `nextFundingTime − 最近一次历史 fundingTime` 推算并取整到小时；推算值非正或历史为空时周期与年化置 `null`，不除零。OKX 取 `nextFundingTime − fundingTime`；Hyperliquid 固定每小时。`fundingInfo` 具体形态未在真实受限网络实测，首次接入时用真实响应核对字段与“未列出合约”的语义。
- **持仓量统一单边口径**：OKX 用 `oiUsd`（已是单边名义美元），Binance/Hyperliquid 用币数 × 标记价，不能混用张数或双边数量；合计只含有数据的场所，不代表全市场。
- **合约命名因场所而异**：Binance 低价币用 `1000{币}USDT`，Hyperliquid 用 `k{币}`，OKX 无千倍前缀；跨场所探测与比较用 `DerivativeContractNames.ToBaseSymbol` 归一（剥计价后缀、`k` 与 1000/10000/1000000 前缀，但不误剥 `KAS`/`KAVA` 这类本身以 K 开头的币），不要手写字符串截断。**Bybit 已彻底移除**（持续 403），不要重新加回；历史场所记录保持可识别。
- **已结算资金费与窗口**：OKX 历史翻页取到窗口起点后本地过滤，Hyperliquid 取回后本地过滤；`GetSettledFundingAsync` 等任何窗口取数失败必须抛出、不得缓存为“没有结算”，否则雷达战绩会把失败记成 `NoData`。
- **免费数据边界**：DefiLlama 的解锁日程/排放接口要付费（402），Coin Metrics 的活跃地址/MVRV 等社区数据未接入且部分指标 403，BTC 活跃地址另有 Blockchain.info；交易所净流入、巨鲸与机构持仓、SOPR 没有找到免费无 Key 源。提示词和工具不得承诺这些指标，接入前先确认署名与非商业条款。
- **A 股与链上容错**：A 股行情字段的字符串数值、`null`、`--` 统一在 `AShareJsonOptions` 容错；价格/成交量缺失不能当 0。链上数据没有的字段保持 `null`，不用 0 或占位值伪造。

## 链 ID、资产身份与清洗

- 所有 Web3 客户端入参**先经 `ChainRegistry.Normalize()`**，再拼 URL；未收录链小写透传（DexScreener 长尾链），GoPlus 需要数字链 ID 时用公开的 `ChainRegistry.ToGoPlusChainId`（私有 `ResolveGoPlusChainId` 不是外部能力），不支持的链明确抛错。新增链支持时在 `ChainRegistry` 的 `Chains` / `Aliases` / `GeckoTerminalNetworks` / `CoinGeckoPlatforms` / `DisplayNames` 登记；监控地址 EVM 余额还需在 `EvmRpcClient.Endpoints` 加主机。
- 资产身份的八条链与各源命名：

| 规范链名 | CoinGecko 平台 ID | DexScreener | GoPlus |
|---|---|---|---|
| ethereum | ethereum | ethereum | 1 |
| bsc | binance-smart-chain | bsc | 56 |
| polygon | polygon-pos | polygon | 137 |
| arbitrum | arbitrum-one | arbitrum | 42161 |
| optimism | optimistic-ethereum | optimism | 10 |
| avalanche | avalanche | avalanche | 43114 |
| base | base | base | 8453 |
| solana | solana | solana | 专用端点 |

- **链上代币只放行这八条主流链**；DexScreener 长尾链不进入资产身份。`CryptoAssetRef.Parse` 是唯一解析点：含 `:` 按 `{chain}:{address}` 校验并归一（EVM 地址小写，Solana 保持大小写），否则按币安交易对归一；非法输入抛 `FriendlyException`。`CryptoAssetRef` 在 `Web3/`。
- **BTC 与 TRON 是监控地址专用链，不进 `ChainRegistry`**：只在 `WalletAddress`、对应余额读取客户端与上层登记；资产页自选、行情与 AI 分析不支持这两条链上的代币。`WalletAddress.Parse` 是唯一校验点（TRON 用 Base58Check，RPC 地址取 `RpcAddress` 的 0x 形式）。
- **链上自报文本是不可信输入**（名称、符号、链接）：映射到模型时经 `UntrustedText.Sanitize` / `UntrustedTextConverter` 在入口清洗一次，下游不再重复处理，也不把原文直接拼进提示词。
- 构建与测试命令统一见根 [`AGENTS.md`](../../AGENTS.md)；新增或调整客户端时优先用 mock `HttpMessageHandler` 覆盖成功、空数据、业务错误与限流，不依赖真实网络。
