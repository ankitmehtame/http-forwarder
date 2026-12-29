using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using Moq;
using http_forwarder_app.Models;
using http_forwarder_app.Services;
using Shouldly;
using http_forwarder_app;
using http_forwarder_app.Utils;
using System.Collections.Immutable;

namespace http_forwarder_unit_tests;

public class RetryBackgroundServiceTests
{
    private readonly Mock<IFailedRequestStorage> _storageMock;
    private readonly Mock<IForwardingService> _forwardingServiceMock;
    private readonly Mock<ISystemClock> _clockMock;
    private readonly Mock<ITimeDelayService> _delayServiceMock;
    private readonly Mock<ILogger<RetryBackgroundService>> _loggerMock;
    private readonly TestableRetryBackgroundService _service;
    private readonly Mock<IConfiguration> _configMock;
    private readonly CancellationTokenSource _cts;
    private readonly Mock<IHostApplicationLifetime> _lifetimeMock = new();
    private readonly DateTimeOffset _startTime;


    public RetryBackgroundServiceTests()
    {
        _storageMock = new Mock<IFailedRequestStorage>();
        _forwardingServiceMock = new Mock<IForwardingService>();
        _clockMock = new Mock<ISystemClock>();
        _delayServiceMock = new Mock<ITimeDelayService>();
        _loggerMock = new Mock<ILogger<RetryBackgroundService>>();
        _configMock = new Mock<IConfiguration>(MockBehavior.Loose);
        _cts = new CancellationTokenSource();
        _startTime = DateTimeOffset.UtcNow;

        _clockMock.Setup(x => x.UtcNow).Returns(_startTime);
        _lifetimeMock.Setup(x => x.ApplicationStarted).Returns(new CancellationToken(canceled: true));
        var configRetryPolicyMaxConcurrencyMock = new Mock<IConfigurationSection>(MockBehavior.Loose);
        configRetryPolicyMaxConcurrencyMock.Setup(x => x.Value).Returns("1");
        var configRetryBackgroundMonitoringEnabledMock = new Mock<IConfigurationSection>(MockBehavior.Loose);
        configRetryBackgroundMonitoringEnabledMock.Setup(x => x.Value).Returns("true");
        _configMock.Setup(x => x.GetSection(Constants.RETRY_POLICY_MAX_CONCURRENCY))
            .Returns(configRetryPolicyMaxConcurrencyMock.Object);
        _configMock.Setup(x => x.GetSection(Constants.RETRY_BACKGROUND_MONITORING_ENABLED))
            .Returns(configRetryBackgroundMonitoringEnabledMock.Object);

        _service = new TestableRetryBackgroundService(
            _storageMock.Object,
            _forwardingServiceMock.Object,
            _clockMock.Object,
            _delayServiceMock.Object,
            _loggerMock.Object,
            _configMock.Object,
            _lifetimeMock.Object);
    }

