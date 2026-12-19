using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketAssistant.Services;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Notification;
using Microsoft.Extensions.Logging;

namespace MarketAssistant.ViewModels;

public partial class SettingsUserMemoryViewModel(
    UserMemoryService memoryService,
    IDialogService dialogService,
    INotificationService notificationService,
    ILogger logger) : ViewModelBase(logger)
{
    private IReadOnlyList<UserMemoryEntry> _entries = [];

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string? _searchText;

    [ObservableProperty]
    private string _usageText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoMatches))]
    private IReadOnlyList<UserMemoryGroup> _groups = [];

    public bool HasNoMatches => Groups.Count == 0;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && RefreshCommand.CanExecute(null))
            RefreshCommand.Execute(null);
    }

    partial void OnSearchTextChanged(string? value) => ApplySearch();

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(async ct =>
    {
        var entries = await memoryService.ListEntriesAsync(ct);
        var usage = await memoryService.GetUsageAsync(ct);
        _entries = entries;
        UsageText = $"{usage.EntryCount}/{usage.MaxEntryCount} 条 · {usage.TotalChars}/{usage.MaxTotalChars} 字符";
        ApplySearch();
        return true;
    }, "读取用户记忆");

    private void ApplySearch()
    {
        var term = SearchText?.Trim() ?? string.Empty;
        Groups = _entries.Where(entry => entry.Category.Contains(term, StringComparison.OrdinalIgnoreCase)
            || entry.Key.Contains(term, StringComparison.OrdinalIgnoreCase)
            || entry.Value.Contains(term, StringComparison.OrdinalIgnoreCase))
            .GroupBy(entry => entry.Category)
            .Select(group => new UserMemoryGroup(group.Key, group.ToArray()))
            .ToArray();
    }

    [RelayCommand]
    private Task EditMemoryAsync(UserMemoryEntry entry) => SafeExecuteAsync(async () =>
    {
        var value = await dialogService.ShowInputDialogAsync("纠正用户记忆", $"{entry.Category} / {entry.Key}", entry.Value);
        if (value is null || value == entry.Value)
            return;
        if (string.IsNullOrWhiteSpace(value))
        {
            notificationService.ShowWarning("记忆内容不能为空。如不再需要此条记忆，请删除。");
            return;
        }

        if (!await memoryService.UpdateMemoryValueAsync(entry.Category, entry.Key, value))
            notificationService.ShowWarning("未能纠正记忆：该条记忆已不存在，或超出总字符数上限。");
        else
            notificationService.ShowSuccess("记忆已纠正");
        await RefreshAsync();
    }, "纠正用户记忆");

    [RelayCommand]
    private Task DeleteMemoryAsync(UserMemoryEntry entry) => SafeExecuteAsync(async () =>
    {
        var confirmed = await dialogService.ShowConfirmationAsync("删除用户记忆",
            $"删除「{entry.Key}」？仅删除这条记忆，不会删除聊天历史、知识图谱或知识库文件。",
            "删除", destructive: true);
        if (!confirmed)
            return;

        await memoryService.DeleteMemoryAsync(entry.Category, entry.Key);
        notificationService.ShowSuccess("记忆条目已删除");
        await RefreshAsync();
    }, "删除用户记忆");
}

public sealed record UserMemoryGroup(string Category, IReadOnlyList<UserMemoryEntry> Entries);
