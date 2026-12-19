using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Services.Settings;
using MarketAssistant.Trading.Models;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.Services.Trading;

/// <summary>
/// 交易 API 密钥加密存储实现。使用 AES-GCM 加密，密钥从机器信息派生，
/// 存储在独立文件中，与 UserSetting 完全隔离。
/// 首次加载时自动从 UserSetting 迁移已有密钥（仅迁移一次）。
/// </summary>
public sealed class TradingCredentialStore : ITradingCredentialStore
{
    private const string CredentialFileName = "trading-credentials.dat";
    private const string MigrationMarkerFileName = "trading-credentials.migrated";
    private const int SaltSize = 32;
    private const int NonceSize = 12;
    private const int KeySize = 256 / 8;
    private const int TagSize = 16;
    private const int Iterations = 100_000;

    private readonly string _filePath;
    private readonly string _migrationMarkerPath;
    private readonly IUserSettingService? _userSettingService;
    private readonly ILogger<TradingCredentialStore> _logger;
    private readonly object _fileLock = new();

    // UI 线程写入（保存密钥）与后台签名线程读取（每次交易所请求）并发访问，
    // 必须使用并发容器，普通 Dictionary 扩容期间被并发读会抛异常甚至死循环。
    // 键是 (场所, 模式)：币安与 OKX 的 LiveFutures 是不同账户，不能用模式单键。
    private ConcurrentDictionary<(TradingVenue Venue, TradingMode Mode), CredentialEntry> _cache;

    public TradingCredentialStore(
        IUserSettingService userSettingService,
        ILogger<TradingCredentialStore> logger)
        : this(userSettingService, logger, FileSystem.AppDataDirectory)
    {
    }

    internal TradingCredentialStore(
        IUserSettingService userSettingService,
        ILogger<TradingCredentialStore> logger,
        string dataDirectory)
    {
        _logger = logger;
        _userSettingService = userSettingService;
        _filePath = Path.Combine(dataDirectory, CredentialFileName);
        _migrationMarkerPath = Path.Combine(dataDirectory, MigrationMarkerFileName);
        _cache = Load();

        // 首次启动时从 UserSetting 迁移已有密钥
        MigrateFromUserSettingIfNeeded(userSettingService.CurrentSetting);
    }

    public (string ApiKey, string SecretKey) GetCredentials(TradingVenue venue, TradingMode mode)
    {
        if (_cache.TryGetValue((venue, mode), out var entry))
            return (entry.ApiKey, entry.SecretKey);
        return (string.Empty, string.Empty);
    }

    public void SetCredentials(TradingVenue venue, TradingMode mode, string apiKey, string secretKey)
    {
        var key = (venue, mode);
        if (!_cache.TryGetValue(key, out var previous))
            previous = null;

        _cache[key] = new CredentialEntry(apiKey, secretKey);
        try
        {
            Save();
        }
        catch
        {
            if (previous is null)
                _cache.TryRemove(key, out _);
            else
                _cache[key] = previous;
            throw;
        }
    }

    public bool IsConfigured(TradingVenue venue, TradingMode mode)
    {
        if (!_cache.TryGetValue((venue, mode), out var entry))
            return false;
        return !string.IsNullOrEmpty(entry.ApiKey) && !string.IsNullOrEmpty(entry.SecretKey);
    }

    public void ClearCredentials(TradingVenue venue, TradingMode mode)
    {
        var key = (venue, mode);
        if (!_cache.TryRemove(key, out var previous))
            return;

        try
        {
            Save();
        }
        catch
        {
            _cache[key] = previous;
            throw;
        }
    }

