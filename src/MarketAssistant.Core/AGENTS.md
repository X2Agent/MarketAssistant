# MarketAssistant.Core — AGENTS.md

共享基础层，提供全局枚举、跨模块基础类型、异常与错误映射、代码归一与通用提取工具。**零项目依赖**（仅 `Microsoft.Extensions.Logging.Abstractions`），不要引用任何 UI、AI、HTTP 或业务项目。

## 关键类型

- `MarketType`：`AShare`、`Crypto`、`Prediction`，是多市场 Keyed Services 的 key，贯穿架构。
- `FriendlyException`：消息会直接展示给用户，不要用它包装非用户可见的内部错误。
- `ErrorMessageMapper`：`GetUserFriendlyMessage(Exception)` 生成面向用户的文案；`TryGetProviderErrorMessage` 只对 LLM 供应商异常（按类型名识别 `ClientResultException`）给出可读文案，调用方需保留其他异常的原始 `Message`。
- `StockSymbolConverter` / `CryptoSymbolConverter`：不同 API 的代码格式转换。`CryptoSymbolConverter.ToBinanceFormat` 对含 `:` 的输入（链上代币键 `{链}:{地址}`）**抛 `FriendlyException`**——未点名的交易、风控、持仓、策略路径因此默认拒绝链上代币，而不是拼出错误交易对；链上资产身份解析在 `DataProviders` 的 `CryptoAssetRef`（Core 不依赖 `ChainRegistry`），不要在这里另加解析分支。
- `LlmJsonExtractor`：LLM 返回文本的 JSON 稳健提取与反序列化（直接解析 → 剥离 Markdown 围栏 → `Utf8JsonReader` 精确定位）。新增消费方优先复用它，不另写 JSON 截取。
- `DateKeys`：按本地日期语义生成缓存/持久化键，业务侧日期键统一走这里，避免各处时区口径漂移。
- `Infrastructure/Core/` 放通用类型与映射，`Infrastructure/Extensions/` 放扩展方法，`Prediction/` 放预测市场只读模型（命名空间 `MarketAssistant.Prediction`）。

## 编码约定

- 只放可在全项目复用、无 IO、无框架依赖的基础类型；一次性业务逻辑留在所属项目。
- 新增类型放入对应命名空间目录，命名空间按目录拼接而非项目名。
- `MarketType` 新增值时，各消费项目的市场模块注册规则见 [`docs/architecture.md`](../../docs/architecture.md) 第三节与根 `AGENTS.md`。
- 避免引入重量级 NuGet 包，保持 Core 轻量、可被所有项目直接引用。
- 构建与测试命令见根 [`AGENTS.md`](../../AGENTS.md)。
