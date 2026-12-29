using http_forwarder_app.Models;
using http_forwarder_app.Services;
using Microsoft.Extensions.Logging;
using Moq;

namespace http_forwarder_unit_tests;

public class ArchiveCleanupServiceTests
{
    [Fact]
    public async Task ShouldCleanUpAtStartupAndEveryHour_EvenAfterAnError()
    {
        var storage = new Mock<IFailedRequestStorage>(MockBehavior.Strict);
        storage.SetupSequence(x => x.RemoveExpiredArchives()).Throws(new IOException("Unavailable")).Pass();
        using var stopping = new CancellationTokenSource();
        var delay = new Mock<ITimeDelayService>();
        delay.Setup(x => x.DelayAsync(TimeSpan.FromHours(1), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (delay.Invocations.Count == 2) stopping.Cancel();
                return Task.CompletedTask;
            });

        await new TestableService(storage.Object, delay.Object).ExecuteAsync(stopping.Token);

        storage.Verify(x => x.RemoveExpiredArchives(), Times.Exactly(2));
        delay.Verify(x => x.DelayAsync(TimeSpan.FromHours(1), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private class TestableService(IFailedRequestStorage storage, ITimeDelayService delay)
        : ArchiveCleanupService(storage, delay, Mock.Of<ILogger<ArchiveCleanupService>>())
    {
        public new Task ExecuteAsync(CancellationToken stoppingToken) => base.ExecuteAsync(stoppingToken);
    }
}
