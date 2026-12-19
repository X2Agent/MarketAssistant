using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.Portfolio;

/// <summary>持仓来源：交易所只读、监控地址。资产只来自交易所账户与链上，不接受手工录入。</summary>
public enum PortfolioSourceKind
{
    Exchange,
    WatchAddress
}

/// <summary>估值币种。数值会持久化到用户设置，既有成员的数值不能变。</summary>
public enum PortfolioCurrency
{
    Cny = 0,
    Usd = 1
}

/// <summary>来源状态：<see cref="Skipped"/> 表示本次不参与（未配置或虚拟资金），原因写在状态消息里。</summary>
public enum PortfolioSourceState
{
    Ok,
    Skipped,
    Failed
}

/// <summary>展示用的资产类别，把“资产托管在谁手里”分清楚。</summary>
public enum PortfolioCategory
{
    CryptoExchange,
    OnChain
}

/// <summary>
/// 一行持仓（只读展示模型，不是执行侧的 <c>PositionInfo</c>），价格一律为美元。
/// <see cref="AssetKey"/>：币安币种为基础币种码（如 BTC），链上代币为 <c>chain:address</c>。
/// <see cref="Price"/> 为空表示未估值，原因见 <see cref="UnvaluedReason"/>。
/// </summary>
public sealed record PortfolioHolding(
    PortfolioSourceKind SourceKind,
    string SourceName,
    MarketType MarketType,
    string AssetKey,
    string AssetName,
    decimal Quantity,
    decimal? Price,
    string? UnvaluedReason)
{
    public decimal? Value => Price * Quantity;

    public PortfolioCategory Category => SourceKind == PortfolioSourceKind.WatchAddress
        ? PortfolioCategory.OnChain
        : PortfolioCategory.CryptoExchange;

    /// <summary>界面展示用的资产代码：链上代币缩写为 <c>0x6982…1933</c>。</summary>
    public string DisplayCode => CryptoAssetRef.ToDisplayCode(AssetKey);
}

/// <summary>某个来源本次读取的结果；监控地址的状态带上地址记录的 ID，供界面删除。</summary>
public sealed record PortfolioSourceStatus(
    PortfolioSourceKind Kind,
    string Name,
    PortfolioSourceState State,
    string? Message,
    long? WatchAddressId = null);

/// <summary>
/// 资产总览快照。持仓一律按美元计价；基准币种为人民币而汇率缺失时不做折算：
/// <see cref="TotalInBase"/> 为空，界面只显示美元合计并给出提示。
/// </summary>
public sealed record PortfolioSnapshot(
    IReadOnlyList<PortfolioHolding> Holdings,
    IReadOnlyList<PortfolioSourceStatus> Sources,
    PortfolioCurrency BaseCurrency,
    decimal? UsdToCnyRate,
    string? FxError,
    DateTime CapturedAtUtc)
{
    public IEnumerable<PortfolioHolding> ValuedHoldings => Holdings.Where(holding => holding.Value is not null);

    public IEnumerable<PortfolioHolding> UnvaluedHoldings => Holdings.Where(holding => holding.Value is null);

    /// <summary>已估值持仓的美元合计。</summary>
    public decimal TotalUsd => ValuedHoldings.Sum(holding => holding.Value!.Value);

    /// <summary>单行持仓折算到基准币种的市值；未估值，或基准为人民币而汇率缺失时为空。</summary>
    public decimal? ValueInBase(PortfolioHolding holding) =>
        holding.Value is { } value ? ToBaseCurrency(value) : null;

    /// <summary>已估值持仓折算后的总额；没有已估值持仓为 0，基准为人民币而汇率缺失时为空。</summary>
    public decimal? TotalInBase => TotalUsd == 0m ? 0m : ToBaseCurrency(TotalUsd);

    private decimal? ToBaseCurrency(decimal usdAmount) =>
        BaseCurrency == PortfolioCurrency.Usd ? usdAmount
        : UsdToCnyRate is { } rate ? usdAmount * rate : null;
}

/// <summary>各来源产出的待估值持仓。</summary>
internal sealed record RawPosition(
    PortfolioSourceKind SourceKind,
    string SourceName,
    MarketType MarketType,
    string AssetKey,
    decimal Quantity);
