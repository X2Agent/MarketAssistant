using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using MarketAssistant.Applications.AlertCenter;
using MarketAssistant.Applications.Arbitrage;
using MarketAssistant.Applications.Portfolio;
using MarketAssistant.Trading.Models;

namespace MarketAssistant.Applications.Settings;

/// <summary>
/// 用户设置类
/// </summary>
public class UserSetting : INotifyPropertyChanged
{
    /// <summary>
    /// 模型服务商 ID（对应 ModelProviderCatalog 中的 Id）
    /// </summary>
    public string ProviderId { get; set; } = "";

    /// <summary>
    /// 按服务商保存模型 ID，切换服务商时恢复各自选择。
    /// </summary>
    public Dictionary<string, string> ProviderModelIds { get; set; } = [];

    /// <summary>
    /// 按服务商保存"分析师角色 → 模型 ID"的分配，用于按角色分级模型
    /// （如协调器用强模型、常规分析师用快模型）。
    /// 结构为 providerId → 分析师类型名（如 FundamentalAnalystAgent）→ modelId；
    /// 未配置或留空的角色回落到 <see cref="ProviderModelIds"/> 中的默认模型。
    /// </summary>
    public Dictionary<string, Dictionary<string, string>> ProviderAnalystModelIds { get; set; } = [];

    public string EmbeddingModelId { get; set; } = "jina-embeddings-v5-text-small";

    public string EmbeddingEndpoint { get; set; } = "https://api.jina.ai";

    [JsonIgnore]
    public string EmbeddingApiKey { get; set; } = "";

    /// <summary>
    /// 按服务商保存自定义 Endpoint，空值表示使用目录默认地址。
    /// </summary>
    public Dictionary<string, string> ProviderEndpoints { get; set; } = [];

    /// <summary>
    /// 按服务商 ID 存储各自的 API Key
    /// </summary>
    [JsonIgnore]
    public Dictionary<string, string> ProviderApiKeys { get; set; } = [];

    private bool _loadKnowledge;
    public bool LoadKnowledge
    {
        get => _loadKnowledge;
        set => SetProperty(ref _loadKnowledge, value);
    }

    [JsonIgnore]
    public const string VectorCollectionName = "knowledge";

    private string _knowledgeFileDirectory = "";
    public string KnowledgeFileDirectory
    {
        get => _knowledgeFileDirectory;
        set => SetProperty(ref _knowledgeFileDirectory, value);
    }

    /// <summary>
    /// 是否显示桌面通知。默认开启，避免新安装用户创建告警后无感知。
    /// </summary>
    public bool Notification { get; set; } = true;

    /// <summary>是否启用告警免打扰时段（Critical 不受免打扰限制）。</summary>
    private bool _alertQuietHoursEnabled;
    public bool AlertQuietHoursEnabled
    {
        get => _alertQuietHoursEnabled;
        set => SetProperty(ref _alertQuietHoursEnabled, value);
    }

    /// <summary>免打扰起始小时（本地时间 0-23）。</summary>
    private int _alertQuietStartHour = 23;
    public int AlertQuietStartHour
    {
        get => _alertQuietStartHour;
        set => SetProperty(ref _alertQuietStartHour, Math.Clamp(value, 0, 23));
    }

    /// <summary>免打扰结束小时（本地时间 0-23，支持跨零点区间）。</summary>
    private int _alertQuietEndHour = 7;
    public int AlertQuietEndHour
    {
        get => _alertQuietEndHour;
        set => SetProperty(ref _alertQuietEndHour, Math.Clamp(value, 0, 23));
    }

    /// <summary>是否启用飞书告警通道（自定义机器人推送）。</summary>
    private bool _feishuWebhookEnabled;
    public bool FeishuWebhookEnabled
    {
        get => _feishuWebhookEnabled;
        set => SetProperty(ref _feishuWebhookEnabled, value);
    }

    /// <summary>
    /// 飞书自定义机器人 Webhook 地址（含 token，按密钥管理，不写入普通设置文件）。
    /// </summary>
    [JsonIgnore]
    public string FeishuWebhookUrl { get; set; } = "";

    /// <summary>飞书机器人签名校验密钥（可选，启用签名校验时必填）。</summary>
    [JsonIgnore]
    public string FeishuWebhookSecret { get; set; } = "";

    /// <summary>飞书通道接收的最低告警级别（默认仅警告及以上）。</summary>
    private AlertLevel _feishuMinAlertLevel = AlertLevel.Warning;
    public AlertLevel FeishuMinAlertLevel
    {
        get => _feishuMinAlertLevel;
        set => SetProperty(ref _feishuMinAlertLevel, value);
    }

