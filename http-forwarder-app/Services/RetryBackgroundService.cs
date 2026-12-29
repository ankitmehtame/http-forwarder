using System.Collections.Concurrent;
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
    private readonly IHostApplicationLifetime _lifetime;
    private readonly int _maxConcurrency;
    private readonly bool _backgroundMonitoringEnabled;

    // Attempts whose outcome could not be saved, for example because the disk is full. Null means that the request must be removed.
    private readonly ConcurrentDictionary<Guid, FailedRequest?> _unsavedOutcomes = new();

    private CancellationTokenSource _waitTokenSource;


    public RetryBackgroundService(
        IFailedRequestStorage storage,
        IForwardingService forwardingService,
        ISystemClock clock,
        ITimeDelayService timeDelayService,
        ILogger<RetryBackgroundService> logger,
        IConfiguration configuration,
        IHostApplicationLifetime lifetime)
    {
        _storage = storage;
        _timeDelayService = timeDelayService;
        _forwardingService = forwardingService;
        _clock = clock;
        _logger = logger;
        _lifetime = lifetime;
        _maxConcurrency = configuration.GetRetryMaxConcurrency();
        _backgroundMonitoringEnabled = configuration.IsRetryBackgroundMonitoringEnabled();
        _waitTokenSource = new CancellationTokenSource();
    }

    /// <summary>
    /// Makes one attempt and saves its outcome. If an earlier outcome is not saved yet, saves that one instead of sending
    /// the request again. Returns false if the outcome could not be saved, which leaves the request due.
    /// </summary>
    private async Task<bool> ProcessRequestAsync(FailedRequest request, CancellationToken stoppingToken)
    {
        if (!_unsavedOutcomes.TryGetValue(request.Id, out var next))
        {
            try
            {
                next = GetNextAttempt(request, await ProcessStoredRequestAsync(request));
            }
            catch (Exception ex)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    _logger.LogInformation("Retry attempt for request {requestId} was interrupted by shutdown and is not counted", request.Id);
                    return true;
                }
                _logger.LogError(ex, "Retry attempt failed for request {RequestId}", request.Id);
                next = GetNextAttempt(request, FindRetry(request));
            }
        }
        return SaveOutcome(request.Id, next);
    }

    /// <summary>Stores the next attempt, or removes the request if there is none. Returns false if that failed.</summary>
    private bool SaveOutcome(Guid requestId, FailedRequest? next)
    {
        try
        {
            if (next is null) _storage.Remove(requestId);
            else _storage.Store(next);
            _unsavedOutcomes.TryRemove(requestId, out _);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to save the retry outcome for request {requestId}. It will not be sent again until the outcome is saved", requestId);
            _unsavedOutcomes[requestId] = next;
            return false;
        }
    }

    private RuleRetry FindRetry(FailedRequest request) =>
        _forwardingService.FindLocalRule(request.Rule.Method, request.Rule.Event)?.Retry ?? RuleRetry.AllowedDefault;

    // An attempt that is due at the expiry can start slightly late, so allow a margin after its planned time.
    private bool ExpiredBeforeStartup(FailedRequest request, DateTimeOffset startupTime) =>
        startupTime - request.FirstAttempt > GetValidExpiry(FindRetry(request)) + Constants.RetryIntervalMin
        && startupTime - request.NextAttempt > Constants.RetryIntervalMin;

    /// <summary>Returns the request to store for the next attempt, or null if it must be removed.</summary>
    private FailedRequest? GetNextAttempt(FailedRequest request, OneOf<HttpResponseRuleResult, NoMatchingRuleResult, NoBodyRuleResult, RemoteRuleFoundResult> result)
    {
        return result.Match(
            ruleResult =>
            {
                using var response = ruleResult.Response;
                if (response.IsSuccessStatusCode) return null;
                if (response.IsServerError()) return GetNextAttempt(request, ruleResult.Rule.Retry);
                _logger.LogInformation("Request {requestId} for event {eventName} failed with status {statusCode}, but is not a server error. Hence, will be removed from storage",
                    request.Id,
                    request.Rule.Event,
                    response.StatusCode);
                return null;
            },
            noRule =>
            {
                _logger.LogInformation("Removing request {requestId} with event {eventName} from storage as there is no matching rule", request.Id, request.Rule.Event);
                return null;
            },
            noBody =>
            {
                _logger.LogInformation("Removing request {requestId} with event {eventName} from storage as there is no body", request.Id, request.Rule.Event);
                return null;
            },
            remoteRule =>
            {
                _logger.LogInformation("Removing request {requestId} with event {eventName} from storage as it is a remote rule with tags [{tags}]",
                    request.Id,
                    request.Rule.Event,
                    string.Join(", ", remoteRule.RemoteRule.Tags));
                return (FailedRequest?)null;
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

    private FailedRequest? GetNextAttempt(FailedRequest request, RuleRetry retry)
    {
        if (!retry.Allow)
        {
            _logger.LogInformation("Removing request {requestId} with event {eventName} from storage as its rule does not allow retries", request.Id, request.Rule.Event);
            return null;
        }

        // Update retry information
        var now = _clock.UtcNow;
        var nextAttempt = request with
        {
            AttemptCount = request.AttemptCount + 1,
            LastAttempt = now,
            NextAttempt = now.Add(request.AttemptCount.CalculateExponentialDelay(Constants.RetryIntervalMin, Constants.RetryIntervalMax))
        };

        if (nextAttempt.NextAttempt - request.FirstAttempt > GetValidExpiry(retry))
        {
            _logger.LogInformation("Removing request {requestId} with event {eventName} after {attempts} attempts from storage as it has expired", request.Id, request.Rule.Event, request.AttemptCount);
            return null;
        }
        _logger.LogInformation("Re-adding request {requestId} with event {eventName} to storage for attempt {attempts} to be executed at {attemptTime}", request.Id, request.Rule.Event, nextAttempt.AttemptCount, nextAttempt.NextAttempt);
        return nextAttempt;
    }

    /// <summary>
    /// Loads and processes all pending requests once. Returns false if any outcome could not be saved.
    /// If <paramref name="startupTime"/> is set, requests that had expired by then are removed without another attempt.
    /// While the app runs, a request that is due is always sent, even if slow backends made it wait past its expiry.
    /// </summary>
    protected async Task<bool> ProcessPendingAsync(DateTimeOffset asOf, CancellationToken stoppingToken, DateTimeOffset? startupTime = null)
    {
        var allSaved = true;
        var pendingNow = new List<FailedRequest>();
        foreach (var request in _storage.GetRequestsDue(asOf))
        {
            if (request.Rule?.Method is null || request.Rule.Event is null)
            {
                _logger.LogWarning("Removing request {requestId} from storage as it has no rule method or event", request.Id);
                allSaved &= SaveOutcome(request.Id, next: null);
            }
            else if (startupTime is { } startup && ExpiredBeforeStartup(request, startup))
            {
                _logger.LogInformation("Removing request {requestId} with event {eventName} from storage without another attempt as it has expired", request.Id, request.Rule.Event);
                allSaved &= SaveOutcome(request.Id, next: null);
            }
            else
            {
                pendingNow.Add(request);
            }
        }

        if (pendingNow.Count > 0)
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

    private async Task WaitForApplicationStartedAsync(CancellationToken stoppingToken)
    {
        using var started = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStarted, stoppingToken);
        await Task.Delay(Timeout.InfiniteTimeSpan, started.Token).IgnoreCancellation();
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        if (!_backgroundMonitoringEnabled)
        {
            _logger.LogInformation("Retry background monitoring is not enabled");
            return;
        }
        // Set until the first pass that can read the storage
        DateTimeOffset? startupTime = _clock.UtcNow;
        // Hosted services start before the web server listens, and a rule can target this app
        await WaitForApplicationStartedAsync(stoppingToken);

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
                    forceProcessing = !await ProcessPendingAsync(executionTime, stoppingToken, startupTime);
                    startupTime = null;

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
