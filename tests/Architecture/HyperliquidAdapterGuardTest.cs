using System.Reflection;
using System.Text.RegularExpressions;

namespace TestMarketAssistant.Architecture;

/// <summary>
/// Hyperliquid 适配器的资金安全护栏：SDK 是第三方代码，覆盖提现 / 转账 / 授权 / 金库等本应用绝不应触碰的动作。
/// 这里把「只用交易所白名单里的少数几个读写接口」固化为可执行规则——新增任何 SDK 调用都必须在此显式登记。
/// </summary>
[TestClass]
[TestCategory("Unit")]
public sealed partial class HyperliquidAdapterGuardTest
{
    private const string AdapterFolder = "src/MarketAssistant.App.Services/Trading/Exchanges/Hyperliquid/";

    /// <summary>适配器允许调用的 SDK 接口（账户查询含只读的资金费流水、行情元数据、订单读写、杠杆）。不含任何资金转移 / 授权类动作。</summary>
    private static readonly string[] AllowedSdkCalls =
    [
        "FuturesApi.Account.GetAccountInfoAsync",
        "FuturesApi.Account.GetUserAbstractionStateAsync",
        "FuturesApi.Account.GetExtraAgentsAsync",
        "FuturesApi.Account.GetFundingHistoryAsync",
        "FuturesApi.ExchangeData.GetExchangeInfoAndTickersAsync",
        "FuturesApi.Trading.GetOpenOrdersExtendedAsync",
        "FuturesApi.Trading.GetOrderAsync",
        "FuturesApi.Trading.GetUserTradesAsync",
        "FuturesApi.Trading.PlaceOrderAsync",
        "FuturesApi.Trading.CancelOrderAsync",
        "FuturesApi.Trading.SetLeverageAsync"
    ];

    private static string RepositoryRoot { get; } = LocateRepositoryRoot();

    [TestMethod]
    public void AdapterFolder_ShouldOnlyCallTheWhitelistedSdkMembers()
    {
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(RepositoryRoot, AdapterFolder), "*.cs"))
        {
            var source = File.ReadAllText(file);
            foreach (Match call in SdkCallPattern().Matches(source))
            {
                var member = $"{call.Groups["api"].Value}.{call.Groups["area"].Value}.{call.Groups["method"].Value}";
                if (!AllowedSdkCalls.Contains(member))
                    violations.Add($"{Path.GetFileName(file)}: {member}");
            }

            if (source.Contains("SocketClient", StringComparison.Ordinal))
                violations.Add($"{Path.GetFileName(file)}: 适配器只走 REST，不得使用 WebSocket 客户端");
        }

        Assert.IsEmpty(violations, "出现了白名单之外的 SDK 调用（提现 / 转账 / 授权 / 金库类动作绝不能进入本应用）：\n  " + string.Join("\n  ", violations));
    }

    [TestMethod]
    public void AdapterFolder_ShouldActuallyUseTheWhitelist_SoTheGuardCannotPassVacuously()
    {
        var used = Directory.EnumerateFiles(Path.Combine(RepositoryRoot, AdapterFolder), "*.cs")
            .SelectMany(file => SdkCallPattern().Matches(File.ReadAllText(file)).Select(
                call => $"{call.Groups["api"].Value}.{call.Groups["area"].Value}.{call.Groups["method"].Value}"))
            .Distinct()
            .ToList();

        CollectionAssert.AreEquivalent(AllowedSdkCalls, used, "白名单与实际调用必须一致：多出的条目要删，缺失说明正则失效");
    }

    [TestMethod]
    public void OnlyTheAdapterFolder_ShouldReferenceTheHyperliquidSdk()
    {
        var leaks = new List<string>();
        foreach (var file in EnumerateSourceFiles())
        {
            var relative = Path.GetRelativePath(RepositoryRoot, file).Replace('\\', '/');
            if (relative.StartsWith(AdapterFolder, StringComparison.Ordinal))
                continue;

            if (HyperliquidSdkNamespace().IsMatch(File.ReadAllText(file)))
                leaks.Add(relative);
        }

        Assert.IsEmpty(leaks, "SDK 类型不得泄漏出适配器目录（上层只认 IExchangeClient 与凭证存储接口）：\n  " + string.Join("\n  ", leaks));
    }

    [GeneratedRegex(@"\.(?<api>FuturesApi|SpotApi)\s*\.\s*(?<area>\w+)\s*\.\s*(?<method>\w+)")]
    private static partial Regex SdkCallPattern();

    [GeneratedRegex(@"\bHyperLiquid\.Net\b")]
    private static partial Regex HyperliquidSdkNamespace();

    private static IEnumerable<string> EnumerateSourceFiles() =>
        Directory.EnumerateFiles(Path.Combine(RepositoryRoot, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file =>
            {
                var normalized = file.Replace('\\', '/');
                return !normalized.Contains("/bin/", StringComparison.Ordinal) && !normalized.Contains("/obj/", StringComparison.Ordinal);
            });

    private static string LocateRepositoryRoot()
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!);
        while (!File.Exists(Path.Combine(directory.FullName, "MarketAssistant.slnx")))
            directory = directory.Parent!;

        return directory.FullName;
    }
}
