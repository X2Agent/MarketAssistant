using System.Runtime.CompilerServices;
using MarketAssistant.Agents;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Infrastructure.AdaptiveCards;
using MarketAssistant.Infrastructure.Core;
using MarketAssistant.Infrastructure.Factories;
using MarketAssistant.Services;
using MarketAssistant.Services.Dialog;
using MarketAssistant.Services.Market;
using MarketAssistant.Services.Settings;
using MarketAssistant.ViewModels;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class ChatSidebarMarketTest
{
    [TestMethod]
    public async Task SendMessage_AfterMarketChange_CreatesSessionForNewMarketAndKeepsMessages()
    {
        var settings = new UserSetting { CurrentMarketType = MarketType.AShare };
        var settingService = new Mock<IUserSettingService>();
        settingService.SetupGet(service => service.CurrentSetting).Returns(settings);
        var marketContext = new MarketContext(settingService.Object, new Mock<IServiceProvider>().Object);
        var sessions = new List<MarketChatSession>();
        var factory = new Mock<IMarketChatSessionFactory>();
        factory.Setup(service => service.Create(It.IsAny<string?>()))
            .Returns(() =>
            {
                var session = new MarketChatSession(
                    new StubChatClient(),
                    NullLogger<MarketChatSession>.Instance);
                sessions.Add(session);
                return session;
            });
        var databasePath = Path.Combine(Path.GetTempPath(), $"chat-market-{Guid.NewGuid():N}.db");
        var persistence = new ChatSessionPersistenceService(
            NullLogger<ChatSessionPersistenceService>.Instance, databasePath);
        var viewModel = new ChatSidebarViewModel(
            NullLogger<ChatSidebarViewModel>.Instance,
            factory.Object,
            persistence,
            new Mock<IDialogService>().Object,
            new AdaptiveCardConverter([], NullLogger<AdaptiveCardConverter>.Instance),
            marketContext);
        viewModel.InitializeEmpty();

        try
        {
            viewModel.UserInput = "第一问";
            await viewModel.SendMessageCommand.ExecuteAsync(null);
            var firstMessageCount = viewModel.ChatMessages.Count;

            marketContext.SwitchMarket(MarketType.Prediction);
            viewModel.UserInput = "预测市场怎么看";
            await viewModel.SendMessageCommand.ExecuteAsync(null);

            Assert.HasCount(2, sessions);
            Assert.AreEqual(firstMessageCount + 2, viewModel.ChatMessages.Count);
            Assert.IsTrue(viewModel.ChatMessages.Any(message => message.Content == "第一问"));
        }
        finally
        {
            viewModel.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(databasePath))
                File.Delete(databasePath);
        }
    }

    private sealed class StubChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "回复")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "回复");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
