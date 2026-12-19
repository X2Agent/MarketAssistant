using MarketAssistant.Services;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using MarketAssistant.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class SettingsUserMemoryViewModelTest
{
    private readonly string _dbPath = $"settings-memory-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly SqliteConnection _keepAlive;

    public SettingsUserMemoryViewModelTest()
    {
        _keepAlive = new SqliteConnection($"Data Source={_dbPath}");
        _keepAlive.Open();
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteConnection.ClearPool(_keepAlive);
        _keepAlive.Dispose();
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task RefreshAndSearch_GroupsExistingEntriesAndFiltersByValue()
    {
        var memoryService = new UserMemoryService(NullLogger<UserMemoryService>.Instance, _dbPath);
        await memoryService.SaveMemoryAsync("preference", "style", "fixture value searchable");
        await memoryService.SetPriorityAsync("preference", "style", 1);
        await memoryService.SaveMemoryAsync("profile", "role", "fixture other value");
        var viewModel = CreateViewModel(memoryService);

        await viewModel.RefreshCommand.ExecuteAsync(null);

        Assert.IsTrue(viewModel.IsReady);
        Assert.AreEqual("2/50 条 · 43/5000 字符", viewModel.UsageText);
        Assert.AreEqual(2, viewModel.Groups.Count);
        Assert.AreEqual(1, viewModel.Groups.Single(group => group.Category == "preference").Entries.Single().Priority);

        viewModel.SearchText = "searchable";

        Assert.AreEqual("preference", viewModel.Groups.Single().Category);
        Assert.AreEqual("style", viewModel.Groups.Single().Entries.Single().Key);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task EditAndDelete_KeepPriorityUpdateValueAndRequireConfirmation()
    {
        var service = new UserMemoryService(NullLogger<UserMemoryService>.Instance, _dbPath);
        await service.SaveMemoryAsync("preference", "style", "before");
        await service.SetPriorityAsync("preference", "style", 2);
        var dialog = new Mock<IDialogService>();
        dialog.Setup(item => item.ShowInputDialogAsync("纠正用户记忆", "preference / style", "before"))
            .ReturnsAsync("after");
        dialog.SetupSequence(item => item.ShowConfirmationAsync(
                "删除用户记忆", It.IsAny<string>(), "删除", "取消", It.IsAny<CancellationToken>(), false, true))
            .ReturnsAsync(false)
            .ReturnsAsync(true);
        var viewModel = CreateViewModel(service, dialog);
        await viewModel.RefreshCommand.ExecuteAsync(null);
        var entry = viewModel.Groups.Single().Entries.Single();

        await viewModel.EditMemoryCommand.ExecuteAsync(entry);

        var edited = (await service.ListEntriesAsync()).Single();
        Assert.AreEqual("after", edited.Value);
        Assert.AreEqual(2, edited.Priority);
        Assert.AreNotEqual(entry.UpdatedAtUtc, edited.UpdatedAtUtc);

        await viewModel.DeleteMemoryCommand.ExecuteAsync(edited);

        Assert.AreEqual(1, (await service.GetAllMemoriesAsync()).Count);
        await viewModel.DeleteMemoryCommand.ExecuteAsync(edited);
        Assert.IsEmpty(await service.GetAllMemoriesAsync());
        Assert.AreEqual("0/50 条 · 0/5000 字符", viewModel.UsageText);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public async Task Edit_ExceedsCharacterBudget_LeavesStoredEntryUnchanged()
    {
        var service = new UserMemoryService(NullLogger<UserMemoryService>.Instance, _dbPath);
        await service.SaveMemoryAsync("preference", "style", "before");
        await service.SaveMemoryAsync("profile", "notes", new string('x', 4994));
        var dialog = new Mock<IDialogService>();
        dialog.Setup(item => item.ShowInputDialogAsync("纠正用户记忆", "preference / style", "before"))
            .ReturnsAsync("longer value");
        var viewModel = CreateViewModel(service, dialog);
        await viewModel.RefreshCommand.ExecuteAsync(null);
        var entry = viewModel.Groups.Single(group => group.Category == "preference").Entries.Single();

        await viewModel.EditMemoryCommand.ExecuteAsync(entry);

        Assert.AreEqual(entry, (await service.ListEntriesAsync()).Single(item => item.Category == "preference"));
        Assert.AreEqual("2/50 条 · 5000/5000 字符", viewModel.UsageText);
    }

    private static SettingsUserMemoryViewModel CreateViewModel(UserMemoryService service, Mock<IDialogService>? dialog = null) =>
        new(service, (dialog ?? new Mock<IDialogService>()).Object,
            new Mock<INotificationService>().Object, NullLogger<SettingsUserMemoryViewModel>.Instance);
}
