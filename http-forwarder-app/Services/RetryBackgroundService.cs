using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Internal;
using http_forwarder_app.Models;
using http_forwarder_app.Extensions;
using http_forwarder_app.Core;
using http_forwarder_app.Utils;
using Microsoft.Extensions.Configuration;
using OneOf;

namespace http_forwarder_app.Services;

public class RetryBackgroundService : BackgroundService
{
    private readonly IFailedRequestStorage _storage;
    private readonly IForwardingService _forwardingService;
    private readonly ITimeDelayService _timeDelayService;
    private readonly ISystemClock _clock;
    private readonly ILogger<RetryBackgroundService> _logger;
    private readonly int _maxConcurrency;
    private readonly bool _backgroundMonitoringEnabled;

    private CancellationTokenSource _waitTokenSource;


    public RetryBackgroundService(
        IFailedRequestStorage storage,
        IForwardingService forwardingService,
        ISystemClock clock,
        ITimeDelayService timeDelayService,
        ILogger<RetryBackgroundService> logger,
        IConfiguration configuration)
    {
        _storage = storage;
        _timeDelayService = timeDelayService;
        _forwardingService = forwardingService;
        _clock = clock;
        _logger = logger;
        _maxConcurrency = configuration.GetRetryMaxConcurrency();
        _backgroundMonitoringEnabled = configuration.IsRetryBackgroundMonitoringEnabled();
        _waitTokenSource = new CancellationTokenSource();
    }

    /// <summary>Makes one attempt. Returns false if the outcome could not be saved, which leaves the request due.</summary>
    private async Task<bool> ProcessRequestAsync(FailedRequest request, CancellationToken stoppingToken)
    {
        if (IsStale(request))
        {
            _logger.LogInformation("Removing request {requestId} with event {eventName} from storage without another attempt as it has expired", request.Id, request.Rule.Event);
            return TrySaveOutcome(request, () => _storage.Remove(request.Id));
        }

        OneOf<HttpResponseRuleResult, NoMatchingRuleResult, NoBodyRuleResult, RemoteRuleFoundResult> result;
        try
        {
            result = await ProcessStoredRequestAsync(request);
        }
        catch (Exception ex)
        {
            if (stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("Retry attempt for request {requestId} was interrupted by shutdown and is not counted", request.Id);
                return true;
            }
            _logger.LogError(ex, "Retry attempt failed for request {RequestId}", request.Id);
            return TrySaveOutcome(request, () => HandleException(request));
        }
        return TrySaveOutcome(request, () => HandleResult(request, result));
    }

    // An attempt that is due at the expiry can start slightly late, so allow a margin after its planned time.
    private bool IsStale(FailedRequest request)
    {
        var retry = _forwardingService.FindLocalRule(request.Rule.Method, request.Rule.Event)?.Retry ?? RuleRetry.AllowedDefault;
        var expiry = request.FirstAttempt.Add(GetValidExpiry(retry));
        var lastStart = expiry > request.NextAttempt ? expiry : request.NextAttempt;
        return _clock.UtcNow > lastStart.Add(Constants.RetryIntervalMin);
    }

    // An error here must not count as a failed attempt, because the backend may have accepted the request.
    private bool TrySaveOutcome(FailedRequest request, Action save)
    {
        try
        {
            save();
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to save the retry outcome for request {requestId}", request.Id);
            return false;
        }
    }

    private void HandleException(FailedRequest request)
    {
        var retry = _forwardingService.FindLocalRule(request.Rule.Method, request.Rule.Event)?.Retry ?? RuleRetry.AllowedDefault;
        if (retry.Allow)
        {
            UpdateStorageRequest(request, retry);
        }
        else
        {
            _logger.LogInformation("Removing request {requestId} with event {eventName} from storage as its rule no longer allows retries", request.Id, request.Rule.Event);
            _storage.Remove(request.Id);
        }
    }

