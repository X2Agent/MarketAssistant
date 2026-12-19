using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Applications.Crypto;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.Services.Trading;
using MarketAssistant.Services.Trading.Exchanges.Hyperliquid;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels.Trading;

/// <summary>
/// 交易台的二级页面「交易所接入」：交易场所、模式与 API 密钥。
/// 按「场所 × 模式」隔离密钥，密钥通过 ITradingCredentialStore 加密存储。
/// </summary>
/// <remarks>
/// 每个已配置密钥的环境各自独立运行；这里选中的环境只是「默认环境」（页签栏右侧的环境标签就是它：
/// 新建策略与页面筛选默认落在它上面），所以这页不挂在任何页签下，
/// 由交易台页签栏右侧的入口经 NavigationMessage("ExchangeConnection") 打开。
/// 币安的实盘现货与实盘合约共用同一套 binance.com 账户密钥，因此合并为一行；
/// OKX 是独立账户，密钥按模式单独保存，不与币安的任何一组联动。
/// Hyperliquid 与 OKX 一样只做合约，主网对应实盘、测试网对应模拟，两个网络的账户与凭证互相独立；
/// 凭证不是 API Key 而是「主账户地址 + Agent 钱包私钥」，保存时联网核对，所以走独立的表单与命令。
/// </remarks>
public partial class ApiKeyConfigViewModel : ViewModelBase
{
    private readonly ITradingCredentialStore _credentialStore;
    private readonly IHyperliquidCredentialStore _hyperliquidCredentialStore;
    private readonly TradingEnvironmentService _tradingEnvironmentService;
    private readonly INotificationService _notificationService;
    private readonly IDialogService _dialogService;

    public override string Title => "交易所接入";

    /// <summary>可选场所。币安支持四种模式，OKX 与 Hyperliquid 只做合约（实盘 / 模拟）。</summary>
    public ObservableCollection<TradingVenue> Venues { get; } = [TradingVenue.Binance, TradingVenue.Okx, TradingVenue.Hyperliquid];

    [ObservableProperty]
    private TradingVenue _selectedVenue;

    /// <summary>当前场所下可选的模式（由场所决定，OKX 只有合约）。</summary>
    public ObservableCollection<TradingMode> TradingModes { get; } = [];

    [ObservableProperty]
    private TradingMode _selectedMode;

    [ObservableProperty]
    private string _apiKey = string.Empty;

    [ObservableProperty]
    private string _secretKey = string.Empty;

    /// <summary>OKX 必需的第三段凭证（Passphrase）。币安不使用；存储时与 Secret Key 合并。</summary>
    [ObservableProperty]
    private string _passphrase = string.Empty;

    /// <summary>当前场所是否需要 Passphrase（仅 OKX）。</summary>
    public bool NeedsPassphrase => SelectedVenue == TradingVenue.Okx;

    /// <summary>Hyperliquid 没有 API Key，凭证表单整体换成「主账户地址 + Agent 私钥」。</summary>
    public bool IsHyperliquidSelected => SelectedVenue == TradingVenue.Hyperliquid;

    [ObservableProperty]
    private string _hyperliquidAccountAddress = string.Empty;

    [ObservableProperty]
    private string _hyperliquidAgentPrivateKey = string.Empty;

    /// <summary>
    /// Hyperliquid 的主网与测试网是两个独立网络（网址不同），Agent 的批准按网络分开：
    /// 凭证引导必须说清当前模式对应哪一个网络。
    /// </summary>
    public string HyperliquidNetworkHint => SelectedMode == TradingMode.LiveFutures
        ? "当前是主网：请在 app.hyperliquid.xyz 的 API 页面操作，由持有真实资金的主账户批准 Agent 钱包。"
        : "当前是测试网：请在 app.hyperliquid-testnet.xyz 的 API 页面操作。Agent 的批准按网络分开，主网批准过的 Agent 不能用于测试网。";

    /// <summary>实盘环境的风险提示：币安与 OKX 靠 API Key 权限收口，Hyperliquid 靠 Agent 钱包的能力边界。</summary>
    public string LiveModeWarning => IsHyperliquidSelected
        ? "实盘环境将使用真实资金进行交易。Agent 钱包只能下单、撤单与调杠杆，不能提现或转账，主钱包私钥不会进入本应用；建议使用专用账户并控制投入金额。"
        : "实盘环境将使用真实资金进行交易。请确认 API Key 只开启交易权限、不要开启提现权限，并建议绑定 IP 白名单。";

