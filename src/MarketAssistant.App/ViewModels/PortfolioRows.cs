using System.Globalization;
using MarketAssistant.Applications.Assets;
using MarketAssistant.Applications.Portfolio;

namespace MarketAssistant.ViewModels;

/// <summary>
/// 资产总览里金额、数量、占比的统一文本格式。固定使用不变区域性：千分位与小数点在各机器上一致。
/// </summary>
internal static class PortfolioFormat
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public static string Symbol(PortfolioCurrency currency) => currency == PortfolioCurrency.Cny ? "¥" : "$";

    public static string Money(decimal amount, PortfolioCurrency currency) =>
        (amount < 0 ? "-" : string.Empty) + Symbol(currency) + Math.Abs(amount).ToString("N2", Culture);

    public static string Quantity(decimal quantity) => quantity.ToString("#,0.########", Culture);

    public static string Percent(decimal percent) => percent.ToString("0.0", Culture) + "%";

    public static string Rate(decimal rate) => rate.ToString("0.0000", Culture);

    public static string CategoryName(PortfolioCategory category) =>
        category == PortfolioCategory.CryptoExchange ? "交易所" : "链上";
}

/// <summary>录入监控地址时可选的链（<see cref="Chain"/> 为规范链名）。</summary>
public sealed record ChainOption(string Chain, string Name);

/// <summary>品类占比的一行。</summary>
public sealed record AllocationRow(string Name, string ValueText, string ShareText);

/// <summary>
/// 一行持仓的展示模型：价格与市值一律为美元，基准币种不是美元时另给折算后的市值。
/// 未估值的持仓只带名称、来源、数量与未估值原因，价格与市值为空串。
/// </summary>
public sealed class HoldingRow
{
    public HoldingRow(PortfolioHolding holding, PortfolioSnapshot snapshot, decimal? totalInBase)
    {
        var categoryName = PortfolioFormat.CategoryName(holding.Category);
        Name = holding.AssetName;
        Subtitle = holding.DisplayCode == holding.AssetName ? categoryName : $"{holding.DisplayCode} · {categoryName}";
        SourceName = holding.SourceName;
        QuantityText = PortfolioFormat.Quantity(holding.Quantity);
        UnvaluedReason = holding.UnvaluedReason ?? string.Empty;

        if (holding.Price is not { } price || holding.Value is not { } value)
        {
            return;
        }

        PriceText = PortfolioFormat.Symbol(PortfolioCurrency.Usd) + PriceFormatter.Format(price, holding.MarketType, holding.AssetKey);
        ValueText = PortfolioFormat.Money(value, PortfolioCurrency.Usd);

        if (snapshot.ValueInBase(holding) is { } baseValue)
        {
            if (snapshot.BaseCurrency != PortfolioCurrency.Usd)
            {
                BaseValueText = "≈ " + PortfolioFormat.Money(baseValue, snapshot.BaseCurrency);
            }

            if (totalInBase is { } total && total > 0)
            {
                ShareText = PortfolioFormat.Percent(baseValue / total * 100m);
            }
        }
    }

    public string Name { get; }

    /// <summary>资产代码与类别，如“0x6982…1933 · 链上”；代码与名称相同（BTC）时只显示类别。</summary>
    public string Subtitle { get; }

    public string SourceName { get; }

    public string QuantityText { get; }

    public string PriceText { get; } = string.Empty;

    public string ValueText { get; } = string.Empty;

    /// <summary>基准币种不是美元时，持仓折算后的市值，如“≈ ¥216,000.00”；基准为美元或汇率缺失时为空串。</summary>
    public string BaseValueText { get; } = string.Empty;

    public string ShareText { get; } = string.Empty;

    public string UnvaluedReason { get; }
}

/// <summary>监控地址二级页里的一行已监控地址。</summary>
public sealed class WatchAddressRow(WatchAddressEntry entry)
{
    public long Id => entry.Id;

    public string Name => entry.DisplayName;

    public string ChainName => MarketAssistant.DataProviders.Web3.WalletAddress.ToChainDisplayName(entry.Address.Chain);

    public string AddressText => entry.Address.Address;

    public string LabelText => entry.Label ?? string.Empty;
}

/// <summary>来源状态条里的一行；只做状态展示，监控地址的删除在监控地址二级页。</summary>
public sealed class SourceRow(PortfolioSourceStatus status, string valueText)
{
    public string Name => status.Name;

    public string KindText => status.Kind == PortfolioSourceKind.Exchange ? "交易所" : "监控地址";

    public string StateText => status.State switch
    {
        PortfolioSourceState.Ok => "已读取",
        PortfolioSourceState.Skipped => "未参与",
        _ => "读取失败"
    };

    public bool IsOk => status.State == PortfolioSourceState.Ok;

    public bool IsFailed => status.State == PortfolioSourceState.Failed;

    public string Message => status.Message ?? string.Empty;

    /// <summary>该来源已估值部分折算后的市值；没有已估值持仓或汇率缺失时为空串。</summary>
    public string ValueText { get; } = valueText;
}