    /// <summary>
    /// 首次启动时从 UserSetting 迁移已有 Binance 密钥到加密存储。
    /// 通过标记文件确保只执行一次。
    /// </summary>
    private void MigrateFromUserSettingIfNeeded(UserSetting setting)
    {
        if (File.Exists(_migrationMarkerPath))
        {
            ClearLegacyFuturesTestnetBackupIfMigrated(setting);
            return;
        }

        try
        {
            var migrated = false;

            // 实盘现货/合约共用同一套密钥
            if (!string.IsNullOrEmpty(setting.BinanceApiKey) && !string.IsNullOrEmpty(setting.BinanceSecretKey))
            {
                _cache[(TradingVenue.Binance, TradingMode.LiveSpot)] = new CredentialEntry(setting.BinanceApiKey, setting.BinanceSecretKey);
                _cache[(TradingVenue.Binance, TradingMode.LiveFutures)] = new CredentialEntry(setting.BinanceApiKey, setting.BinanceSecretKey);
                migrated = true;
            }

            // Futures Testnet：独立于现货 Demo，只迁入合约 Testnet 自己的环境。
            var hasLegacyFuturesTestnet = !string.IsNullOrEmpty(setting.BinanceFuturesTestnetApiKey)
                && !string.IsNullOrEmpty(setting.BinanceFuturesTestnetSecretKey);
            if (hasLegacyFuturesTestnet && !IsConfigured(TradingVenue.Binance, TradingMode.FuturesTestnet))
            {
                _cache[(TradingVenue.Binance, TradingMode.FuturesTestnet)] = new CredentialEntry(
                    setting.BinanceFuturesTestnetApiKey, setting.BinanceFuturesTestnetSecretKey);
                migrated = true;
            }

            if (migrated)
            {
                Save();
                _logger.LogInformation("已从 UserSetting 迁移交易 API 密钥到加密存储");
            }

            if (hasLegacyFuturesTestnet)
                ClearLegacyFuturesTestnetBackup();

            // 写入迁移标记，无论是否找到密钥都标记为已处理
            File.WriteAllText(_migrationMarkerPath, DateTime.UtcNow.ToString("O"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "从 UserSetting 迁移交易密钥失败，将在下次启动时重试");
        }
    }

    private void ClearLegacyFuturesTestnetBackupIfMigrated(UserSetting setting)
    {
        if (!string.IsNullOrEmpty(setting.BinanceFuturesTestnetApiKey) &&
            IsConfigured(TradingVenue.Binance, TradingMode.FuturesTestnet))
            ClearLegacyFuturesTestnetBackup();
    }

    private void ClearLegacyFuturesTestnetBackup()
    {
        if (_userSettingService is null)
            return;

        _userSettingService.UpdateSetting(settings =>
        {
            settings.BinanceFuturesTestnetApiKey = string.Empty;
            settings.BinanceFuturesTestnetSecretKey = string.Empty;
        });
    }

    private ConcurrentDictionary<(TradingVenue Venue, TradingMode Mode), CredentialEntry> Load()
    {
        lock (_fileLock)
        {
            try
            {
                if (!File.Exists(_filePath))
                    return new ConcurrentDictionary<(TradingVenue, TradingMode), CredentialEntry>();

                var bytes = File.ReadAllBytes(_filePath);
                return Decrypt(bytes);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "加载交易凭证失败，拒绝用空配置覆盖无法解密的文件");
                throw new FriendlyException("无法读取已保存的交易密钥。请检查当前 Windows 用户和用户目录权限；在恢复访问前不会覆盖原凭证文件。", ex);
            }
        }
    }

