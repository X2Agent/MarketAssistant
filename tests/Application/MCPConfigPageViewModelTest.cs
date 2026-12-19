using MarketAssistant.Applications.Settings;
using MarketAssistant.Services.Agents.Analysts;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Mcp;
using MarketAssistant.Services.Notification;
using MarketAssistant.ViewModels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TestMarketAssistant.Infrastructure;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class MCPConfigPageViewModelTest
{
    [TestMethod]
    [TestCategory("Unit")]
    [DataRow(1, false, McpTestStatusKind.Success, DisplayName = "Tools found")]
    [DataRow(0, false, McpTestStatusKind.Warning, DisplayName = "No tools")]
    [DataRow(0, true, McpTestStatusKind.Failed, DisplayName = "Connection failure")]
    public async Task TestConnection_Result_ShouldExposeExplicitStatusKind(
        int toolCount, bool fails, McpTestStatusKind expected)
    {
        var (viewModel, mcpService) = CreateViewModel();
        var setup = mcpService.Setup(s => s.GetAIToolsAsync(
            It.IsAny<IEnumerable<MCPServerConfig>>(), It.IsAny<CancellationToken>()));
        if (fails)
        {
            setup.ThrowsAsync(new InvalidOperationException("connection failed"));
        }
        else
        {
            setup.ReturnsAsync(Enumerable.Range(0, toolCount).Select(_ => Mock.Of<AITool>()).ToList());
        }
        viewModel.AddServerCommand.Execute(null);
        viewModel.Name = "Test server";
        viewModel.Command = "npx";

        await viewModel.TestConnectionCommand.ExecuteAsync(null);

        Assert.AreEqual(expected, viewModel.TestStatusKind);
        Assert.IsFalse(viewModel.IsTesting);
        Assert.IsFalse(string.IsNullOrWhiteSpace(viewModel.TestStatus));
        Assert.AreEqual(expected == McpTestStatusKind.Success, viewModel.IsTestStatusSuccessful);
        Assert.AreEqual(expected == McpTestStatusKind.Warning, viewModel.IsTestStatusWarning);
        Assert.AreEqual(expected == McpTestStatusKind.Failed, viewModel.IsTestStatusFailed);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void AnalystTargetItems_ShouldOfferEveryAnalystExceptCoordinatorAndReflectSavedSelection()
    {
        var harness = CreateHarness(Server(Fundamental));

        harness.ViewModel.SelectedConfig = harness.ViewModel.ServerConfigs.Single();

        var items = harness.ViewModel.AnalystTargetItems;
        var expected = AnalystTypeRegistry.GetConcreteAnalystTypes()
            .Where(type => type != typeof(CoordinatorAnalystAgent))
            .Select(type => type.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        // 候选不按当前市场过滤：另一个市场的分析师也要出现，否则保存时会丢掉它们的勾选
        Assert.AreSequenceEqual(expected, items.Select(item => item.Id).Order(StringComparer.Ordinal).ToArray());
        Assert.IsTrue(items.All(item => item.DisplayName.Length > 0));
        Assert.AreSequenceEqual([Fundamental], items.Where(item => item.IsSelected).Select(item => item.Id).ToArray());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SaveServer_AfterSelectingServer_ShouldKeepExistingAnalystTargets()
    {
        // 回归：编辑表单靠手工复制字段，漏拷 AnalystTargets 会让一次普通保存悄悄清空勾选
        var harness = CreateHarness(Server(Fundamental, Technical));

        harness.ViewModel.SelectedConfig = harness.ViewModel.ServerConfigs.Single();
        harness.ViewModel.SaveServerCommand.Execute(null);

        Assert.AreSequenceEqual([Fundamental, Technical], PersistedTargets(harness));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SaveServer_AfterTogglingAnalysts_ShouldPersistNewSelection()
    {
        var harness = CreateHarness(Server(Fundamental));
        harness.ViewModel.SelectedConfig = harness.ViewModel.ServerConfigs.Single();

        harness.ViewModel.AnalystTargetItems.Single(item => item.Id == Fundamental).IsSelected = false;
        harness.ViewModel.AnalystTargetItems.Single(item => item.Id == Technical).IsSelected = true;
        harness.ViewModel.SaveServerCommand.Execute(null);

        Assert.AreSequenceEqual([Technical], PersistedTargets(harness));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CancelEdit_WhenOnlyAnalystTargetsChanged_ShouldAskBeforeDiscarding()
    {
        var harness = CreateHarness(Server(Fundamental));
        harness.Dialog.Setup(d => d.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync(false);
        harness.ViewModel.SelectedConfig = harness.ViewModel.ServerConfigs.Single();

        harness.ViewModel.AnalystTargetItems.Single(item => item.Id == Technical).IsSelected = true;
        await harness.ViewModel.CancelEditCommand.ExecuteAsync(null);

        harness.Dialog.Verify(d => d.ShowConfirmationAsync(
                "未保存的修改", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()),
            Times.Once);
        Assert.IsTrue(harness.ViewModel.IsEditing, "用户拒绝放弃修改后应继续停留在编辑态");
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task CancelEdit_WhenAnalystTargetsUntouched_ShouldNotAsk()
    {
        var harness = CreateHarness(Server(Fundamental));
        harness.ViewModel.SelectedConfig = harness.ViewModel.ServerConfigs.Single();

        await harness.ViewModel.CancelEditCommand.ExecuteAsync(null);

        harness.Dialog.Verify(d => d.ShowConfirmationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()),
            Times.Never);
        Assert.IsFalse(harness.ViewModel.IsEditing);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task SwitchSelection_WithUnsavedEdits_ShouldNameTheServerBeingEditedAndTheTarget()
    {
        var target = new MCPServerConfig
        {
            Id = "news",
            Name = "news-feed",
            Command = "npx",
            Category = "finance",
            AllowAllTools = true,
            ToolsSchemaVersion = MCPServerConfig.CurrentToolsSchemaVersion
        };
        var harness = CreateHarness(Server(Fundamental), target);
        var asked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Dialog.Setup(d => d.ShowConfirmationAsync(
                "未保存的修改", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Callback<string, string, string, string, CancellationToken, bool, bool>(
                (_, message, _, _, _, _, _) => asked.TrySetResult(message))
            .ReturnsAsync(false);
        harness.ViewModel.SelectedConfig = harness.ViewModel.ServerConfigs.Single(config => config.Id == ServerId);
        harness.ViewModel.AnalystTargetItems.Single(item => item.Id == Technical).IsSelected = true;

        harness.ViewModel.SelectedConfig = harness.ViewModel.ServerConfigs.Single(config => config.Id == "news");

        var message = await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("服务器「defi-data」有未保存的修改", message, "未保存的修改属于正在编辑的那台，不是要切过去的目标");
        Assert.Contains("切换到「news-feed」", message);
    }

    private const string Fundamental = nameof(FundamentalAnalystAgent);
    private const string Technical = nameof(TechnicalAnalystAgent);
    private const string ServerId = "defi-data";

    private static MCPServerConfig Server(params string[] analystTargets) => new()
    {
        Id = ServerId,
        Name = "defi-data",
        Command = "npx",
        Category = "finance",
        AllowAllTools = true,
        ToolsSchemaVersion = MCPServerConfig.CurrentToolsSchemaVersion,
        AnalystTargets = [.. analystTargets]
    };

    private static string[] PersistedTargets(Harness harness)
    {
        var persisted = harness.ConfigService.GetConfig(ServerId);
        Assert.IsNotNull(persisted);
        return [.. persisted.AnalystTargets];
    }

    private static (MCPConfigPageViewModel ViewModel, Mock<McpService> McpService) CreateViewModel()
    {
        var harness = CreateHarness();
        return (harness.ViewModel, harness.McpService);
    }

    private sealed record Harness(
        MCPConfigPageViewModel ViewModel,
        Mock<McpService> McpService,
        MCPServerConfigService ConfigService,
        Mock<IDialogService> Dialog);

    /// <summary>以隔离的内存配置构造页面；<paramref name="servers"/> 在页面加载前写入配置。</summary>
    private static Harness CreateHarness(params MCPServerConfig[] servers)
    {
        var configPath = Path.Combine(Path.GetTempPath(), $"market-assistant-mcp-{Guid.NewGuid():N}.json");
        var configService = new MCPServerConfigService(configPath, new InMemorySecureSettingsStore());
        foreach (var server in servers)
            configService.AddOrUpdateConfig(server);

        var auditLogger = new McpToolAuditLogger(NullLogger<McpToolAuditLogger>.Instance);
        var mcpService = new Mock<McpService>(
            NullLogger<McpService>.Instance, auditLogger, configService);
        var dialog = new Mock<IDialogService>();
        var viewModel = new MCPConfigPageViewModel(
            configService,
            Mock.Of<INotificationService>(),
            dialog.Object,
            mcpService.Object,
            new McpToolContextProvider(mcpService.Object, NullLogger<McpToolContextProvider>.Instance),
            auditLogger,
            NullLogger<MCPConfigPageViewModel>.Instance);
        return new Harness(viewModel, mcpService, configService, dialog);
    }
}
