using CommunityToolkit.Mvvm.Messaging;
using MarketAssistant.Applications.Settings;
using MarketAssistant.Services.Notification;
using MarketAssistant.ViewModels;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace TestMarketAssistant.Application;

[TestClass]
public sealed class AboutPageViewModelTest
{
    [TestMethod]
    [TestCategory("Unit")]
    public void FeatureTourItem_ShouldSendReopenTourMessage()
    {
        var messenger = new ReopenTourMessageRecorder();
        WeakReferenceMessenger.Default.Register<ReopenMainTourMessage>(messenger, messenger.Receive);
        var releaseService = new GitHubReleaseService(
            new Mock<IHttpClientFactory>().Object,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<GitHubReleaseService>.Instance);
        var viewModel = new AboutPageViewModel(
            releaseService,
            Mock.Of<INotificationService>(),
            NullLogger<AboutPageViewModel>.Instance);
        try
        {
            var tourItem = viewModel.FeatureItems.Single(item => item.Title == "功能导览");

            tourItem.Command.Execute(null);

            Assert.HasCount(1, messenger.Messages);
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(messenger);
        }
    }

    private sealed class ReopenTourMessageRecorder
    {
        public List<ReopenMainTourMessage> Messages { get; } = [];

        public void Receive(object recipient, ReopenMainTourMessage message) => Messages.Add(message);
    }
}