    [ObservableProperty]
    private string _modeDescription = string.Empty;

    /// <summary>
    /// 各交易环境的密钥配置状态（用于显示已配置/未配置标记）
    /// </summary>
    public ObservableCollection<CredentialStatus> CredentialStatuses { get; } = [];

    /// <summary>当前选择是否为实盘模式（真实资金）。</summary>
    public bool IsLiveMode => SelectedMode is TradingMode.LiveSpot or TradingMode.LiveFutures;

    public ApiKeyConfigViewModel(
        ITradingCredentialStore credentialStore,
        IHyperliquidCredentialStore hyperliquidCredentialStore,
        TradingEnvironmentService tradingEnvironmentService,
        INotificationService notificationService,
        IDialogService dialogService,
        ILogger<ApiKeyConfigViewModel> logger)
        : base(logger)
    {
        _credentialStore = credentialStore;
        _hyperliquidCredentialStore = hyperliquidCredentialStore;
        _tradingEnvironmentService = tradingEnvironmentService;
        _notificationService = notificationService;
        _dialogService = dialogService;

        var current = _tradingEnvironmentService.DefaultEnvironment;
        _selectedVenue = current.Venue;
        RebuildModes(current.Venue, current.Mode);
        RefreshCredentialStatuses();
        LoadCredentials();
    }

    partial void OnSelectedVenueChanged(TradingVenue value)
    {
        RebuildModes(value, value == TradingVenue.Binance ? TradingMode.LiveSpot : TradingMode.LiveFutures);
        LoadCredentials();
        OnPropertyChanged(nameof(IsLiveMode));
        OnPropertyChanged(nameof(NeedsPassphrase));
        OnPropertyChanged(nameof(IsHyperliquidSelected));
        OnPropertyChanged(nameof(LiveModeWarning));
    }

    partial void OnSelectedModeChanged(TradingMode value)
    {
        LoadCredentials();
        ModeDescription = TradingEnvironmentService.GetDescription(new TradingEnvironment(SelectedVenue, value));
        OnPropertyChanged(nameof(IsLiveMode));
        OnPropertyChanged(nameof(HyperliquidNetworkHint));
    }