    private void HandleResult(FailedRequest request, OneOf<HttpResponseRuleResult, NoMatchingRuleResult, NoBodyRuleResult, RemoteRuleFoundResult> result)
    {
        result.Switch(
            ruleResult =>
            {
                using var response = ruleResult.Response;
                if (response.IsSuccessStatusCode)
                {
                    // Remove request from storage if successful
                    _storage.Remove(request.Id);
                }
                else if (response.IsServerError() && ruleResult.Rule.Retry.Allow)
                {
                    // Try again
                    UpdateStorageRequest(request, ruleResult.Rule.Retry);
                }
                else
                {
                    // Failure - won't be retried
                    _logger.LogInformation("Request {requestId} for event {eventName} failed with status {statusCode}, but is not a server error. Hence, will be removed from storage",
                        request.Id,
                        request.Rule.Event,
                        response.StatusCode);
                    _storage.Remove(request.Id);
                }
            },
            noRule =>
            {
                // Invalid request - won't be retried
                _logger.LogInformation("Removing request {requestId} with event {eventName} from storage as there is no matching rule", request.Id, request.Rule.Event);
                _storage.Remove(request.Id);
            },
            noBody =>
            {
                // Invalid request - won't be retried
                _logger.LogInformation("Removing request {requestId} with event {eventName} from storage as there is no body", request.Id, request.Rule.Event);
                _storage.Remove(request.Id);
            },
            remoteRule =>
            {
                // Invalid request - won't be retried
                _logger.LogInformation("Removing request {requestId} with event {eventName} from storage as it is a remote rule with tags [{tags}]",
                    request.Id,
                    request.Rule.Event,
                    string.Join(", ", remoteRule.RemoteRule.Tags));
                _storage.Remove(request.Id);
            }
        );
    }

    private async Task<OneOf<HttpResponseRuleResult, NoMatchingRuleResult, NoBodyRuleResult, RemoteRuleFoundResult>> ProcessStoredRequestAsync(FailedRequest request)
    {
        switch (request.Rule.Method.ToUpperInvariant())
        {
            case "PUT":
                return await _forwardingService.ProcessPutEvent(request.Rule.Event, request.RequestHostUrl, request.RequestBody, request.RequestHeaders, request.IsCallerBody);
            case "DELETE":
                return (await _forwardingService.ProcessDeleteEvent(request.Rule.Event, request.RequestHostUrl, request.RequestHeaders))
                    .Match<OneOf<HttpResponseRuleResult, NoMatchingRuleResult, NoBodyRuleResult, RemoteRuleFoundResult>>(response => response, noRule => noRule, remote => remote);
            case "POST":
                return await _forwardingService.ProcessPostEvent(request.Rule.Event, request.RequestHostUrl, request.RequestBody, request.RequestHeaders, request.IsCallerBody);
            default:
                _logger.LogWarning("Stored request {requestId} has unsupported method {method}", request.Id, request.Rule.Method);
                return NoMatchingRuleResult.Instance;
        }
    }

    private void UpdateStorageRequest(FailedRequest request, RuleRetry retry)
    {
        // Update retry information
        var now = _clock.UtcNow;
        var nextAttempt = request with
        {
            AttemptCount = request.AttemptCount + 1,
            LastAttempt = now,
            NextAttempt = now.Add(request.AttemptCount.CalculateExponentialDelay(Constants.RetryIntervalMin, Constants.RetryIntervalMax))
        };

        if (nextAttempt.NextAttempt > request.FirstAttempt.Add(GetValidExpiry(retry)))
        {
            _logger.LogInformation("Removing request {requestId} with event {eventName} after {attempts} attempts from storage as it has expired", request.Id, request.Rule.Event, request.AttemptCount);
            _storage.Remove(request.Id);
        }
        else
        {
            _logger.LogInformation("Re-adding request {requestId} with event {eventName} to storage for attempt {attempts} to be executed at {attemptTime}", request.Id, request.Rule.Event, nextAttempt.AttemptCount, nextAttempt.NextAttempt);
            _storage.Store(nextAttempt);
        }
    }