    [Fact]
    public async Task ProcessPendingAsync_ShouldRetryFailedRequestsAndRemoveOnSuccess()
    {
        // Arrange
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>()))
            .Returns([request]);

        var successResult = new HttpResponseRuleResult(
            new HttpResponseMessage(System.Net.HttpStatusCode.OK),
            rule);

        _forwardingServiceMock.Setup(x => x.ProcessPostEvent(
            request.Rule.Event,
            It.IsAny<string>(),
            request.RequestBody,
            request.RequestHeaders, request.IsCallerBody))
            .ReturnsAsync(successResult);

        // Act
        _cts.CancelAfter(TimeSpan.FromSeconds(2));
        await _service.ProcessPendingAsync(_startTime.AddSeconds(1), _cts.Token);

        // Assert
        _storageMock.Verify(x => x.Remove(request.Id), Times.Once);
        _storageMock.Verify(x => x.Store(It.IsAny<FailedRequest>()), Times.Never);
    }

    [Fact]
    public async Task ProcessPendingAsync_ShouldUpdateRetryInfoOnServerErrorFailure()
    {
        // Arrange
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>()))
            .Returns([request]);

        var failureResult = new HttpResponseRuleResult(
            new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError),
            rule);

        _forwardingServiceMock.Setup(x => x.ProcessPostEvent(
            request.Rule.Event,
            It.IsAny<string>(),
            request.RequestBody,
            request.RequestHeaders, request.IsCallerBody))
            .ReturnsAsync(failureResult);

        // Act
        _cts.CancelAfter(TimeSpan.FromSeconds(2));
        await _service.ProcessPendingAsync(_startTime.AddSeconds(1), _cts.Token);

        // Assert
        _storageMock.Verify(x => x.Store(It.Is<FailedRequest>(r =>
            r.Id == request.Id &&
            r.AttemptCount == request.AttemptCount + 1)),
            Times.Once);
        _storageMock.Verify(x => x.Remove(request.Id), Times.Never);
    }


    [Fact]
    public async Task ProcessPendingAsync_ShouldUpdateRetryInfoOnClientErrorFailure()
    {
        // Arrange
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>()))
            .Returns([request]);

        var failureResult = new HttpResponseRuleResult(
            new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest),
            rule);

        _forwardingServiceMock.Setup(x => x.ProcessPostEvent(
            request.Rule.Event,
            It.IsAny<string>(),
            request.RequestBody,
            request.RequestHeaders, request.IsCallerBody))
            .ReturnsAsync(failureResult);

        // Act
        _cts.CancelAfter(TimeSpan.FromSeconds(2));
        await _service.ProcessPendingAsync(_startTime.AddSeconds(1), _cts.Token);

        // Assert
        _storageMock.Verify(x => x.Store(It.IsAny<FailedRequest>()), Times.Never);
        _storageMock.Verify(x => x.Remove(request.Id), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_WhenNoRequests_ShouldWaitAndLoop()
    {
        // Arrange
        _storageMock.Setup(s => s.GetAllRequests()).Returns([]);
        _storageMock.Setup(s => s.GetRequestsDue(It.IsAny<DateTimeOffset>())).Returns([]);
        _storageMock.Setup(s => s.StorageHash).Returns(1);

        _delayServiceMock.Setup(d => d.DelayAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback(() => _cts.Cancel()) // Cancel on first delay to exit loop
            .Returns(Task.CompletedTask);

        // Act
        await _service.ExecuteAsync(_cts.Token);

        // Assert
        _storageMock.Verify(s => s.GetRequestsDue(It.IsAny<DateTimeOffset>()), Times.Once);
        _storageMock.Verify(s => s.GetAllRequests(), Times.Once);
        _storageMock.Verify(x => x.Remove(It.IsAny<Guid>()), Times.Never);
        _storageMock.Verify(x => x.Store(It.IsAny<FailedRequest>()), Times.Never);
        _delayServiceMock.Verify(d => d.DelayAsync(TimeSpan.FromHours(1), It.IsAny<CancellationToken>()), Times.Once);
        _forwardingServiceMock.Verify(f => f.ProcessPostEvent(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ImmutableDictionary<string, string>>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_WhenRequestsAreDue_ShouldProcessThem()
    {
        // Arrange
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        _storageMock.Setup(s => s.GetRequestsDue(It.IsAny<DateTimeOffset>())).Returns([request]);
        _storageMock.Setup(s => s.GetAllRequests()).Returns([]); // No more requests after processing
        _storageMock.Setup(s => s.StorageHash).Returns(1);

        var successResult = new HttpResponseRuleResult(new(System.Net.HttpStatusCode.OK), rule);
        _forwardingServiceMock.Setup(f => f.ProcessPostEvent(request.Rule.Event, request.RequestHostUrl, request.RequestBody, request.RequestHeaders, request.IsCallerBody))
            .ReturnsAsync(successResult);

        _delayServiceMock.Setup(d => d.DelayAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback(() => _cts.Cancel())
            .Returns(Task.CompletedTask);

        // Act
        await _service.ExecuteAsync(_cts.Token);

        // Assert
        _storageMock.Verify(s => s.GetRequestsDue(It.IsAny<DateTimeOffset>()), Times.Once);
        _forwardingServiceMock.Verify(f => f.ProcessPostEvent(request.Rule.Event, request.RequestHostUrl, request.RequestBody, request.RequestHeaders, request.IsCallerBody), Times.Once);
        _storageMock.Verify(s => s.Remove(request.Id), Times.Once);
        _delayServiceMock.Verify(d => d.DelayAsync(TimeSpan.FromHours(1), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_WhenStorageChanges_ShouldReEvaluate()
    {
        // Arrange
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        var nextAttemptTime = _startTime.AddMinutes(10);
        var requestInFuture = request with { NextAttempt = nextAttemptTime };

        var storageHash = 1;
        _storageMock.Setup(s => s.StorageHash).Returns(() => storageHash);
        _storageMock.SetupSequence(s => s.GetAllRequests())
            .Returns([]) // First call, no requests
            .Returns([requestInFuture]); // Second call, after hash change

        _storageMock.Setup(s => s.GetRequestsDue(It.IsAny<DateTimeOffset>())).Returns([]);

        var delayCallCount = 0;
        _delayServiceMock.Setup(d => d.DelayAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<TimeSpan, CancellationToken>((delay, token) =>
            {
                delayCallCount++;
                if (delayCallCount == 1)
                {
                    // After first loop, simulate storage change
                    storageHash = 2;
                }
                else
                {
                    _cts.Cancel();
                }
            })
            .Returns(Task.CompletedTask);

        // Act
        await _service.ExecuteAsync(_cts.Token);

        // Assert
        _storageMock.Verify(s => s.GetRequestsDue(It.IsAny<DateTimeOffset>()), Times.Exactly(2));
        _storageMock.Verify(s => s.GetAllRequests(), Times.Exactly(2));
        _delayServiceMock.Verify(d => d.DelayAsync(TimeSpan.FromHours(1), It.IsAny<CancellationToken>()), Times.Once);
        delayCallCount.ShouldBe(2);
    }

    public static TheoryData<Exception> AttemptExceptions => new()
    {
        new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"),
        new TaskCanceledException("Request timed out"),
        new InvalidOperationException("Unexpected")
    };

    [Theory]
    [MemberData(nameof(AttemptExceptions), DisableDiscoveryEnumeration = true)]
    public async Task ProcessPendingAsync_WhenAttemptThrows_ShouldUseExponentialDelay(Exception exception)
    {
        var rule = CreateRule();
        var request = CreateTestRequest(rule) with { AttemptCount = 3 };
        SetupThrowingAttempt(request, rule, exception);

        await _service.ProcessPendingAsync(_startTime, CancellationToken.None);

        _storageMock.Verify(x => x.Store(It.Is<FailedRequest>(r =>
            r.Id == request.Id &&
            r.AttemptCount == 4 &&
            r.LastAttempt == _startTime &&
            r.NextAttempt == _startTime.AddMinutes(2))), Times.Once);
        _storageMock.Verify(x => x.Remove(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task ProcessPendingAsync_WhenAttemptThrows_ShouldRemoveRequestPastRuleExpiry()
    {
        var rule = CreateRule() with { Retry = RuleRetry.Create(allow: true, expiry: TimeSpan.FromMinutes(5)) };
        var request = CreateTestRequest(rule);
        SetupThrowingAttempt(request, rule, new HttpRequestException("Connection refused"));

        await _service.ProcessPendingAsync(_startTime, CancellationToken.None);

        _storageMock.Verify(x => x.Remove(request.Id), Times.Once);
        _storageMock.Verify(x => x.Store(It.IsAny<FailedRequest>()), Times.Never);
    }

    [Fact]
    public async Task ProcessPendingAsync_WhenAttemptThrowsAndRuleDisallowsRetry_ShouldRemoveRequest()
    {
        var rule = CreateRule() with { Retry = RuleRetry.DisabledDefault };
        var request = CreateTestRequest(rule);
        SetupThrowingAttempt(request, rule, new HttpRequestException("Connection refused"));

        await _service.ProcessPendingAsync(_startTime, CancellationToken.None);

        _storageMock.Verify(x => x.Remove(request.Id), Times.Once);
        _storageMock.Verify(x => x.Store(It.IsAny<FailedRequest>()), Times.Never);
    }

    [Fact]
    public async Task ProcessPendingAsync_WhenShutdownInterruptsAttempt_ShouldNotCountIt()
    {
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>())).Returns([request]);
        _forwardingServiceMock.Setup(x => x.ProcessPostEvent(request.Rule.Event, It.IsAny<string>(), request.RequestBody, request.RequestHeaders, request.IsCallerBody))
            .Returns(() =>
            {
                _cts.Cancel();
                throw new TaskCanceledException("Stopping");
            });

        await _service.ProcessPendingAsync(_startTime, _cts.Token).IgnoreCancellation();

        _forwardingServiceMock.Verify(x => x.ProcessPostEvent(request.Rule.Event, It.IsAny<string>(), request.RequestBody, request.RequestHeaders, request.IsCallerBody), Times.Once);
        _storageMock.Verify(x => x.Store(It.IsAny<FailedRequest>()), Times.Never);
        _storageMock.Verify(x => x.Remove(It.IsAny<Guid>()), Times.Never);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.OK)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable)]
    public async Task ExecuteAsync_WhenOutcomeCannotBeSaved_ShouldSaveItLaterWithoutSendingAgain(System.Net.HttpStatusCode status)
    {
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        using var directory = new StorageDirectory(request);
        SetupAttempt(request, rule, status);
        // A directory with the name of the temporary file makes every write fail
        var blocker = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(directory.StorageFile)!, "storage.json.tmp"));
        var passes = 0;
        var delays = StopAtDelay(4, onDelay: _ =>
        {
            directory.ReadRequests().Single().AttemptCount.ShouldBe(request.AttemptCount);
            if (++passes == 3) blocker.Delete();
        });

        await CreateServiceWithRealStorage(directory).ExecuteAsync(_cts.Token);

        delays.Take(3).ShouldAllBe(delay => delay == Constants.RetryIntervalMin);
        VerifyAttempts(request, Times.Once());
        if (status == System.Net.HttpStatusCode.OK) directory.ReadRequests().ShouldBeEmpty();
        else directory.ReadRequests().Single().AttemptCount.ShouldBe(request.AttemptCount + 1);
    }

    [Fact]
    public async Task ExecuteAsync_WhenRequestWaitsForWorkerPastExpiry_ShouldStillSendIt()
    {
        var rule = CreateRule();
        var first = CreateTestRequest(rule);
        var second = CreateTestRequest(rule) with { RequestBody = "second", FirstAttempt = _startTime - Constants.RetryExpiry, NextAttempt = _startTime };
        using var directory = new StorageDirectory(first, second);
        SetupSuccessfulAttempt(second, rule);
        _forwardingServiceMock.Setup(x => x.ProcessPostEvent(first.Rule.Event, It.IsAny<string>(), first.RequestBody, It.IsAny<IDictionary<string, string>>(), first.IsCallerBody))
            .ReturnsAsync(() =>
            {
                _clockMock.Setup(x => x.UtcNow).Returns(_startTime.AddMinutes(2));
                return new HttpResponseRuleResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK), rule);
            });
        StopAtDelay(1);

        await CreateServiceWithRealStorage(directory).ExecuteAsync(_cts.Token);

        VerifyAttempts(second, Times.Once());
    }

    [Fact]
    public async Task ExecuteAsync_WhenRequestHasNoRule_ShouldRemoveItAndProcessTheOthers()
    {
        var rule = CreateRule();
        var damaged = CreateTestRequest(rule) with { Rule = null! };
        var request = CreateTestRequest(rule);
        using var directory = new StorageDirectory(damaged, request);
        SetupSuccessfulAttempt(request, rule);
        StopAtDelay(1);

        await CreateServiceWithRealStorage(directory).ExecuteAsync(_cts.Token);

        VerifyAttempts(request, Times.Once());
        directory.ReadRequests().ShouldBeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_AfterRestart_ShouldProcessOverdueRequestInExistingStorage()
    {
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        using var directory = new StorageDirectory(request);
        SetupSuccessfulAttempt(request, rule);
        StopAtDelay(1);

        await CreateServiceWithRealStorage(directory).ExecuteAsync(_cts.Token);

        VerifyAttempts(request, Times.Once());
        directory.ReadRequests().ShouldBeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_AfterRestart_ShouldWaitForStoredNextAttempt()
    {
        var rule = CreateRule();
        var request = CreateTestRequest(rule) with { NextAttempt = _startTime.AddMinutes(10) };
        using var directory = new StorageDirectory(request);
        SetupSuccessfulAttempt(request, rule);
        var delays = StopAtDelay(2, onDelay: delay =>
        {
            if (delay == TimeSpan.FromMinutes(10)) VerifyAttempts(request, Times.Never());
            _clockMock.Setup(x => x.UtcNow).Returns(_startTime + delay);
        });

        await CreateServiceWithRealStorage(directory).ExecuteAsync(_cts.Token);

        delays[0].ShouldBe(TimeSpan.FromMinutes(10));
        VerifyAttempts(request, Times.Once());
    }

    [Fact]
    public async Task ExecuteAsync_AfterRestart_ShouldRemoveExpiredRequestWithoutSendingIt()
    {
        var rule = CreateRule();
        var request = CreateTestRequest(rule) with { FirstAttempt = _startTime.AddHours(-30), NextAttempt = _startTime.AddHours(-29) };
        using var directory = new StorageDirectory(request);
        SetupSuccessfulAttempt(request, rule);
        StopAtDelay(1);

        await CreateServiceWithRealStorage(directory).ExecuteAsync(_cts.Token);

        VerifyAttempts(request, Times.Never());
        directory.ReadRequests().ShouldBeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_WhenExpiryIsShorterThanFirstDelay_ShouldStillMakeTheAttempt()
    {
        var rule = CreateRule() with { Retry = RuleRetry.Create(allow: true, expiry: TimeSpan.FromSeconds(10)) };
        var request = CreateTestRequest(rule) with { FirstAttempt = _startTime.AddSeconds(-31), NextAttempt = _startTime.AddSeconds(-1) };
        using var directory = new StorageDirectory(request);
        _forwardingServiceMock.Setup(x => x.FindLocalRule(request.Rule.Method, request.Rule.Event)).Returns(rule);
        SetupSuccessfulAttempt(request, rule);

        StopAtDelay(1);

        await CreateServiceWithRealStorage(directory).ExecuteAsync(_cts.Token);

        VerifyAttempts(request, Times.Once());
    }

    [Fact]
    public async Task ExecuteAsync_WhenStorageIsUnreadable_ShouldWaitAndTryAgain()
    {
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        using var directory = new StorageDirectory(request);
        var validContent = File.ReadAllText(directory.StorageFile);
        File.WriteAllText(directory.StorageFile, "[{");
        SetupSuccessfulAttempt(request, rule);
        var delays = StopAtDelay(2, onDelay: _ => File.WriteAllText(directory.StorageFile, validContent));

        await CreateServiceWithRealStorage(directory).ExecuteAsync(_cts.Token);

        delays[0].ShouldBe(Constants.RetryIntervalMin);
        VerifyAttempts(request, Times.Once());
    }

    [Fact]
    public async Task ExecuteAsync_BeforeTheServerListens_ShouldNotSend()
    {
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>())).Returns([request]);
        _storageMock.Setup(x => x.GetAllRequests()).Returns([]);
        SetupSuccessfulAttempt(request, rule);
        StopAtDelay(1);
        using var started = new CancellationTokenSource();
        _lifetimeMock.Setup(x => x.ApplicationStarted).Returns(started.Token);

        // Without the wait, this call reads the storage before it returns
        var execution = _service.ExecuteAsync(_cts.Token);
        _storageMock.Verify(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>()), Times.Never);
        started.Cancel();
        await execution.WaitAsync(TimeSpan.FromSeconds(10));

        VerifyAttempts(request, Times.Once());
    }

    [Fact]
    public async Task ExecuteAsync_WhenRequestExpiresWhileStorageIsUnreadable_ShouldStillSendIt()
    {
        var rule = CreateRule();
        var request = CreateTestRequest(rule) with { FirstAttempt = _startTime - Constants.RetryExpiry, NextAttempt = _startTime };
        using var directory = new StorageDirectory(request);
        var validContent = File.ReadAllText(directory.StorageFile);
        File.WriteAllText(directory.StorageFile, "[{");
        SetupSuccessfulAttempt(request, rule);
        StopAtDelay(2, onDelay: _ =>
        {
            File.WriteAllText(directory.StorageFile, validContent);
            _clockMock.Setup(x => x.UtcNow).Returns(_startTime.AddMinutes(5));
        });

        await CreateServiceWithRealStorage(directory).ExecuteAsync(_cts.Token);

        VerifyAttempts(request, Times.Once());
    }

    private List<TimeSpan> StopAtDelay(int count, Action<TimeSpan>? onDelay = null)
    {
        var delays = new List<TimeSpan>();
        _delayServiceMock.Setup(d => d.DelayAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<TimeSpan, CancellationToken>((delay, _) =>
            {
                delays.Add(delay);
                if (delays.Count >= count) _cts.Cancel();
                else onDelay?.Invoke(delay);
            })
            .Returns(Task.CompletedTask);
        return delays;
    }

    private void SetupSuccessfulAttempt(FailedRequest request, ForwardingRule rule) => SetupAttempt(request, rule, System.Net.HttpStatusCode.OK);

    private void SetupAttempt(FailedRequest request, ForwardingRule rule, System.Net.HttpStatusCode status) =>
        _forwardingServiceMock.Setup(x => x.ProcessPostEvent(request.Rule.Event, It.IsAny<string>(), request.RequestBody, It.IsAny<IDictionary<string, string>>(), request.IsCallerBody))
            .ReturnsAsync(() => new HttpResponseRuleResult(new HttpResponseMessage(status), rule));

    private void VerifyAttempts(FailedRequest request, Times times) =>
        _forwardingServiceMock.Verify(x => x.ProcessPostEvent(request.Rule.Event, It.IsAny<string>(), request.RequestBody, It.IsAny<IDictionary<string, string>>(), request.IsCallerBody), times);

    private TestableRetryBackgroundService CreateServiceWithRealStorage(StorageDirectory directory) => new(
        new FailedRequestStorage(directory.Configuration, _clockMock.Object, Mock.Of<ILogger<FailedRequestStorage>>()),
        _forwardingServiceMock.Object, _clockMock.Object, _delayServiceMock.Object, _loggerMock.Object, _configMock.Object, _lifetimeMock.Object);

    // A storage directory that an earlier run of the app left behind
    private sealed class StorageDirectory : IDisposable
    {
        private readonly string _path = Directory.CreateTempSubdirectory("http_forwarder_test_").FullName;

        public StorageDirectory(params FailedRequest[] requests)
        {
            Configuration = new ConfigurationBuilder().AddInMemoryCollection([new(Constants.STORAGE_DIR_PATH, _path)]).Build();
            File.WriteAllText(StorageFile, JsonUtils.Serialize(requests, true));
        }

        public IConfiguration Configuration { get; }
        public string StorageFile => Path.Combine(_path, "storage.json");
        public List<FailedRequest> ReadRequests() => JsonUtils.Deserialize<List<FailedRequest>>(File.ReadAllText(StorageFile))!;
        public void Dispose() => Directory.Delete(_path, recursive: true);
    }

    private void SetupThrowingAttempt(FailedRequest request, ForwardingRule rule, Exception exception)
    {
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>())).Returns([request]);
        _forwardingServiceMock.Setup(x => x.FindLocalRule(request.Rule.Method, request.Rule.Event)).Returns(rule);
        _forwardingServiceMock.Setup(x => x.ProcessPostEvent(request.Rule.Event, It.IsAny<string>(), request.RequestBody, request.RequestHeaders, request.IsCallerBody))
            .ThrowsAsync(exception);
    }

    private FailedRequest CreateTestRequest(ForwardingRule rule)
    {
        return new FailedRequest(
            Id: Guid.NewGuid(),
            Rule: rule.ToMinimal(),
            RequestBody: "test-body",
            RequestHostUrl: "http://localhost:5000",
            RequestHeaders: new Dictionary<string, string> { { "Content-Type", "application/json" }, { "X-Test", "true" } }.ToImmutableSortedDictionary(),
            FirstAttempt: _startTime.AddMinutes(-5),
            LastAttempt: _startTime.AddMinutes(-5),
            AttemptCount: 1,
            NextAttempt: _startTime.AddMinutes(-1),
            LastError: "test error");
    }

    private static ForwardingRule CreateRule()
    {
        return new ForwardingRule(
            method: "POST",
            @event: "test-event",
            targetUrl: "http://test.com") with
        {
            HasContent = true,
            Content = "test-content",
            Retry = RuleRetry.AllowedDefault
        };
    }

    // Helper class to expose ExecuteAsync for testing
    private class TestableRetryBackgroundService : RetryBackgroundService
    {
        public TestableRetryBackgroundService(
            IFailedRequestStorage storage,
            IForwardingService forwardingService,
            ISystemClock clock,
            ITimeDelayService timeDelayService,
            ILogger<RetryBackgroundService> logger,
            IConfiguration configuration,
            IHostApplicationLifetime lifetime)
            : base(storage, forwardingService, clock, timeDelayService, logger, configuration, lifetime)
        {
        }
        public new Task ExecuteAsync(CancellationToken stoppingToken) => base.ExecuteAsync(stoppingToken);

        public Task ProcessPendingAsync(DateTimeOffset asOf, CancellationToken stoppingToken) => base.ProcessPendingAsync(asOf, stoppingToken);
    }

    [Fact]
    public async Task ProcessPendingAsync_DispatchesStoredDeleteAndDisposesResponse()
    {
        var rule = CreateRule() with { Method = "DELETE" };
        var request = CreateTestRequest(rule);
        var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("ok") };
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>())).Returns([request]);
        _forwardingServiceMock.Setup(x => x.ProcessDeleteEvent(request.Rule.Event, request.RequestHostUrl, request.RequestHeaders))
            .ReturnsAsync(new HttpResponseRuleResult(response, rule));

        await _service.ProcessPendingAsync(_startTime.AddSeconds(1), CancellationToken.None);

        _forwardingServiceMock.Verify(x => x.ProcessDeleteEvent(request.Rule.Event, request.RequestHostUrl, request.RequestHeaders), Times.Once);
        _forwardingServiceMock.Verify(x => x.ProcessPostEvent(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<bool>()), Times.Never);
        _storageMock.Verify(x => x.Remove(request.Id), Times.Once);
        await Shouldly.Should.ThrowAsync<ObjectDisposedException>(() => response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ProcessPendingAsync_DispatchesStoredPutAndUpdatesSameRetryRecord()
    {
        var rule = CreateRule() with { Method = "PUT" };
        var request = CreateTestRequest(rule);
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>())).Returns([request]);
        _forwardingServiceMock.Setup(x => x.ProcessPutEvent(request.Rule.Event, request.RequestHostUrl, request.RequestBody, request.RequestHeaders, request.IsCallerBody))
            .ReturnsAsync(new HttpResponseRuleResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError), rule));

        await _service.ProcessPendingAsync(_startTime.AddSeconds(1), CancellationToken.None);

        _forwardingServiceMock.Verify(x => x.ProcessPutEvent(request.Rule.Event, request.RequestHostUrl, request.RequestBody, request.RequestHeaders, request.IsCallerBody), Times.Once);
        _forwardingServiceMock.Verify(x => x.ProcessPostEvent(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDictionary<string, string>>(), It.IsAny<bool>()), Times.Never);
        _storageMock.Verify(x => x.Store(It.Is<FailedRequest>(r => r.Id == request.Id && r.AttemptCount == request.AttemptCount + 1)), Times.Once);
    }

    [Fact]
    public async Task ProcessPendingAsync_ShouldRemoveRequestOnNoRuleFound()
    {
        // Arrange
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>()))
            .Returns(new List<FailedRequest> { request });

        NoMatchingRuleResult noRuleResult = new();

        _forwardingServiceMock.Setup(x => x.ProcessPostEvent(
            request.Rule.Event,
            It.IsAny<string>(),
            request.RequestBody,
            request.RequestHeaders, request.IsCallerBody))
            .ReturnsAsync(noRuleResult);

        // Act
        _cts.CancelAfter(TimeSpan.FromSeconds(2));
        await _service.ProcessPendingAsync(_startTime.AddSeconds(1), _cts.Token);

        // Assert
        _storageMock.Verify(x => x.Store(It.IsAny<FailedRequest>()), Times.Never);
        _storageMock.Verify(x => x.Remove(request.Id), Times.Once);
    }

    [Fact]
    public async Task ProcessPendingAsync_ShouldRemoveRequestOnNoBody()
    {
        // Arrange
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>()))
            .Returns(new List<FailedRequest> { request });

        NoBodyRuleResult noBodyResult = new();

        _forwardingServiceMock.Setup(x => x.ProcessPostEvent(
            request.Rule.Event,
            It.IsAny<string>(),
            request.RequestBody,
            request.RequestHeaders, request.IsCallerBody))
            .ReturnsAsync(noBodyResult);

        // Act
        _cts.CancelAfter(TimeSpan.FromSeconds(2));
        await _service.ProcessPendingAsync(_startTime.AddSeconds(1), _cts.Token);

        // Assert
        _storageMock.Verify(x => x.Store(It.IsAny<FailedRequest>()), Times.Never);
        _storageMock.Verify(x => x.Remove(request.Id), Times.Once);
    }

    [Fact]
    public async Task ProcessPendingAsync_ShouldRemoveRequestOnRemoteRule()
    {
        // Arrange
        var rule = CreateRule();
        var request = CreateTestRequest(rule);
        _storageMock.Setup(x => x.GetRequestsDue(It.IsAny<DateTimeOffset>()))
            .Returns([request]);

        RemoteRuleFoundResult remoteRuleResult = new(rule);

        _forwardingServiceMock.Setup(x => x.ProcessPostEvent(
            request.Rule.Event,
            It.IsAny<string>(),
            request.RequestBody,
            request.RequestHeaders, request.IsCallerBody))
            .ReturnsAsync(remoteRuleResult);

        // Act
        _cts.CancelAfter(TimeSpan.FromSeconds(2));
        await _service.ProcessPendingAsync(_startTime.AddSeconds(1), _cts.Token);

        // Assert
        _storageMock.Verify(x => x.Store(It.IsAny<FailedRequest>()), Times.Never);
        _storageMock.Verify(x => x.Remove(request.Id), Times.Once);
    }
}