    [JsonIgnore]
    public string ZhiTuApiToken { get; set; } = "";

    /// <summary>
    /// 主题模式：Default=跟随系统, Light=浅色, Dark=深色
    /// </summary>
    private string _themeMode = "Default";
    public string ThemeMode
    {
        get => _themeMode;
        set => SetProperty(ref _themeMode, value);
    }

    /// <summary>主窗口功能导览是否已完成或主动跳过；字段名沿用旧版本以兼容现有设置文件。</summary>
    public bool OnboardingCompleted { get; set; }

    /// <summary>
    /// 当前市场类型
    /// </summary>
    private MarketType _currentMarketType = MarketType.AShare;
    public MarketType CurrentMarketType
    {
        get => _currentMarketType;
        set => SetProperty(ref _currentMarketType, value);
    }

    /// <summary>
    /// 当前交易环境模式。
    /// </summary>
    /// <remarks>
    /// 属性名保持 <c>CryptoTradingMode</c> 不变：该字段以属性名持久化到 <c>UserSetting.json</c>，
    /// 改名会导致既有用户的交易模式配置读不回来。枚举本身以<b>数值</b>序列化
    /// （未启用 <c>JsonStringEnumConverter</c>），且数值未变，故类型由交易所耦合的
    /// <c>CryptoTradingMode</c> 提升为市场无关的 <see cref="MarketAssistant.Trading.Models.TradingMode"/>
    /// 对存量用户完全兼容。
    /// </remarks>
    private TradingMode _cryptoTradingMode = TradingMode.LiveSpot;
    public TradingMode CryptoTradingMode
    {
        get => _cryptoTradingMode;
        set => SetProperty(ref _cryptoTradingMode, value);
    }

    /// <summary>
    /// 当前交易场所。与 <see cref="CryptoTradingMode"/> 一起构成完整的交易环境
    /// （见 <see cref="TradingEnvironment"/>）。
    /// </summary>
    /// <remarks>
    /// 以属性名持久化，新增属性缺省取默认值，老用户零迁移（默认币安，行为与升级前一致）。
    /// </remarks>
    private TradingVenue _cryptoTradingVenue = TradingVenue.Binance;
    public TradingVenue CryptoTradingVenue
    {
        get => _cryptoTradingVenue;
        set => SetProperty(ref _cryptoTradingVenue, value);
    }

    /// <summary>
    /// CoinGecko API 密钥（Demo 版免费，需在 https://www.coingecko.com/api/dashboard 注册获取）
    /// /coins/markets 等端点现要求携带 Demo Key，留空可能导致虚拟币筛选失败
    /// </summary>
    [JsonIgnore]
    public string CoinGeckoApiKey { get; set; } = "";

    /// <summary>
    /// Binance API Key（交易功能必须）
    /// </summary>
    [JsonIgnore]
    public string BinanceApiKey { get; set; } = "";

    /// <summary>
    /// Binance Secret Key（交易功能必须）
    /// </summary>
    [JsonIgnore]
    public string BinanceSecretKey { get; set; } = "";

    /// <summary>
    /// Binance Futures Testnet API Key（在 demo-fapi.binance.com 生成）
    /// </summary>
    /// <remarks>
    /// 仅用于读取旧版本明文设置并转入安全存储；普通设置文件不再序列化这两个属性。
    /// </remarks>
    [JsonIgnore]
    public string BinanceFuturesTestnetApiKey { get; set; } = "";

    /// <summary>
    /// Binance Futures Testnet Secret Key
    /// </summary>
    [JsonIgnore]
    public string BinanceFuturesTestnetSecretKey { get; set; } = "";

    /// <summary>
    /// 日志文件路径
    /// </summary>
    private string _logPath = "";
    public string LogPath
    {
        get => _logPath;
        set => SetProperty(ref _logPath, value);
    }

    private bool _enableWebSearch;
    /// <summary>
    /// 是否启用Web Search功能
    /// </summary>
    public bool EnableWebSearch
    {
        get => _enableWebSearch;
        set => SetProperty(ref _enableWebSearch, value);
    }

    /// <summary>
    /// Web Search API Key
    /// </summary>
    [JsonIgnore]
    public string WebSearchApiKey { get; set; } = "";

    /// <summary>
    /// Web Search服务商
    /// </summary>
    private string _webSearchProvider = "Brave";
    public string WebSearchProvider
    {
        get => _webSearchProvider;
        set => SetProperty(ref _webSearchProvider, value);
    }

    /// <summary>
    /// 启用的分析师角色字典 Key: AgentName, Value: IsEnabled
    /// </summary>
    public Dictionary<string, bool> EnabledAnalystRoles { get; set; } = [];