    /// <summary>Loads and processes all pending requests once. Returns false if any outcome could not be saved.</summary>
    protected async Task<bool> ProcessPendingAsync(DateTimeOffset asOf, CancellationToken stoppingToken)
    {
        var allSaved = true;
        var pendingNow = _storage.GetRequestsDue(asOf);
        if (pendingNow.Any())
        {
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = _maxConcurrency,
                CancellationToken = stoppingToken
            };
            await Parallel.ForEachAsync(pendingNow, parallelOptions, async (request, token) =>
            {
                if (token.IsCancellationRequested) return;
                if (!await ProcessRequestAsync(request, stoppingToken)) Volatile.Write(ref allSaved, false);
            });
        }
        return allSaved;
    }

    private void OnStorageUpdated(object? sender, EventArgs e)
    {
        _waitTokenSource.Cancel();
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        if (!_backgroundMonitoringEnabled)
        {
            _logger.LogInformation("Retry background monitoring is not enabled");
            return;
        }
        var maxWait = Constants.RetryIntervalMax;
        var nextAttempt = DateTimeOffset.MaxValue;
        int currentHash = 0;
        // The first pass must read the storage, because it can hold requests from before a restart.
        var forceProcessing = true;
        _storage.StorageUpdated -= OnStorageUpdated;
        _storage.StorageUpdated += OnStorageUpdated;

        while (!stoppingToken.IsCancellationRequested)
        {
            var prevHash = currentHash;

            var waitTokenSource = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var prevWaitTokenSource = Interlocked.Exchange(ref _waitTokenSource, waitTokenSource);
            var prevWaitCancellationRequested = prevWaitTokenSource.IsCancellationRequested;
            prevWaitTokenSource?.Dispose();

            var executionTime = _clock.UtcNow;
            currentHash = _storage.StorageHash;

            if (forceProcessing || currentHash != prevHash || nextAttempt <= executionTime || waitTokenSource.IsCancellationRequested || prevWaitCancellationRequested)
            {
                // Storage has changed or next attempt is due, process any requests that are due now
                try
                {
                    forceProcessing = !await ProcessPendingAsync(executionTime, stoppingToken);

                    // Get all requests to compute the nearest NextAttempt in the future
                    var notDue = _storage.GetAllRequests();
                    var next = notDue
                        .OrderBy(r => r.NextAttempt)
                        .FirstOrDefault();
                    nextAttempt = next?.NextAttempt ?? DateTimeOffset.MaxValue;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // An error that leaves this method stops the whole app
                    _logger.LogError(ex, "Failed to process the retry storage. Will try again in {delay}", Constants.RetryIntervalMin);
                    forceProcessing = true;
                }

                if (forceProcessing)
                {
                    // Requests can still be due. Storage updates must not cut this wait short, or the loop could spin.
                    await _timeDelayService.DelayAsync(Constants.RetryIntervalMin, stoppingToken).IgnoreCancellation();
                    continue;
                }
            }

            var currentTime = _clock.UtcNow;
            TimeSpan? waitUntil = null;
            if (nextAttempt != DateTimeOffset.MaxValue)
            {
                waitUntil = nextAttempt - currentTime;
                if (waitUntil < TimeSpan.Zero)
                {
                    waitUntil = TimeSpan.Zero;
                }
            }

            var delay = waitUntil.HasValue
                ? (waitUntil.Value < maxWait ? waitUntil.Value : maxWait)
                : maxWait;

            var delayTask = _timeDelayService.DelayAsync(delay, waitTokenSource.Token);
            await delayTask.IgnoreCancellation();
        }
        _storage.StorageUpdated -= OnStorageUpdated;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunAsync(stoppingToken);
    }

    private static TimeSpan GetValidExpiry(RuleRetry retry)
    {
        return retry.Expiry > Constants.RetryExpiry ? Constants.RetryExpiry : retry.Expiry;
    }
}
