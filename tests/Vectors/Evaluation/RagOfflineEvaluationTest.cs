using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Rag;
using MarketAssistant.Rag.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.VectorData;
using Moq;

namespace TestMarketAssistant.Vectors.Evaluation;

[TestClass]
[TestCategory("Evaluation")]
public class RagOfflineEvaluationTest
{
    private const string CollectionName = "offline";
    private const string Report = "fixture://maotai";
    private const string Peer = "fixture://peer";
    private const string Query = "贵州茅台 净利润";
    private const string PriceQuery = "贵州茅台 股价";
    private const string MissingSource = "fixture://weather";
    private const string MissingChunk = "forecast";

    private readonly Mock<IEmbeddingGenerator<string, Embedding<float>>> _generator = new();
    private readonly Mock<VectorStoreCollection<string, TextParagraph>> _collection = new();
    private readonly List<TextParagraph> _rows = [];
    private readonly RetrievalOrchestrator _retrieval;

    public RagOfflineEvaluationTest()
    {
        _generator.Setup(g => g.GenerateAsync(It.IsAny<IEnumerable<string>>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> queries, EmbeddingGenerationOptions? _, CancellationToken _) =>
                new GeneratedEmbeddings<Embedding<float>>(queries.Select(query => new Embedding<float>(
                    query.StartsWith(PriceQuery, StringComparison.Ordinal) ? new[] { 0f, 1f } : new[] { 1f, 0f }))));
        _collection.Setup(c => c.SearchAsync(It.IsAny<ReadOnlyMemory<float>>(), It.IsAny<int>(),
                It.IsAny<VectorSearchOptions<TextParagraph>>(), It.IsAny<CancellationToken>()))
            .Returns((ReadOnlyMemory<float> vector, int top, VectorSearchOptions<TextParagraph> _, CancellationToken _) =>
                SearchFixtureAsync(vector, top));
        _collection.Setup(c => c.DeleteAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<string> keys, CancellationToken _) => _rows.RemoveAll(row => keys.Contains(row.Key)));
        var store = new Mock<VectorStore>();
        store.Setup(s => s.GetCollection<string, TextParagraph>(CollectionName, null)).Returns(_collection.Object);
        _retrieval = new RetrievalOrchestrator(
            new QueryRewriteService(NullLogger<QueryRewriteService>.Instance),
            new RerankerService(NullLogger<RerankerService>.Instance),
            new ContextExpansionService(), store.Object, Mock.Of<IEmbeddingFactory>(f => f.Create() == _generator.Object),
            NullLogger<RetrievalOrchestrator>.Instance);
    }

    private async IAsyncEnumerable<VectorSearchResult<TextParagraph>> SearchFixtureAsync(ReadOnlyMemory<float> vector, int top)
    {
        foreach (var hit in _rows
            .Select(row => new VectorSearchResult<TextParagraph>(row, CosineDistance(vector.Span, row.TextEmbedding.Vector.Span)))
            .OrderBy(hit => hit.Score)
            .Take(top))
        {
            yield return hit;
        }
    }

    private void Seed()
    {
        // In vector order the peer wins; the production reranker must promote the exact text match.
        var rows = new (string Source, string Id, int Order, string Text, float[] Vector)[]
        {
            (Peer, "profit", 0, "同行企业 财务摘要", [1, 0]),
            (Report, "profit", 1, "贵州茅台 净利润 747亿", [1, 0.1f]),
            (Report, "price", 0, "贵州茅台 股价 1700元", [0, 1])
        };
        foreach (var (source, id, order, text, vector) in rows)
        {
            _rows.Add(new TextParagraph
            {
                Key = $"{source}/{id}",
                DocumentUri = source,
                ParagraphId = id,
                Order = order,
                Text = text,
                TextEmbedding = new(vector)
            });
        }
    }

    [TestMethod]
    public async Task RetrieveAsync_Reranking_SelectsExpectedSourceAndChunk()
    {
        Seed();
        var hit = Assert.ContainsSingle(await _retrieval.RetrieveAsync(Query, CollectionName, top: 1));
        Assert.AreEqual(Report, hit.Link);
        Assert.AreEqual("profit", hit.Name);
        Assert.Contains("747亿", hit.Value);
        Assert.Contains("1700元", hit.Value);
        Assert.DoesNotContain("同行企业", hit.Value);
    }

    [TestMethod]
    public async Task RetrieveAsync_EmptyCollection_ReturnsNoHits()
    {
        Assert.IsEmpty(await _retrieval.RetrieveAsync(Query, CollectionName));
    }

    [TestMethod]
    public async Task RetrieveAsync_Miss_DoesNotReturnExpectedSourceAndChunk()
    {
        Seed();
        var hits = await _retrieval.RetrieveAsync("天气预报", CollectionName, top: 1);
        Assert.IsNotEmpty(hits);
        Assert.IsFalse(hits.Any(hit => hit.Link == MissingSource && hit.Name == MissingChunk),
            "The deterministic fixture has no matching source/chunk for this query.");
    }

    [TestMethod]
    public async Task RetrieveAsync_EmptyEmbeddingBatch_ThrowsInsteadOfMiss()
    {
        _generator.Setup(g => g.GenerateAsync(It.IsAny<IEnumerable<string>>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeneratedEmbeddings<Embedding<float>>());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _retrieval.RetrieveAsync(Query, CollectionName));
    }

    [TestMethod]
    public async Task RetrieveAsync_IncompleteEmbeddingBatch_ThrowsInsteadOfMiss()
    {
        _generator.Setup(g => g.GenerateAsync(It.IsAny<IEnumerable<string>>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GeneratedEmbeddings<Embedding<float>>([new Embedding<float>(new float[] { 1, 0 })]));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _retrieval.RetrieveAsync("股票", CollectionName));
    }

    [TestMethod]
    public async Task RetrieveAsync_EmbeddingFailure_PropagatesInsteadOfMiss()
    {
        var error = new InvalidOperationException("offline embedding failure");
        _generator.Setup(g => g.GenerateAsync(It.IsAny<IEnumerable<string>>(), null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);
        Assert.AreSame(error, await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _retrieval.RetrieveAsync(Query, CollectionName)));
    }

    [TestMethod]
    public async Task RetrieveAsync_AllVectorSearchesFail_ThrowsInsteadOfMiss()
    {
        Seed();
        var failure = new InvalidOperationException("offline vector search failure");
        _collection.Setup(c => c.SearchAsync(It.IsAny<ReadOnlyMemory<float>>(), It.IsAny<int>(),
                It.IsAny<VectorSearchOptions<TextParagraph>>(), It.IsAny<CancellationToken>()))
            .Throws(failure);
        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => _retrieval.RetrieveAsync(Query, CollectionName));
        Assert.AreSame(failure, error.InnerException);
    }

    [TestMethod]
    public async Task RetrieveAsync_DeletedDocument_ExcludesAllChunksAndKeepsPeer()
    {
        Seed();
        var before = await _retrieval.RetrieveAsync(Query, CollectionName);
        Assert.HasCount(2, before.Where(hit => hit.Link == Report).ToArray());
        await _collection.Object.DeleteAsync([$"{Report}/profit", $"{Report}/price"]);
        var survivor = Assert.ContainsSingle(await _retrieval.RetrieveAsync(Query, CollectionName));
        Assert.AreEqual(Peer, survivor.Link);
        Assert.AreEqual("profit", survivor.Name);
        Assert.AreEqual("同行企业 财务摘要", survivor.Value);
    }

    /// <summary>确定性假嵌入：词袋符号哈希到 1024 维并归一化。相同文本必得相同向量。</summary>
    private static float[] Embed(string input)
    {
        const int dim = RagConstants.EmbeddingDimension;
        var vec = new float[dim];
        var tokens = input.ToLowerInvariant()
            .Split([' ', ',', '，', '。', '、', ';', '；', ':', '：', '?', '？', '!'], StringSplitOptions.RemoveEmptyEntries);

        foreach (var token in tokens)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
            var index = BitConverter.ToUInt32(hash, 0) % dim;
            var sign = (hash[4] & 1) == 0 ? 1f : -1f;
            vec[index] += sign;
        }

        var norm = MathF.Sqrt(vec.Sum(v => v * v));
        if (norm > 0)
        {
            for (var i = 0; i < dim; i++) vec[i] /= norm;
        }

        return vec;
    }

    private static float CosineDistance(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        float dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        // CosineDistance = 1 - cos(θ)，越小越相关
        return 1f - dot / (MathF.Sqrt(na) * MathF.Sqrt(nb) + 1e-9f);
    }

    [TestMethod]
    public void DistanceSemantics_RelevantDoc_ShouldHaveSmallestDistance()
    {
        var docs = new (string Key, string Text)[]
        {
            ("relevant", "贵州茅台 白酒龙头 毛利率91% 净利润747亿 高端白酒品牌护城河"),
            ("partial",  "食品饮料行业 消费板块 估值处于历史中位数附近 分化明显"),
            ("random",   "锂电上游碳酸锂价格波动 新能源车销量环比增长 数据仅供参考"),
        };

        var query = Embed("贵州茅台 白酒 净利润");
        var ranked = docs
            .Select(d => (d.Key, Distance: CosineDistance(query, Embed(d.Text))))
            .OrderBy(r => r.Distance)
            .ToList();

        Assert.AreEqual("relevant", ranked[0].Key,
            $"距离最小的应为相关文档，实际顺序: {string.Join(", ", ranked.Select(r => r.Key + ":" + r.Distance.ToString("F3")))}");

        Console.WriteLine("RAG 离线评估（距离语义）: " +
            string.Join(", ", ranked.Select(r => $"{r.Key}={r.Distance:F3}")));
    }

    [TestMethod]
    public void RecallAt1_OverFixtureSet_ShouldMeetThreshold()
    {
        var corpus = new (string Key, string Text)[]
        {
            ("maotai-fin",   "贵州茅台 年报 净利润747亿 毛利率91% 预收款项 充足现金流"),
            ("maotai-price", "贵州茅台 股价 收盘价1700元 成交额 市值2.1万亿 换手率"),
            ("catl-tech",    "宁德时代 动力电池装机量 市占率37% 麒麟电池量产 技术领先"),
            ("btc-market",   "比特币 BTC 现货ETF资金净流入 价格突破64000美元 资金费率"),
            ("macro-cpi",    "统计局公布 CPI同比上涨0.3% PPI降幅收窄 居民消费价格"),
            ("unrelated",    "天气预报 明日多云转晴 气温22度 适宜出行"),
        };

        var fixtures = new (string Query, string ExpectedTop1)[]
        {
            ("茅台 净利润 毛利率", "maotai-fin"),
            ("贵州茅台 股价 收盘", "maotai-price"),
            ("宁德时代 电池 市占率", "catl-tech"),
            ("比特币 ETF 资金费率", "btc-market"),
            ("CPI 同比 统计局", "macro-cpi"),
        };

        var embedded = corpus
            .Select(c => (c.Key, Vec: Embed(c.Text)))
            .ToList();

        var hits = 0;
        var failures = new List<string>();
        foreach (var (query, expected) in fixtures)
        {
            var qv = Embed(query);
            var top = embedded
                .Select(c => (c.Key, Distance: CosineDistance(qv, c.Vec)))
                .OrderBy(r => r.Distance)
                .First();

            if (top.Key == expected) hits++;
            else failures.Add($"query='{query}' expected='{expected}' got='{top.Key}'");
        }

        var recall = (double)hits / fixtures.Length;
        Console.WriteLine($"RAG 离线评估 Recall@1: {recall:P0} ({hits}/{fixtures.Length})" +
            (failures.Count > 0 ? $" 未命中: {string.Join("; ", failures)}" : ""));

        Assert.IsGreaterThanOrEqualTo(0.8, recall,
            $"Recall@1 应 ≥ 80%，实际 {recall:P0}。未命中: {string.Join("; ", failures)}");
    }
}