    /// <summary>
    /// 是否启用每日 AI 简报功能。简报是唯一"用户未主动点击也会产生模型调用与费用"
    /// 的路径，必须由用户显式掌控。关闭后连手动生成也不可用。
    /// </summary>
    private bool _enableDailyBriefing = true;
    public bool EnableDailyBriefing
    {
        get => _enableDailyBriefing;
        set => SetProperty(ref _enableDailyBriefing, value);
    }

    /// <summary>
    /// 是否在自选股 AI 综合评级变化时发送告警（评级下调为警告、上调为提示）。
    /// </summary>
    private bool _enableRatingChangeAlert = true;
    public bool EnableRatingChangeAlert
    {
        get => _enableRatingChangeAlert;
        set => SetProperty(ref _enableRatingChangeAlert, value);
    }

    private InvestmentPreference _investmentPreference = new();
    public InvestmentPreference InvestmentPreference
    {
        get => _investmentPreference;
        set => SetProperty(ref _investmentPreference, value);
    }

    /// <summary>套利雷达设置（默认关闭）。由雷达页即时编辑与持久化，不在设置页草稿中编辑。</summary>
    public ArbitrageRadarSetting ArbitrageRadar { get; set; } = new();

    /// <summary>资产总览设置（基准币种）。由总览页即时编辑与持久化，不在设置页草稿中编辑。</summary>
    public PortfolioSetting Portfolio { get; set; } = new();

    /// <summary>
    /// 深拷贝一份独立副本。
    /// 设置页编辑必须基于副本（草稿模式）：直接编辑单例本体会让未保存的修改
    /// （如交易模式改为实盘、半填的密钥）随任何一次切市场的整体落盘而静默生效。
    /// 不能用 JSON 往返实现——密钥字段带 [JsonIgnore]，序列化会丢失。
    /// </summary>
    public UserSetting Clone()
    {
        var clone = new UserSetting
        {
            ProviderId = ProviderId,
            EmbeddingModelId = EmbeddingModelId,
            EmbeddingEndpoint = EmbeddingEndpoint,
            EmbeddingApiKey = EmbeddingApiKey,
            ProviderApiKeys = new Dictionary<string, string>(ProviderApiKeys, StringComparer.Ordinal),
            ProviderModelIds = new Dictionary<string, string>(ProviderModelIds, StringComparer.Ordinal),
            ProviderAnalystModelIds = ProviderAnalystModelIds.ToDictionary(
                entry => entry.Key,
                entry => new Dictionary<string, string>(entry.Value, StringComparer.Ordinal),
                StringComparer.Ordinal),
            ProviderEndpoints = new Dictionary<string, string>(ProviderEndpoints, StringComparer.Ordinal),
            LoadKnowledge = LoadKnowledge,
            KnowledgeFileDirectory = KnowledgeFileDirectory,
            Notification = Notification,
            AlertQuietHoursEnabled = AlertQuietHoursEnabled,
            AlertQuietStartHour = AlertQuietStartHour,
            AlertQuietEndHour = AlertQuietEndHour,
            FeishuWebhookEnabled = FeishuWebhookEnabled,
            FeishuWebhookUrl = FeishuWebhookUrl,
            FeishuWebhookSecret = FeishuWebhookSecret,
            FeishuMinAlertLevel = FeishuMinAlertLevel,
            ZhiTuApiToken = ZhiTuApiToken,
            ThemeMode = ThemeMode,
            OnboardingCompleted = OnboardingCompleted,
            CurrentMarketType = CurrentMarketType,
            CryptoTradingMode = CryptoTradingMode,
            CryptoTradingVenue = CryptoTradingVenue,
            CoinGeckoApiKey = CoinGeckoApiKey,
            BinanceApiKey = BinanceApiKey,
            BinanceSecretKey = BinanceSecretKey,
            BinanceFuturesTestnetApiKey = BinanceFuturesTestnetApiKey,
            BinanceFuturesTestnetSecretKey = BinanceFuturesTestnetSecretKey,
            LogPath = LogPath,
            EnableWebSearch = EnableWebSearch,
            WebSearchApiKey = WebSearchApiKey,
            WebSearchProvider = WebSearchProvider,
            EnabledAnalystRoles = new Dictionary<string, bool>(EnabledAnalystRoles, StringComparer.Ordinal),
            EnableDailyBriefing = EnableDailyBriefing,
            EnableRatingChangeAlert = EnableRatingChangeAlert,
            InvestmentPreference = InvestmentPreference.Clone(),
            ArbitrageRadar = ArbitrageRadar.Clone(),
            Portfolio = Portfolio.Clone()
        };
        return clone;
    }

    #region INotifyPropertyChanged Implementation

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    #endregion
}