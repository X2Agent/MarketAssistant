using MarketAssistant.Applications.Favorites;
using MarketAssistant.DataProviders.Web3;
using MarketAssistant.Services.Settings;
using MarketAssistant.Services.Trading;
using MarketAssistant.Trading.Abstractions;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Applications.Portfolio;

/// <summary>
/// 资产总览：把两类来源（各交易所只读账户、监控地址）读成一个统一的估值快照，
/// 资产只来自这些可核验的来源，没有手工录入。
/// 钱包地址在录入时校验一次，下游以强类型流转；
/// 读取时各来源逐项隔离：某个地址或来源失败，只让它自己显示失败，其余照常。
/// </summary>
public sealed class PortfolioService(
    PortfolioStore store,
    WatchAddressBalanceReader balanceReader,
    PortfolioValuer valuer,
    FxRateService fxRateService,
    IReadOnlyDictionary<TradingEnvironment, IExchangeClient> exchangeClients,
    IEnumerable<IExchangeClientFactory> exchangeClientFactories,
    IUserSettingService userSettingService,
    [FromKeyedServices(MarketType.Crypto)] IFavoriteService cryptoFavorites,
    ILogger<PortfolioService> logger)
{
    private const int WatchAddressConcurrency = 4;

    private sealed record SourceResult(PortfolioSourceStatus Status, List<RawPosition> Positions);

    /// <summary>新增监控地址（只读，只查询公开余额）；标签可不填。</summary>
    public async Task<WatchAddressEntry> AddWatchAddressAsync(
        string chain, string address, string? label, CancellationToken cancellationToken = default)
    {
        var wallet = WalletAddress.Parse(chain, address);
        return await store.AddWatchAddressAsync(wallet, string.IsNullOrWhiteSpace(label) ? null : label.Trim(), cancellationToken);
    }

    /// <summary>读取所有来源并估值，生成一份快照。</summary>
    public async Task<PortfolioSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var watchAddresses = await store.GetWatchAddressesAsync(cancellationToken);
        var extraTokens = await CollectChainTokensAsync(cancellationToken);

        var exchangeTask = ReadExchangesAsync(cancellationToken);
        var watchTask = ReadWatchAddressesAsync(watchAddresses, extraTokens, cancellationToken);
        var fxTask = ReadUsdToCnyAsync(cancellationToken);
        await Task.WhenAll(exchangeTask, watchTask, fxTask);

        var results = exchangeTask.Result.ToList();
        results.AddRange(watchTask.Result);

        var holdings = await valuer.ValueAsync([.. results.SelectMany(result => result.Positions)], cancellationToken);
        var (usdToCny, fxError) = fxTask.Result;
        return new PortfolioSnapshot(
            holdings,
            [.. results.Select(result => result.Status)],
            userSettingService.CurrentSetting.Portfolio.BaseCurrency,
            usdToCny,
            fxError,
            DateTime.UtcNow);
    }

    /// <summary>EVM 地址只查询用户关心的链上代币：自选里的（没有可靠的免费代币发现源）。</summary>
    private async Task<List<CryptoAssetRef>> CollectChainTokensAsync(CancellationToken cancellationToken)
    {
        var favorites = await cryptoFavorites.GetFavoritesCodesAsync(cancellationToken);
        return
        [
            .. favorites.Select(favorite => favorite.Code)
                .Where(CryptoAssetRef.IsChainToken)
                .Select(CryptoAssetRef.Parse)
                .DistinctBy(asset => asset.Key)
        ];
    }

    /// <summary>
    /// 读取**所有已配置实盘凭证**的交易所账户，每个账户一条来源；虚拟资金与未配置凭证不参与，原因写进来源状态。
    /// </summary>
    /// <remarks>
    /// 之前只读"当前交易环境"一个账户，切到 OKX 后币安的现货余额就整块从净值里消失。
    /// 资产是"我有哪些钱"，与"现在往哪下单"无关，所以这里遍历全部实盘环境。
    /// 各账户逐个隔离：一个账户失败只让它自己显示失败。
    /// 凭证是否存在由各场所工厂判定（Hyperliquid 的 Agent 钱包与币安 / OKX 的 API 密钥存放位置不同），
    /// 所以新增场所时本方法不用改。
    /// </remarks>
    private async Task<SourceResult[]> ReadExchangesAsync(CancellationToken cancellationToken)
    {
        var factories = exchangeClientFactories.ToDictionary(factory => factory.Venue);
        var live = exchangeClients
            .Where(pair => !pair.Key.IsTestnet && factories[pair.Key.Venue].IsConfigured(pair.Key.Mode))
            .OrderBy(pair => pair.Key.Venue)
            .ThenBy(pair => pair.Key.Mode)
            .ToList();

        if (live.Count == 0)
        {
            return [Skipped("交易所账户", "未配置任何实盘环境的凭证，交易所账户不参与估值")];
        }

        var results = new SourceResult[live.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, live.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken },
            async (index, token) => results[index] = await ReadExchangeAsync(live[index], token));
        return results;
    }

    private async Task<SourceResult> ReadExchangeAsync(
        KeyValuePair<TradingEnvironment, IExchangeClient> account, CancellationToken cancellationToken)
    {
        var environment = account.Key;
        var name = TradingEnvironmentService.GetDisplayName(environment);
        try
        {
            var info = await account.Value.GetAccountInfoAsync(cancellationToken);
            var positions = info.Balances
                .Where(balance => balance.Free + balance.Locked > 0)
                .Select(balance => new RawPosition(
                    PortfolioSourceKind.Exchange, name, MarketType.Crypto, balance.Asset.ToUpperInvariant(),
                    balance.Free + balance.Locked))
                .ToList();
            return new SourceResult(
                new PortfolioSourceStatus(PortfolioSourceKind.Exchange, name, PortfolioSourceState.Ok, $"{positions.Count} 个币种"),
                positions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "资产总览读取交易所账户失败: {Environment}", environment);
            return new SourceResult(
                new PortfolioSourceStatus(PortfolioSourceKind.Exchange, name, PortfolioSourceState.Failed, ex.Message), []);
        }
    }

    private static SourceResult Skipped(string name, string reason) =>
        new(new PortfolioSourceStatus(PortfolioSourceKind.Exchange, name, PortfolioSourceState.Skipped, reason), []);

    private async Task<SourceResult[]> ReadWatchAddressesAsync(
        List<WatchAddressEntry> entries, List<CryptoAssetRef> extraTokens, CancellationToken cancellationToken)
    {
        var results = new SourceResult[entries.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, entries.Count),
            new ParallelOptions { MaxDegreeOfParallelism = WatchAddressConcurrency, CancellationToken = cancellationToken },
            async (index, token) => results[index] = await ReadWatchAddressAsync(entries[index], extraTokens, token));
        return results;
    }

    private async Task<SourceResult> ReadWatchAddressAsync(
        WatchAddressEntry entry, List<CryptoAssetRef> extraTokens, CancellationToken cancellationToken)
    {
        var name = entry.DisplayName;
        try
        {
            var balances = await balanceReader.ReadAsync(entry.Address, extraTokens, cancellationToken);
            var positions = balances
                .Select(balance => new RawPosition(PortfolioSourceKind.WatchAddress, name, MarketType.Crypto, balance.AssetKey, balance.Quantity))
                .ToList();
            return new SourceResult(
                new PortfolioSourceStatus(PortfolioSourceKind.WatchAddress, name, PortfolioSourceState.Ok, $"{positions.Count} 项资产", entry.Id),
                positions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "资产总览读取监控地址失败: {Address}", entry.Address.DisplayName);
            return new SourceResult(
                new PortfolioSourceStatus(PortfolioSourceKind.WatchAddress, name, PortfolioSourceState.Failed, ex.Message, entry.Id), []);
        }
    }

    /// <summary>汇率取不到只让折算成人民币缺席（总额只显示美元合计），不影响各来源的读取。</summary>
    private async Task<(decimal? Rate, string? Error)> ReadUsdToCnyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await fxRateService.GetUsdToCnyAsync(cancellationToken), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "资产总览获取汇率失败");
            return (null, ex.Message);
        }
    }
}