    private void Save()
    {
        lock (_fileLock)
        {
            try
            {
                // 以「场所(数值):模式(数值)」为键持久化：成员改名不再使已保存的凭证失效。
                // 旧版本的键是纯模式数值（如 "2"），读取时按币安解释（见 Decrypt）。
                var json = JsonSerializer.Serialize(
                    _cache.ToDictionary(pair => CredentialKey(pair.Key.Venue, pair.Key.Mode), pair => pair.Value));
                var encrypted = Encrypt(json);
                File.WriteAllBytes(_filePath, encrypted);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "保存交易凭证失败");
                throw new FriendlyException("交易密钥保存失败，请检查用户目录是否可写后重试；当前仍保留修改前的密钥。", ex);
            }
        }
    }

    /// <summary>持久化键：<c>场所数值:模式数值</c>。</summary>
    private static string CredentialKey(TradingVenue venue, TradingMode mode) => $"{(int)venue}:{(int)mode}";

    /// <summary>
    /// 解析持久化键。旧文件只有模式数值（如 <c>"2"</c>），那是引入场所维度之前的写法，
    /// 只有币安存在，因此按 <see cref="TradingVenue.Binance"/> 解释——否则升级后用户的币安密钥会全部读不回来。
    /// </summary>
    private static (TradingVenue Venue, TradingMode Mode) ParseCredentialKey(string key)
    {
        var separator = key.IndexOf(':');
        return separator < 0
            ? (TradingVenue.Binance, (TradingMode)int.Parse(key, System.Globalization.CultureInfo.InvariantCulture))
            : ((TradingVenue)int.Parse(key[..separator], System.Globalization.CultureInfo.InvariantCulture),
               (TradingMode)int.Parse(key[(separator + 1)..], System.Globalization.CultureInfo.InvariantCulture));
    }

    private byte[] Encrypt(string plaintext)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = DeriveKey(salt);
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);

        var ciphertext = new byte[plaintextBytes.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(nonce, plaintextBytes, ciphertext, tag);

        // [salt(32)][nonce(12)][tag(16)][ciphertext(N)]
        var result = new byte[SaltSize + NonceSize + tag.Length + ciphertext.Length];
        Buffer.BlockCopy(salt, 0, result, 0, SaltSize);
        Buffer.BlockCopy(nonce, 0, result, SaltSize, NonceSize);
        Buffer.BlockCopy(tag, 0, result, SaltSize + NonceSize, tag.Length);
        Buffer.BlockCopy(ciphertext, 0, result, SaltSize + NonceSize + tag.Length, ciphertext.Length);
        return result;
    }

    private ConcurrentDictionary<(TradingVenue Venue, TradingMode Mode), CredentialEntry> Decrypt(byte[] data)
    {
        if (data.Length < SaltSize + NonceSize + TagSize)
            return new ConcurrentDictionary<(TradingVenue, TradingMode), CredentialEntry>();

        var salt = new byte[SaltSize];
        var nonce = new byte[NonceSize];
        var tag = new byte[TagSize];
        var ciphertext = new byte[data.Length - SaltSize - NonceSize - TagSize];

        Buffer.BlockCopy(data, 0, salt, 0, SaltSize);
        Buffer.BlockCopy(data, SaltSize, nonce, 0, NonceSize);
        Buffer.BlockCopy(data, SaltSize + NonceSize, tag, 0, TagSize);
        Buffer.BlockCopy(data, SaltSize + NonceSize + TagSize, ciphertext, 0, ciphertext.Length);

        var key = DeriveKey(salt);
        var plaintextBytes = new byte[ciphertext.Length];

        using var aes = new AesGcm(key, tag.Length);
        aes.Decrypt(nonce, ciphertext, tag, plaintextBytes);

        var json = Encoding.UTF8.GetString(plaintextBytes);
        // 凭证文件合法取值包含 JSON null（首次使用/未配置），视同空配置；解密失败已在此前抛出
        var entries = JsonSerializer.Deserialize<Dictionary<string, CredentialEntry>>(json)
               ?? [];
        return new ConcurrentDictionary<(TradingVenue, TradingMode), CredentialEntry>(
            entries.Select(pair => KeyValuePair.Create(ParseCredentialKey(pair.Key), pair.Value)));
    }

    /// <summary>
    /// 从机器名、用户名和应用标识派生 AES 密钥，确保不同机器/用户的密钥不同。
    /// </summary>
    private static byte[] DeriveKey(byte[] salt)
    {
        var identity = $"{Environment.MachineName}|{Environment.UserName}|MarketAssistant.Trading";
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(identity), salt, Iterations, HashAlgorithmName.SHA256, KeySize);
    }

    private sealed class CredentialEntry
    {
        public string ApiKey { get; set; } = string.Empty;
        public string SecretKey { get; set; } = string.Empty;

        public CredentialEntry() { }
        public CredentialEntry(string apiKey, string secretKey)
        {
            ApiKey = apiKey;
            SecretKey = secretKey;
        }
    }
}