    [RelayCommand]
    private void Save()
    {
        SafeExecute(() =>
        {
            if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(SecretKey))
            {
                _notificationService.ShowWarning("API Key 和 Secret Key 不能为空");
                return;
            }

            // OKX 需要第三段凭证（Passphrase）；缺了会在下单时被交易所拒绝，不如在保存时就拦下
            if (NeedsPassphrase && string.IsNullOrWhiteSpace(Passphrase))
            {
                _notificationService.ShowWarning("OKX 需要填写 Passphrase（创建 API Key 时设置的口令）");
                return;
            }

            // 币安不需要 Passphrase，存原文；OKX 把 Passphrase 拼在 Secret 后面（存储只有两段）
            var secretToStore = NeedsPassphrase
                ? OkxAuthService.CombineSecret(SecretKey.Trim(), Passphrase.Trim())
                : SecretKey.Trim();

            _credentialStore.SetCredentials(SelectedVenue, SelectedMode, ApiKey.Trim(), secretToStore);

            // 币安实盘现货/合约共用同一套 binance.com 账户密钥，联动写入避免重复配置。
            // OKX 不存在这种共用关系，不要跟着联动。
            if (SelectedVenue == TradingVenue.Binance && IsLiveMode)
            {
                var pairedMode = SelectedMode == TradingMode.LiveSpot
                    ? TradingMode.LiveFutures
                    : TradingMode.LiveSpot;
                _credentialStore.SetCredentials(TradingVenue.Binance, pairedMode, ApiKey.Trim(), secretToStore);
            }

            RefreshCredentialStatuses();
            _notificationService.ShowSuccess($"{DisplayNameOf(SelectedVenue, SelectedMode)} 密钥已加密保存");
            Logger?.LogInformation("交易密钥已保存：{Venue}/{Mode}", SelectedVenue, SelectedMode);
        }, "保存密钥");
    }

    [RelayCommand]
    private async Task ClearAsync()
    {
        var confirmed = await _dialogService.ShowConfirmationAsync(
            "清除 API 密钥",
            $"将清除「{DisplayNameOf(SelectedVenue, SelectedMode)}」的 API Key 与 Secret Key。\n\n" +
            "清除后无法恢复，需重新输入才能继续使用。",
            "清除",
            "取消",
            destructive: true);
        if (!confirmed)
            return;

        SafeExecute(() =>
        {
            _credentialStore.ClearCredentials(SelectedVenue, SelectedMode);

            // 币安实盘现货/合约共享密钥，清除时联动清除配对模式
            if (SelectedVenue == TradingVenue.Binance && IsLiveMode)
            {
                var pairedMode = SelectedMode == TradingMode.LiveSpot
                    ? TradingMode.LiveFutures
                    : TradingMode.LiveSpot;
                _credentialStore.ClearCredentials(TradingVenue.Binance, pairedMode);
            }

            ApiKey = string.Empty;
            SecretKey = string.Empty;
            Passphrase = string.Empty;
            RefreshCredentialStatuses();
            _notificationService.ShowSuccess("密钥已清除");
            Logger?.LogInformation("交易密钥已清除：{Venue}/{Mode}", SelectedVenue, SelectedMode);
        }, "清除密钥");
    }

    [RelayCommand]
    private async Task SaveHyperliquidAsync()
    {
        await SafeExecuteAsync(async () =>
        {
            // 地址格式、私钥格式、Agent 是否已被主账户批准、账户模式，都在 SaveAsync 里一次校验，失败以 FriendlyException 抛出
            await _hyperliquidCredentialStore.SaveAsync(SelectedMode, HyperliquidAccountAddress, HyperliquidAgentPrivateKey);
            RefreshCredentialStatuses();
            _notificationService.ShowSuccess($"{DisplayNameOf(TradingVenue.Hyperliquid, SelectedMode)} 的 Agent 钱包凭证已验证并加密保存");
            Logger?.LogInformation("Hyperliquid 凭证已保存：{Mode}", SelectedMode);
        }, "保存 Hyperliquid 凭证");
    }

    [RelayCommand]
    private async Task ClearHyperliquidAsync()
    {
        var confirmed = await _dialogService.ShowConfirmationAsync(
            "清除 Hyperliquid 凭证",
            "将清除已保存的主账户地址与 Agent 钱包私钥。\n\n" +
            "清除后无法恢复，需重新输入才能继续使用；Agent 钱包本身仍在 Hyperliquid 账户里，可在网页的 API 页面撤销。",
            "清除",
            "取消",
            destructive: true);
        if (!confirmed)
            return;

        SafeExecute(() =>
        {
            _hyperliquidCredentialStore.Clear(SelectedMode);
            HyperliquidAccountAddress = string.Empty;
            HyperliquidAgentPrivateKey = string.Empty;
            RefreshCredentialStatuses();
            _notificationService.ShowSuccess("Hyperliquid 凭证已清除");
            Logger?.LogInformation("Hyperliquid 凭证已清除：{Mode}", SelectedMode);
        }, "清除 Hyperliquid 凭证");
    }

    /// <summary>
    /// 把选中的环境设为默认环境。只改变页面筛选与新建策略的默认值，不影响任何环境里正在运行的监控与订单，
    /// 所以不需要二次确认；实盘风险由「在实盘环境启动 / 创建策略」时的确认承担。
    /// </summary>
    [RelayCommand]
    private void SetDefaultEnvironment()
    {
        SafeExecute(() =>
        {
            _tradingEnvironmentService.ApplyDefaultEnvironment(new TradingEnvironment(SelectedVenue, SelectedMode));
            _notificationService.ShowSuccess($"已将 {DisplayNameOf(SelectedVenue, SelectedMode)} 设为默认环境");
        }, "设置默认环境");
    }

    /// <summary>按场所重建可选模式（OKX 只做合约）。</summary>
    private void RebuildModes(TradingVenue venue, TradingMode preferred)
    {
        TradingModes.Clear();
        foreach (var mode in TradingEnvironmentService.SupportedModesOf(venue))
        {
            TradingModes.Add(mode);
        }

        SelectedMode = TradingModes.Contains(preferred) ? preferred : TradingModes[0];
    }

    private void LoadCredentials()
    {
        if (TradingModes.Count == 0)
            return;

        ModeDescription = TradingEnvironmentService.GetDescription(new TradingEnvironment(SelectedVenue, SelectedMode));

        if (SelectedVenue == TradingVenue.Hyperliquid)
        {
            var hyperliquidCredential = _hyperliquidCredentialStore.Load(SelectedMode);
            HyperliquidAccountAddress = hyperliquidCredential?.AccountAddress ?? string.Empty;
            HyperliquidAgentPrivateKey = hyperliquidCredential?.AgentPrivateKey ?? string.Empty;
            return;
        }

        // 币安实盘现货/合约共享密钥，统一直接从 LiveSpot 加载；测试网现货与合约凭证相互独立。
        var loadMode = SelectedVenue == TradingVenue.Binance && SelectedMode == TradingMode.LiveFutures
            ? TradingMode.LiveSpot
            : SelectedMode;

        var (apiKey, stored) = _credentialStore.GetCredentials(SelectedVenue, loadMode);
        ApiKey = apiKey;

        // OKX 的 Passphrase 与 Secret 存在同一字段里，读回来要拆开显示
        if (SelectedVenue == TradingVenue.Okx)
        {
            var (secret, passphrase) = OkxAuthService.SplitSecret(stored);
            SecretKey = secret;
            Passphrase = passphrase;
        }
        else
        {
            SecretKey = stored;
            Passphrase = string.Empty;
        }
    }

    private void RefreshCredentialStatuses()
    {
        CredentialStatuses.Clear();

        // 币安实盘现货/合约共享密钥，合并为一行显示
        CredentialStatuses.Add(new CredentialStatus
        {
            Venue = TradingVenue.Binance,
            Mode = TradingMode.LiveSpot,
            DisplayName = "Binance 实盘（现货 + 合约共享）",
            IsConfigured = _credentialStore.IsConfigured(TradingVenue.Binance, TradingMode.LiveSpot)
                           && _credentialStore.IsConfigured(TradingVenue.Binance, TradingMode.LiveFutures)
        });

        AddBinanceTestEnvironmentStatus(TradingMode.SpotDemo, "Binance 现货 Demo");
        AddBinanceTestEnvironmentStatus(TradingMode.FuturesTestnet, "Binance 合约 Testnet");

        // OKX 只有合约：实盘与模拟盘各自一组密钥
        CredentialStatuses.Add(new CredentialStatus
        {
            Venue = TradingVenue.Okx,
            Mode = TradingMode.LiveFutures,
            DisplayName = "OKX 实盘合约",
            IsConfigured = _credentialStore.IsConfigured(TradingVenue.Okx, TradingMode.LiveFutures)
        });

        CredentialStatuses.Add(new CredentialStatus
        {
            Venue = TradingVenue.Okx,
            Mode = TradingMode.FuturesTestnet,
            DisplayName = "OKX 模拟合约",
            IsConfigured = _credentialStore.IsConfigured(TradingVenue.Okx, TradingMode.FuturesTestnet)
        });

        // Hyperliquid 只有永续：主网（实盘）与测试网（模拟）各一组 Agent 钱包凭证
        CredentialStatuses.Add(new CredentialStatus
        {
            Venue = TradingVenue.Hyperliquid,
            Mode = TradingMode.LiveFutures,
            DisplayName = "Hyperliquid 实盘永续（Agent 钱包）",
            IsConfigured = _hyperliquidCredentialStore.Load(TradingMode.LiveFutures) is not null
        });

        CredentialStatuses.Add(new CredentialStatus
        {
            Venue = TradingVenue.Hyperliquid,
            Mode = TradingMode.FuturesTestnet,
            DisplayName = "Hyperliquid 测试网永续（Agent 钱包）",
            IsConfigured = _hyperliquidCredentialStore.Load(TradingMode.FuturesTestnet) is not null
        });
    }

    private void AddBinanceTestEnvironmentStatus(TradingMode mode, string displayName) =>
        CredentialStatuses.Add(new CredentialStatus
        {
            Venue = TradingVenue.Binance,
            Mode = mode,
            DisplayName = displayName,
            IsConfigured = _credentialStore.IsConfigured(TradingVenue.Binance, mode)
        });

    /// <summary>密钥组的显示名（实盘合并行用组名，其余用环境显示名）。</summary>
    private static string DisplayNameOf(TradingVenue venue, TradingMode mode) =>
        (venue, mode) == (TradingVenue.Binance, TradingMode.LiveSpot) ||
        (venue, mode) == (TradingVenue.Binance, TradingMode.LiveFutures)
            ? "Binance 实盘（现货 + 合约）"
            : TradingEnvironmentService.GetDisplayName(new TradingEnvironment(venue, mode));
}

/// <summary>
/// 单个交易环境的密钥配置状态
/// </summary>
public class CredentialStatus
{
    public TradingVenue Venue { get; set; }
    public TradingMode Mode { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public bool IsConfigured { get; set; }
    public string StatusText => IsConfigured ? "已配置" : "未配置";
}
