using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MarketAssistant.Prediction;

namespace MarketAssistant.DataProviders.Polymarket;

/// <summary>
/// Polymarket 公共只读客户端，覆盖 Gamma 事件/市场、CLOB 盘口与 Data API v2 历史/结算。
/// 不包含钱包签名、下单、撤单或账户查询。
/// </summary>
public sealed class PolymarketClient(IHttpClientFactory httpClientFactory) : IPredictionMarketSource
{
    public const string GammaClientName = "PolymarketGamma";
    public const string ClobClientName = "PolymarketClob";
    public const string DataClientName = "PolymarketData";

    private const int HistoryBucketSeconds = 3600;
    private const int MaxHistoryPages = 20;

    /// <summary>Polymarket 顶层分类标签 ID（Sports、Politics、Election、Crypto、Finance、Culture、Tech、Geopolitics）。</summary>
    private static readonly string[] RootCategoryTagIds =
    [
        "1", "2", "3", "21", "120", "596", "1401", "100265"
    ];

    private static readonly JsonSerializerOptions GammaJsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private static readonly JsonSerializerOptions SnakeCaseJsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    public async Task<PredictionResult<IReadOnlyList<PredictionEventSummary>>> SearchEventsAsync(
        string? query, string? categorySlug, bool includeClosed, int limit, CancellationToken cancellationToken = default)
    {
        var category = string.IsNullOrWhiteSpace(categorySlug) ? null : categorySlug.Trim();
        var categoryFilter = category is null
            ? string.Empty
            : $"&tag_slug={Uri.EscapeDataString(category)}";
        List<GammaEvent> events;
        if (string.IsNullOrWhiteSpace(query))
        {
            var statusFilter = includeClosed ? string.Empty : "&active=true&closed=false";
            events = await GetAsync<List<GammaEvent>>(
                GammaClientName,
                $"events?limit={limit}{statusFilter}{categoryFilter}&order=volume24hr&ascending=false",
                cancellationToken);
        }
        else
        {
            var status = includeClosed ? string.Empty : "&events_status=active";
            var searchCategoryFilter = category is null
                ? string.Empty
                : $"&events_tag={Uri.EscapeDataString(category)}";
            var response = await GetAsync<GammaSearchResponse>(
                GammaClientName,
                $"public-search?q={Uri.EscapeDataString(query)}&limit_per_page={limit}{status}{searchCategoryFilter}",
                cancellationToken);
            events = response.Events;
        }

        if (category is not null)
        {
            events = [.. events.Where(item =>
                item.Tags.Any(tag => string.Equals(tag.Slug, category, StringComparison.OrdinalIgnoreCase)))];
        }

        if (!includeClosed)
            events = [.. events.Where(IsOpenEvent)];
        events = [.. events.Take(limit)];
        IReadOnlyList<PredictionEventSummary> data =
        [
            .. events.Select(old => new PredictionEventSummary
            {
                Id = old.Id,
                Slug = old.Slug,
                Title = old.Title,
                EndDate = old.EndDate,
                Closed = old.Closed,
                Volume24Hours = old.Volume24Hours,
                Liquidity = old.Liquidity,
                MarketCount = old.Markets.Count,
                Source = "Polymarket/Gamma"
            })
        ];
        return new PredictionResult<IReadOnlyList<PredictionEventSummary>> { Data = data };
    }

    public async Task<PredictionResult<IReadOnlyList<PredictionTag>>> GetCategoriesAsync(
        CancellationToken cancellationToken = default)
    {
        var tags = await Task.WhenAll(
            RootCategoryTagIds.Select(id => GetAsync<GammaTag>(
                GammaClientName, $"tags/{id}", cancellationToken)));

        IReadOnlyList<PredictionTag> data =
        [
            .. tags
                .Where(tag => !tag.ForceHide
                    && !string.IsNullOrWhiteSpace(tag.Slug)
                    && !string.IsNullOrWhiteSpace(tag.Label))
                .Select(tag => new PredictionTag
                {
                    Id = tag.Id,
                    Label = tag.Label.Trim(),
                    Slug = tag.Slug.Trim()
                })
        ];
        return new PredictionResult<IReadOnlyList<PredictionTag>> { Data = data };
    }

