# MarketAssistant.Rag — AGENTS.md

独立的 RAG 基础能力项目：文档解析、文本清洗、分块、嵌入、向量检索、查询改写与重排。项目只依赖 `Core`、`Infrastructure`；Agent/Workflow/Tool、业务编排、UI 与市场服务都不在这里。

## 模块与扩展点

- 文档解析走统一抽象：`IMarkdownConverter`（PDF/DOCX 转 Markdown，由 `MarkdownConverterFactory` 选择）与 `IDocumentBlockReader`（按格式读取文档块，由 `DocumentBlockReaderFactory` 选择）。上层不要按文件后缀手写解析分支；解析器改动不要为单个样例过拟合。
- 摄取链路：文本清洗（`ITextCleaningService`）→ 分块（`ITextChunkingService`）→ 嵌入与写入（`IRagIngestionService`）→ 文档目录（`IRagDocumentCatalog`）。PDF/DOCX 解析依赖 `PdfPig`、`DocumentFormat.OpenXml`。
- 检索链路保持分层：`IRetrievalOrchestrator` 负责查询改写、召回、去重、重排的组合；`IRerankerService` 当前是面向金融语境的启发式实现。引入模型化重排必须同时说明成本、延迟与降级策略。
- 图像能力由 `IImageEmbeddingService`（`ClipImageEmbeddingService`）与 `IImageStorageService` 承担：CLIP ONNX 默认从 `AppContext.BaseDirectory/models/clip-image.onnx` 加载，可由环境变量 `CLIP_IMAGE_ONNX` 覆盖；Caption 客户端由 `IImageCaptionClientFactory` 延迟创建，未配置 AI 时为 `null`。

## 降级契约（关键，不得改回“更稳的”假降级）

- **图像嵌入失败必须抛 `InvalidOperationException`**（取消照常上抛），由调用方跳过这张图的图像向量、改用 Caption 文本召回。**禁止降级为哈希向量或零向量**：它们无语义，混入文本语义空间会污染检索。`GenerateAsync` 不得吞异常返回空向量。
- **Caption 不可用或生成失败返回占位符**，不阻断文档解析与索引：图像仍可被索引，后续靠文本召回。调用方不要把 Caption 失败升级为整份文档摄取失败。
- 文本向量或模型调用失败时同样不要用哈希/零向量兜底；可重试/降级的路径只限上层明确配置的模型回退。任何降级都不能让“检索失败”伪装成“没有相关文档”。
- 运行期提示词/配置缺失导致把图像向量降级为哈希的做法不得恢复；图像嵌入需要的 CLIP 模型缺失时按模型不可用处理，不改变向量空间语义。

## DI 与边界

- 注册入口：`Extensions/ServiceCollectionExtensions.cs` 的 `AddRagServices()`，只注册本项目的清洗、分块、转换、读取、图像嵌入/存储、检索与重排等自身服务。
- **宿主级依赖由上层提供**：`VectorStore`、`IEmbeddingFactory`、`IImageCaptionClientFactory`、`IRagDocumentCatalog` 在 `App.Services/Services/ServiceCollectionExtensions.cs` 注册；本层只按接口消费。新增 RAG 服务时在本层扩展方法注册，新增宿主能力时在 `App.Services` 注册，不要把业务注册散落到 UI。
- 只有与复杂算法、模型 I/O 或降级策略直接相关的代码才写简短注释；其余按根 `AGENTS.md` 的通用规范执行。构建与测试命令见根 [`AGENTS.md`](../../AGENTS.md)。
