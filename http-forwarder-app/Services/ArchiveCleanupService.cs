using http_forwarder_app.Models;
using http_forwarder_app.Utils;

namespace http_forwarder_app.Services;

/// <summary>Deletes expired archives at startup and then every hour, also when retry monitoring is disabled.</summary>
public class ArchiveCleanupService(IFailedRequestStorage storage, ITimeDelayService timeDelayService, ILogger<ArchiveCleanupService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                storage.RemoveExpiredArchives();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to clean up archives. Will try again in {interval}", Interval);
            }
            await timeDelayService.DelayAsync(Interval, stoppingToken).IgnoreCancellation();
        }
    }
}