    public async Task<PredictionResult<PredictionEvent?>> GetEventAsync(
        string eventIdOrSlug, CancellationToken cancellationToken = default)
    {
        var selector = eventIdOrSlug.All(char.IsAsciiDigit) ? "id" : "slug";
        var events = await GetAsync<List<GammaEvent>>(
            GammaClientName,
            $"events?{selector}={Uri.EscapeDataString(eventIdOrSlug)}&limit=1",
            cancellationToken);

        return new PredictionResult<PredictionEvent?> { Data = events.FirstOrDefault()?.ToDomain() };
    }

    public async Task<PredictionResult<PredictionOrderBook?>> GetOrderBookAsync(
        PredictionOutcomeRef outcome, int depth, CancellationToken cancellationToken = default)
    {
        var book = await GetAsync<ClobBook>(
            ClobClientName, $"book?token_id={Uri.EscapeDataString(outcome.OutcomeId)}", cancellationToken);
        if (book is null)
            return new PredictionResult<PredictionOrderBook?> { Data = null };

        var bids = book.Bids
            .Select(level => level.ToDomain())
            .OrderByDescending(level => level.Price)
            .Take(depth)
            .ToList();
        var asks = book.Asks
            .Select(level => level.ToDomain())
            .OrderBy(level => level.Price)
            .Take(depth)
            .ToList();
        var bestBid = bids.FirstOrDefault()?.Price;
        var bestAsk = asks.FirstOrDefault()?.Price;

        return new PredictionResult<PredictionOrderBook?>
        {
            Data = new PredictionOrderBook
            {
                MarketId = outcome.MarketId,
                OutcomeId = outcome.OutcomeId,
                OutcomeIndex = outcome.OutcomeIndex,
                ExchangeTimestamp = long.TryParse(book.Timestamp, out var milliseconds)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
                    : null,
                Bids = bids,
                Asks = asks,
                BestBid = bestBid,
                BestAsk = bestAsk,
                Spread = bestBid.HasValue && bestAsk.HasValue ? bestAsk.Value - bestBid.Value : null,
                LastTradePrice = book.LastTradePrice,
                TickSize = book.TickSize,
                MinOrderSize = book.MinOrderSize,
                NegRisk = book.NegRisk,
                Source = "Polymarket/CLOB"
            }
        };
    }

    public async Task<PredictionResult<PredictionPriceHistory>> GetPriceHistoryAsync(
        PredictionOutcomeRef outcome, int days, CancellationToken cancellationToken = default)
    {
        var windowEnd = DateTimeOffset.UtcNow;
        var windowStart = windowEnd.AddDays(-days);
        var points = new List<PredictionPricePoint>();
        string? cursor = null;

        for (var page = 0; ; page++)
        {
            var cursorQuery = cursor is null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}";
            var response = await GetAsync<DataHistoryResponse>(
                DataClientName,
                $"v2/prices-history?token_id={Uri.EscapeDataString(outcome.OutcomeId)}"
                    + $"&start={windowStart.ToUnixTimeSeconds()}&end={windowEnd.ToUnixTimeSeconds()}"
                    + $"&bucket_seconds={HistoryBucketSeconds}&limit=1000{cursorQuery}",
                cancellationToken);

            points.AddRange(response.Data.Select(point => new PredictionPricePoint
            {
                Timestamp = DateTimeOffset.FromUnixTimeSeconds(point.Timestamp),
                Price = point.Price,
                ResolutionSeconds = point.ResolutionSeconds
            }));

            cursor = response.Pagination.NextCursor;
            if (string.IsNullOrEmpty(cursor))
                break;

            if (page + 1 >= MaxHistoryPages)
                throw new FriendlyException("Polymarket 概率历史超过可加载页数上限，未返回不完整结果。");
        }

