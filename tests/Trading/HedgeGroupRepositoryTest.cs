using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Hedge;
using MarketAssistant.Trading.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace TestMarketAssistant.Trading;

/// <summary>对冲组仓储：组与腿一起落库，腿的成交摘要与资金费聚合各改各的列，互不覆盖。</summary>
[TestClass]
public sealed class HedgeGroupRepositoryTest
{
    private static readonly TradingEnvironment BinanceFutures = new(TradingVenue.Binance, TradingMode.LiveFutures);
    private static readonly TradingEnvironment OkxTestnet = new(TradingVenue.Okx, TradingMode.FuturesTestnet);

    private string _dbPath = null!;

    [TestInitialize]
    public void TestInitialize() =>
        _dbPath = Path.Combine(Path.GetTempPath(), $"market-assistant-hedge-{Guid.NewGuid():N}.db");

    [TestCleanup]
    public void TestCleanup()
    {
        // 只清本库的连接池：ClearAllPools 是进程级的，会释放并行运行的其他测试正在使用的连接
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
            SqliteConnection.ClearPool(connection);
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);
    }

    private HedgeGroupRepository CreateRepository() =>
        new(new TradingSchemaInitializer(NullLogger.Instance, _dbPath), NullLogger.Instance);

    private static HedgeGroup NewGroup(string id, HedgeState state = HedgeState.Open, DateTimeOffset? openedAt = null) => new()
    {
        Id = id,
        Kind = HedgeKind.FundingSpread,
        BaseAsset = "BTC",
        NotionalUsd = 10_000.5m,
        RadarRecordKey = "FundingSpread:BTC:跨所资金费价差",
        RadarNetAnnualizedPercent = 18.25m,
        State = state,
        OpenedAt = openedAt ?? new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero),
        Legs =
        [
            new HedgeLeg
            {
                GroupId = id, Index = 0, Environment = OkxTestnet, Symbol = "BTCUSDT", OpenSide = OrderSide.Sell,
                TargetQuantity = 0.16m, FilledQuantity = 0.16m, AveragePrice = 62_500.123m, Fee = 3.1m, Status = HedgeLegStatus.Open
            },
            new HedgeLeg
            {
                GroupId = id, Index = 1, Environment = BinanceFutures, Symbol = "BTCUSDT", OpenSide = OrderSide.Buy,
                TargetQuantity = 0.16m, FilledQuantity = 0.16m, AveragePrice = 62_490m, Fee = 2.9m, Status = HedgeLegStatus.Open
            }
        ]
    };

    [TestMethod]
    [TestCategory("Unit")]
    public async Task InsertThenGet_ShouldRoundTripTheGroupAndItsLegsInOrder()
    {
        var repository = CreateRepository();
        await repository.InsertAsync(NewGroup("g1"));

        var group = await repository.GetAsync("g1");

        Assert.IsNotNull(group);
        Assert.AreEqual(HedgeKind.FundingSpread, group.Kind);
        Assert.AreEqual("BTC", group.BaseAsset);
        Assert.AreEqual(10_000.5m, group.NotionalUsd);
        Assert.AreEqual("FundingSpread:BTC:跨所资金费价差", group.RadarRecordKey);
        Assert.AreEqual(18.25m, group.RadarNetAnnualizedPercent);
        Assert.AreEqual(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero), group.OpenedAt);
        Assert.IsNull(group.ClosedAt);
        Assert.IsNull(group.NetPnlUsd);
        Assert.HasCount(2, group.Legs);
        Assert.AreEqual(OkxTestnet, group.Legs[0].Environment, "腿 0 是先开的那一腿，顺序必须保持");
        Assert.AreEqual(OrderSide.Sell, group.Legs[0].OpenSide);
        Assert.AreEqual(62_500.123m, group.Legs[0].AveragePrice);
        Assert.AreEqual(BinanceFutures, group.Legs[1].Environment);
        Assert.AreEqual(OrderSide.Buy, group.Legs[1].OpenSide);
        Assert.IsNull(group.Legs[1].ClosePrice);
        Assert.IsNull(group.Legs[1].FundingSettledThrough);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Get_ForAnUnknownId_ShouldReturnNull()
    {
        Assert.IsNull(await CreateRepository().GetAsync("missing"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task UpdateGroupAndLeg_ShouldPersistSettlementFields()
    {
        var repository = CreateRepository();
        var group = NewGroup("g1");
        await repository.InsertAsync(group);

        group.State = HedgeState.Closed;
        group.ClosedAt = new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
        group.ExitReason = "用户平仓";
        group.NetPnlUsd = 42.5m;
        group.NetAnnualizedPercent = 51.2m;
        group.StateNote = "完成";
        group.Legs[0].ClosePrice = 62_000m;
        group.Legs[0].RealizedPnl = 80.02m;
        group.Legs[0].Status = HedgeLegStatus.Closed;
        await repository.UpdateGroupAsync(group);
        await repository.UpdateLegAsync(group.Legs[0]);

        var loaded = (await repository.GetAsync("g1"))!;
        Assert.AreEqual(HedgeState.Closed, loaded.State);
        Assert.AreEqual(group.ClosedAt, loaded.ClosedAt);
        Assert.AreEqual("用户平仓", loaded.ExitReason);
        Assert.AreEqual(42.5m, loaded.NetPnlUsd);
        Assert.AreEqual(51.2m, loaded.NetAnnualizedPercent);
        Assert.AreEqual("完成", loaded.StateNote);
        Assert.AreEqual(62_000m, loaded.Legs[0].ClosePrice);
        Assert.AreEqual(80.02m, loaded.Legs[0].RealizedPnl);
        Assert.AreEqual(HedgeLegStatus.Closed, loaded.Legs[0].Status);
        Assert.AreEqual(HedgeLegStatus.Open, loaded.Legs[1].Status, "只更新被修改的那条腿");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AddFunding_ShouldAccumulateAndMoveTheWatermark_WithoutBeingOverwrittenByLegUpdates()
    {
        var repository = CreateRepository();
        var group = NewGroup("g1");
        await repository.InsertAsync(group);
        var firstSettlement = new DateTimeOffset(2026, 12, 6, 16, 0, 0, TimeSpan.Zero);
        var secondSettlement = firstSettlement.AddHours(8);

        await repository.AddFundingAsync("g1", 0, 1.25m, firstSettlement);
        await repository.AddFundingAsync("g1", 0, -0.4m, secondSettlement);
        // 成交摘要的更新（含内存里仍是 0 的资金费）不能把监控累加的资金费冲掉
        await repository.UpdateLegAsync(group.Legs[0]);

        var leg = (await repository.GetAsync("g1"))!.Legs[0];
        Assert.AreEqual(0.85m, leg.FundingCollectedUsd);
        Assert.AreEqual(secondSettlement, leg.FundingSettledThrough);
        Assert.AreEqual(0m, (await repository.GetAsync("g1"))!.Legs[1].FundingCollectedUsd, "另一条腿不受影响");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task AddFunding_ForAMissingLeg_ShouldThrowInsteadOfSilentlyDroppingTheAmount()
    {
        var repository = CreateRepository();
        await repository.InsertAsync(NewGroup("g1"));

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => repository.AddFundingAsync("g1", 5, 1m, DateTimeOffset.UtcNow));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task GetByStates_ShouldFilterByStateAndListNewestFirst()
    {
        var repository = CreateRepository();
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        await repository.InsertAsync(NewGroup("old-open", HedgeState.Open, start));
        await repository.InsertAsync(NewGroup("closed", HedgeState.Closed, start.AddDays(1)));
        await repository.InsertAsync(NewGroup("new-orphan", HedgeState.Orphaned, start.AddDays(2)));

        var live = await repository.GetByStatesAsync([HedgeState.Open, HedgeState.Orphaned]);
        var all = await repository.GetAllAsync();

        CollectionAssert.AreEqual(new[] { "new-orphan", "old-open" }, live.Select(group => group.Id).ToArray());
        Assert.IsTrue(live.All(group => group.Legs.Count == 2), "每个组都要带齐自己的腿，不能把腿串到别的组");
        CollectionAssert.AreEqual(new[] { "new-orphan", "closed", "old-open" }, all.Select(group => group.Id).ToArray());
    }

    private static HedgeGroup GroupWithLegs(string id, HedgeState state, HedgeLegStatus okxLeg, HedgeLegStatus binanceLeg)
    {
        var group = NewGroup(id, state);
        group.Legs[0].Status = okxLeg;
        group.Legs[1].Status = binanceLeg;
        return group;
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task FindByLiveLeg_ShouldMatchTheLegEnvironmentAndSymbolOfUnfinishedGroups()
    {
        var repository = CreateRepository();
        await repository.InsertAsync(GroupWithLegs("open", HedgeState.Open, HedgeLegStatus.Open, HedgeLegStatus.Open));

        var onBinance = await repository.FindByLiveLegAsync(BinanceFutures, "BTCUSDT");
        var onOkx = await repository.FindByLiveLegAsync(OkxTestnet, "btcusdt");

        Assert.AreEqual("open", onBinance?.Id);
        Assert.AreEqual("open", onOkx?.Id, "交易对大小写不敏感");
        Assert.IsNull(await repository.FindByLiveLegAsync(BinanceFutures, "ETHUSDT"), "别的合约不受占用");
        Assert.IsNull(
            await repository.FindByLiveLegAsync(new TradingEnvironment(TradingVenue.Binance, TradingMode.LiveSpot), "BTCUSDT"),
            "同一场所的另一个模式是另一个环境，不受占用");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task FindByLiveLeg_ForAnOrphan_ShouldOnlyCountTheLegThatIsStillOpen()
    {
        var repository = CreateRepository();
        // 孤腿：OKX 腿已平、币安腿还在
        await repository.InsertAsync(GroupWithLegs("orphan", HedgeState.Orphaned, HedgeLegStatus.Closed, HedgeLegStatus.Open));

        Assert.AreEqual("orphan", (await repository.FindByLiveLegAsync(BinanceFutures, "BTCUSDT"))?.Id, "孤腿剩下的那条腿仍占用合约");
        Assert.IsNull(await repository.FindByLiveLegAsync(OkxTestnet, "BTCUSDT"), "已平的腿不占用");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task FindByLiveLeg_WhileTheGroupIsStillOpening_ShouldCountLegsThatHaveNotFilledYet()
    {
        var repository = CreateRepository();
        // 开仓进行中：腿还没成交，但订单正在发出，同样占用
        await repository.InsertAsync(GroupWithLegs("opening", HedgeState.OpeningFirstLeg, HedgeLegStatus.Pending, HedgeLegStatus.Pending));

        Assert.AreEqual("opening", (await repository.FindByLiveLegAsync(OkxTestnet, "BTCUSDT"))?.Id);
        Assert.AreEqual("opening", (await repository.FindByLiveLegAsync(BinanceFutures, "BTCUSDT"))?.Id);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task FindByLiveLeg_ShouldIgnoreFinishedGroupsEvenWhenALegRecordIsStillPending()
    {
        var repository = CreateRepository();
        // 第一腿被拒后第二腿从未发出，腿记录停在「待开仓」；组已终结，不能永久占住合约
        await repository.InsertAsync(GroupWithLegs("failed", HedgeState.Failed, HedgeLegStatus.Failed, HedgeLegStatus.Pending));
        await repository.InsertAsync(GroupWithLegs("done", HedgeState.Closed, HedgeLegStatus.Closed, HedgeLegStatus.Closed));

        Assert.IsNull(await repository.FindByLiveLegAsync(BinanceFutures, "BTCUSDT"));
        Assert.IsNull(await repository.FindByLiveLegAsync(OkxTestnet, "BTCUSDT"));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Insert_ShouldBeAtomic_AFailingLegLeavesNoGroupBehind()
    {
        var repository = CreateRepository();
        var group = NewGroup("g1");
        // 第二条腿与腿 0 的主键冲突：插入失败
        group.Legs[1] = new HedgeLeg
        {
            GroupId = "g1",
            Index = 0,
            Environment = BinanceFutures,
            Symbol = "BTCUSDT",
            OpenSide = OrderSide.Buy
        };

        await Assert.ThrowsExactlyAsync<SqliteException>(() => repository.InsertAsync(group));

        Assert.IsNull(await repository.GetAsync("g1"), "组与腿在同一事务里：腿写入失败时组也不能留下");
    }
}
