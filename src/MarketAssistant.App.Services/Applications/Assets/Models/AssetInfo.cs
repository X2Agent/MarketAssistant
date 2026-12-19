using System.ComponentModel;
using System.Runtime.CompilerServices;
using MarketAssistant.DataProviders.Web3;

namespace MarketAssistant.Applications.Assets.Models;

/// <summary>
/// 通用资产详情信息
/// </summary>
public class AssetInfo : INotifyPropertyChanged
{
    /// <summary>
    /// 资产代码
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>界面展示用的代码：链上代币缩写为 <c>0x6982…1933</c>，其余原样。</summary>
    public string DisplayCode => CryptoAssetRef.ToDisplayCode(Code);

    /// <summary>
    /// 资产名称
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// 市场类型
    /// </summary>
    public MarketType MarketType { get; set; }

    private string _currentPrice = string.Empty;
    /// <summary>
    /// 当前价格
    /// </summary>
    public string CurrentPrice
    {
        get => _currentPrice;
        set => SetProperty(ref _currentPrice, value);
    }

    private string _changePercentage = string.Empty;
    /// <summary>
    /// 涨跌幅百分比
    /// </summary>
    public string ChangePercentage
    {
        get => _changePercentage;
        set => SetProperty(ref _changePercentage, value);
    }

    /// <summary>
    /// 市场标识（如SH、SZ、BTC/USDT等）
    /// </summary>
    public string Market { get; set; } = string.Empty;

    /// <summary>
    /// 所属板块名称（A股特有）
    /// </summary>
    public string? SectorName { get; set; }

    /// <summary>
    /// 市值（虚拟币特有）
    /// </summary>
    public string? MarketCap { get; set; }

    /// <summary>
    /// 24小时交易量（虚拟币特有）
    /// </summary>
    public string? Volume24h { get; set; }

    /// <summary>
    /// 现价数值（从 <see cref="CurrentPrice"/> 解析，去除千分位逗号）。
    /// 供表格视图按数值排序使用；无法解析时为 0。
    /// </summary>
    public decimal PriceValue => TryParseNumber(CurrentPrice);

    /// <summary>
    /// 涨跌幅数值（从 <see cref="ChangePercentage"/> 解析，去除百分号与正号）。
    /// 供表格视图按数值排序使用；无法解析时为 0。
    /// </summary>
    public decimal ChangePercentValue => TryParseNumber(ChangePercentage?.TrimEnd('%'));

    private static decimal TryParseNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var cleaned = text.Replace(",", "").Replace("+", "").Trim();
        return decimal.TryParse(cleaned, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