        return new PredictionResult<PredictionPriceHistory>
        {
            Data = new PredictionPriceHistory
            {
                MarketId = outcome.MarketId,
                OutcomeId = outcome.OutcomeId,
                OutcomeIndex = outcome.OutcomeIndex,
                WindowStart = windowStart,
                WindowEnd = windowEnd,
                Points = [.. points.OrderBy(point => point.Timestamp)],
                Source = "Polymarket/Data API v2"
            }
        };
    }

    public async Task<PredictionResult<IReadOnlyList<PredictionResolution>>> GetResolutionsAsync(
        IReadOnlyList<PredictionMarketRef> markets, CancellationToken cancellationToken = default)
    {
        var conditionIds = markets.Select(market => market.MarketId).Distinct(StringComparer.Ordinal).ToArray();
        var response = await GetAsync<DataResolutionsResponse>(
            DataClientName,
            $"v2/resolutions?condition={Uri.EscapeDataString(string.Join(',', conditionIds))}",
            cancellationToken);

        IReadOnlyList<PredictionResolution> data =
        [
            .. response.Data.Select(row => new PredictionResolution
            {
                MarketId = row.ConditionId ?? string.Empty,
                Status = row.Status,
                ResolvedAt = row.ResolvedAt,
                ExpectedSettlementTime = row.ExpectedSettlementTime,
                WasDisputed = row.WasDisputed,
                Outcomes = row.Payouts is null
                    ? []
                    : [.. row.Payouts.Select((payout, index) => new PredictionOutcomeResolution
                    {
                        OutcomeIndex = index,
                        IsWinner = payout == 1_000_000,
                        PayoutPerShare = payout / 1_000_000m
                    })],
                Source = "Polymarket/Data API v2"
            })
        ];
        return new PredictionResult<IReadOnlyList<PredictionResolution>> { Data = data };
    }

    private async Task<T> GetAsync<T>(
        string clientName, string requestUri, CancellationToken cancellationToken) where T : class
    {
        var jsonOptions = clientName == GammaClientName ? GammaJsonOptions : SnakeCaseJsonOptions;
        using var client = httpClientFactory.CreateClient(clientName);
        using var response = await client.GetAsync(requestUri, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new FriendlyException(
                $"Polymarket 请求失败（{(int)response.StatusCode} {response.StatusCode}）：{Truncate(body, 300)}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        try
        {
            return (await JsonSerializer.DeserializeAsync<T>(stream, jsonOptions, cancellationToken))!;
        }
        catch (JsonException ex)
        {
            throw new FriendlyException("Polymarket 返回了无法解析的数据。", ex);
        }
    }

    private static bool IsOpenEvent(GammaEvent item) =>
        !item.Closed && (item.Markets.Count == 0 || item.Markets.Any(market => !market.Closed));

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";

    private sealed class GammaEvent
    {
        public string Id { get; init; } = string.Empty;
        public string Slug { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string? Description { get; init; }
        public string? ResolutionSource { get; init; }
        public DateTimeOffset? EndDate { get; init; }
        public bool Active { get; init; }
        public bool Closed { get; init; }
        [JsonPropertyName("volume24hr")]
        public decimal? Volume24Hours { get; init; }
        public decimal? Volume { get; init; }
        public decimal? Liquidity { get; init; }
        public decimal? OpenInterest { get; init; }
        public List<GammaTag> Tags { get; init; } = [];
        public List<GammaMarket> Markets { get; init; } = [];

        public PredictionEvent ToDomain() => new()
        {
            Id = Id,
            Slug = Slug,
            Title = Title,
            Description = Description,
            ResolutionSource = ResolutionSource,
            EndDate = EndDate,
            Closed = Closed,
            Volume24Hours = Volume24Hours,
            TotalVolume = Volume,
            Liquidity = Liquidity,
            OpenInterest = OpenInterest,
            Tags = [.. Tags.Select(tag => new PredictionTag
            {
                Id = tag.Id,
                Label = tag.Label,
                Slug = tag.Slug
            })],
            Markets = [.. Markets.Select(market => market.ToDomain())],
            Source = "Polymarket/Gamma"
        };
    }

    private sealed class GammaTag
    {
        public string Id { get; init; } = string.Empty;
        public string Label { get; init; } = string.Empty;
        public string Slug { get; init; } = string.Empty;
        public bool ForceHide { get; init; }
    }

    private sealed class GammaSearchResponse
    {
        public List<GammaEvent> Events { get; init; } = [];
    }

    private sealed class GammaMarket
    {
        public string Question { get; init; } = string.Empty;
        public string ConditionId { get; init; } = string.Empty;
        public string? Description { get; init; }
        public string? ResolutionSource { get; init; }
        public string? GroupItemTitle { get; init; }
        public DateTimeOffset? EndDate { get; init; }
        public bool Closed { get; init; }
        public bool AcceptingOrders { get; init; }
        public bool NegRisk { get; init; }
        public decimal? OrderPriceMinTickSize { get; init; }
        public decimal? OrderMinSize { get; init; }
        public decimal? BestBid { get; init; }
        public decimal? BestAsk { get; init; }
        public decimal? Spread { get; init; }
        public decimal? LastTradePrice { get; init; }
        public decimal? VolumeNum { get; init; }
        public decimal? LiquidityNum { get; init; }
        public string Outcomes { get; init; } = "[]";
        public string OutcomePrices { get; init; } = "[]";
        public string ClobTokenIds { get; init; } = "[]";

        public PredictionMarket ToDomain()
        {
            var names = ParseStringArray(Outcomes);
            var prices = ParseStringArray(OutcomePrices);
            var tokenIds = ParseStringArray(ClobTokenIds);
            var count = Math.Min(names.Count, Math.Min(prices.Count, tokenIds.Count));
            var outcomes = new List<PredictionOutcome>(count);
            for (var index = 0; index < count; index++)
            {
                outcomes.Add(new PredictionOutcome
                {
                    Name = names[index],
                    Index = index,
                    Price = decimal.TryParse(prices[index], NumberStyles.Number, CultureInfo.InvariantCulture, out var price)
                        ? price
                        : null,
                    OutcomeId = tokenIds[index]
                });
            }

            return new PredictionMarket
            {
                MarketId = ConditionId,
                Question = Question,
                Description = Description,
                ResolutionSource = ResolutionSource,
                GroupItemTitle = GroupItemTitle,
                EndDate = EndDate,
                Closed = Closed,
                AcceptingOrders = AcceptingOrders,
                NegRisk = NegRisk,
                TickSize = OrderPriceMinTickSize,
                MinOrderSize = OrderMinSize,
                BestBid = BestBid,
                BestAsk = BestAsk,
                Spread = Spread,
                LastTradePrice = LastTradePrice,
                Volume = VolumeNum,
                Liquidity = LiquidityNum,
                Outcomes = outcomes,
                Source = "Polymarket/Gamma"
            };
        }

        private static List<string> ParseStringArray(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return [];

            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().Select(item => item.ToString()).ToList()
                : [];
        }
    }

    private sealed class ClobBook
    {
        public string? Timestamp { get; init; }
        public List<ClobPriceLevel> Bids { get; init; } = [];
        public List<ClobPriceLevel> Asks { get; init; } = [];
        public decimal? MinOrderSize { get; init; }
        public decimal? TickSize { get; init; }
        public bool NegRisk { get; init; }
        public decimal? LastTradePrice { get; init; }
    }

    private sealed class ClobPriceLevel
    {
        public decimal Price { get; init; }
        public decimal Size { get; init; }

        public PredictionPriceLevel ToDomain() => new()
        {
            Price = Price,
            Size = Size,
            Notional = Price * Size
        };
    }

    private sealed class DataHistoryResponse
    {
        public List<DataPricePoint> Data { get; init; } = [];
        public DataPagination Pagination { get; init; } = new();
    }

    private sealed class DataPricePoint
    {
        public long Timestamp { get; init; }
        public decimal Price { get; init; }
        public int ResolutionSeconds { get; init; }
    }

    private sealed class DataPagination
    {
        public string? NextCursor { get; init; }
    }

    private sealed class DataResolutionsResponse
    {
        public List<DataResolution> Data { get; init; } = [];
    }

    private sealed class DataResolution
    {
        public string? ConditionId { get; init; }
        public string Status { get; init; } = string.Empty;
        public List<long>? Payouts { get; init; }
        public DateTimeOffset? ResolvedAt { get; init; }
        public DateTimeOffset? ExpectedSettlementTime { get; init; }
        public bool WasDisputed { get; init; }
    }
}
