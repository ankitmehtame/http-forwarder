using Microsoft.Extensions.Configuration;
using Moq;
using http_forwarder_app.Models;
using http_forwarder_app.Services;
using Shouldly;
using Microsoft.Extensions.Internal;
using http_forwarder_app;
using http_forwarder_app.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;

namespace http_forwarder_unit_tests;

public class FailedRequestStorageTests : IDisposable
{
    private readonly string _storageDir;
    private readonly string _testFilePath;
    private readonly FailedRequestStorage _storage;
    private readonly DateTimeOffset _startTime;
    private readonly Mock<ISystemClock> _mockClock;


    public FailedRequestStorageTests()
    {
        var mockStorageLogger = new Mock<ILogger<FailedRequestStorage>>(MockBehavior.Loose);
        var configMock = new Mock<IConfiguration>();
        _storageDir = Path.Combine(Path.GetTempPath(), $"http_forwarder_test_{Guid.NewGuid()}");
        var storageDir = _storageDir;
        Directory.CreateDirectory(storageDir);

        var configSectionMock = new Mock<IConfigurationSection>();
        configSectionMock.Setup(x => x.Value).Returns(storageDir);
        configMock.Setup(x => x.GetSection(It.Is<string>(s => s.EndsWith("GetAppRoot")))).Returns(configSectionMock.Object);
        configMock.Setup(x => x.GetSection(Constants.STORAGE_DIR_PATH)).Returns(configSectionMock.Object);

        _mockClock = new Mock<ISystemClock>();
        _startTime = DateTimeOffset.UtcNow;
        _mockClock.Setup(x => x.UtcNow).Returns(_startTime);
        _storage = new FailedRequestStorage(configMock.Object, _mockClock.Object, mockStorageLogger.Object);
        _testFilePath = Path.Combine(_storageDir, "storage.json");
    }

    [Fact]
    public void Store_ShouldPersistRequest()
    {
        // Arrange
        var request = CreateTestRequest();

        // Act
        _storage.Store(request);

        // Assert
        var stored = File.ReadAllText(_testFilePath);
        stored.ShouldContain(request.Id.ToString());
        stored.ShouldContain(request.Rule.Event);
    }

    [Fact]
    public void Store_ShouldLoadRequests()
    {
        // Arrange
        var request1 = CreateTestRequest();
        var request2 = CreateTestRequest();

        // Act
        _storage.Store(request1);
        _storage.Store(request2);

        // Assert
        var stored = _storage.GetAllRequests();
        stored.Count.ShouldBe(2);
        stored.ShouldContain(r => r.Id == request1.Id);
        stored.ShouldContain(r => r.Id == request2.Id);
    }

    [Fact]
    public void GetPendingRequests_ShouldReturnRequestsDueForRetry()
    {
        // Arrange
        var pastRequest = CreateTestRequest(_startTime.AddMinutes(-5));
        var futureRequest = CreateTestRequest(_startTime.AddMinutes(5));
        _storage.Store(pastRequest);
        _storage.Store(futureRequest);

        // Act
        var pending = _storage.GetRequestsDue(_startTime);

        // Assert
        pending.Count.ShouldBe(1);
        pending[0].Id.ShouldBe(pastRequest.Id);
    }

    [Fact]
    public void GetRequestsDue_ShouldSkipNullEntries()
    {
        var request = CreateTestRequest(_startTime);
        File.WriteAllText(_testFilePath, $"[null, {JsonUtils.Serialize(request, true)}]");

        _storage.GetRequestsDue().Single().Id.ShouldBe(request.Id);
    }

    [Fact]
    public void Remove_ShouldDeleteRequest()
    {
        // Arrange
        var pastTime = _startTime.AddMinutes(-5);
        var request1 = CreateTestRequest(pastTime);
        var request2 = CreateTestRequest(pastTime);
        _storage.Store(request1);
        _storage.Store(request2);

        // Act
        _storage.Remove(request1.Id);

        // Assert
        var remaining = _storage.GetAllRequests();
        remaining.Count.ShouldBe(1);
        remaining[0].Id.ShouldBe(request2.Id);
    }

    [Fact]
    public void Updated_ShouldUpdateRequest()
    {
        // Arrange
        var request1 = CreateTestRequest();
        var request2 = CreateTestRequest();
        _storage.Store(request1);
        _storage.Store(request2);

        // Act
        var updatedRequest1 = request1 with { LastError = "Updated error", AttemptCount = request1.AttemptCount + 1, LastAttempt = DateTimeOffset.UtcNow, NextAttempt = DateTimeOffset.UtcNow.AddSeconds(30) };
        _storage.Store(updatedRequest1);

        // Assert
        var remaining = _storage.GetAllRequests();
        remaining.Count.ShouldBe(2);
        remaining[0].Id.ShouldBe(request1.Id);
        remaining[1].Id.ShouldBe(request2.Id);
    }

    private FailedRequest CreateTestRequest(DateTimeOffset? nextAttempt = null)
    {
        ForwardingRule rule = new(method: "POST", @event: "test-event", targetUrl: "http://test.com")
        {
            HasContent = true,
            Content = "test-content",
            Retry = RuleRetry.AllowedDefault
        };

        return new FailedRequest(
            Id: Guid.NewGuid(),
            Rule: rule.ToMinimal(),
            RequestHostUrl: "http://locahost:5000",
            RequestBody: "test-body",
            RequestHeaders: new Dictionary<string, string> { { "X-Test", "true" }, { "Content-Type", "application/json" } }.ToImmutableSortedDictionary(),
            FirstAttempt: _startTime,
            LastAttempt: _startTime,
            AttemptCount: 1,
            NextAttempt: nextAttempt ?? _startTime.AddMinutes(1),
            LastError: "test error"
        );
    }

    public void Dispose()
    {
        if (Directory.Exists(_storageDir))
        {
            Directory.Delete(_storageDir, true);
        }
    }

    [Fact]
    public void Remove_ShouldCreateArchiveFile()
    {
        // Arrange
        var request = CreateTestRequest();
        _storage.Store(request);
        var archiveFilePath = Path.Combine(_storageDir, $"archive-{request.Id}.json");

        // Act
        _storage.Remove(request.Id);

        // Assert
        File.Exists(archiveFilePath).ShouldBeTrue();
    }

    [Fact]
    public void Remove_ShouldStoreCorrectContentInArchiveFile()
    {
        // Arrange
        var request = CreateTestRequest();
        _storage.Store(request);
        var archiveFilePath = Path.Combine(_storageDir, $"archive-{request.Id}.json");

        // Act
        _storage.Remove(request.Id);

        // Assert
        var archiveContent = File.ReadAllText(archiveFilePath);
        var archivedRequest = JsonUtils.Deserialize<ArchivedRequest>(archiveContent);
        archivedRequest.ShouldBe(new ArchivedRequest(request.Id, "test-event", "POST", request.FirstAttempt, request.LastAttempt, request.AttemptCount, BodyBytes: 9));
        archiveContent.ShouldNotContain(request.RequestBody);
        archiveContent.ShouldNotContain("X-Test");
        archiveContent.ShouldNotContain(request.LastError!);
    }

    [Fact]
    public void Remove_WhenArchiveCannotBeWritten_ShouldStillRemoveRequest()
    {
        var request = CreateTestRequest();
        _storage.Store(request);
        Directory.CreateDirectory(Path.Combine(_storageDir, $"archive-{request.Id}.json"));

        _storage.Remove(request.Id);

        _storage.GetAllRequests().ShouldBeEmpty();
        Directory.GetFiles(_storageDir, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public void RemoveExpiredArchives_WhenOneArchiveHasAnImpossibleDate_ShouldRemoveAll()
    {
        var damaged = CreateTestRequest() with { FirstAttempt = DateTimeOffset.MaxValue };
        var expired = CreateTestRequest() with { FirstAttempt = _startTime - Constants.RetryExpiry };
        foreach (var request in new[] { damaged, expired })
        {
            File.WriteAllText(Path.Combine(_storageDir, $"archive-{request.Id}.json"), JsonUtils.Serialize(request, true));
        }

        _storage.RemoveExpiredArchives();

        Directory.GetFiles(_storageDir, "archive-*").ShouldBeEmpty();
    }

    [Fact]
    public void RemoveExpiredArchives_ShouldHandleArchivesFromOlderVersions()
    {
        var expired = CreateTestRequest() with { FirstAttempt = _startTime - Constants.RetryExpiry };
        var current = CreateTestRequest();
        foreach (var request in new[] { expired, current })
        {
            File.WriteAllText(Path.Combine(_storageDir, $"archive-{request.Id}.json"), JsonUtils.Serialize(request, true));
        }

        _storage.RemoveExpiredArchives();

        Directory.GetFiles(_storageDir, "archive-*").Select(Path.GetFileName).ShouldBe([$"archive-{current.Id}.json"]);
    }

    [Fact]
    public void Files_ShouldBeReadableOnlyByOwner()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var request = CreateTestRequest();
        // An interrupted write can leave this file
        File.WriteAllText(_testFilePath + ".tmp", "partial");

        _storage.Store(request);
        File.GetUnixFileMode(_testFilePath).ShouldBe(ownerOnly);
        _storage.Remove(request.Id);

        File.GetUnixFileMode(_testFilePath).ShouldBe(ownerOnly);
        File.GetUnixFileMode(Path.Combine(_storageDir, $"archive-{request.Id}.json")).ShouldBe(ownerOnly);
        Directory.GetFiles(_storageDir).Length.ShouldBe(2);
    }

    [Fact]
    public void Constructor_ShouldRestrictFilesFromOlderVersions()
    {
        if (OperatingSystem.IsWindows()) return;
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var archive = Path.Combine(_storageDir, $"archive-{Guid.NewGuid()}.json");
        File.WriteAllText(_testFilePath + ".tmp", "partial");
        File.WriteAllText(archive + ".tmp", "partial");
        foreach (var file in new[] { _testFilePath, archive })
        {
            File.WriteAllText(file, "[]");
            File.SetUnixFileMode(file, ownerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new(Constants.STORAGE_DIR_PATH, _storageDir)]).Build();

        using var storage = new FailedRequestStorage(configuration, _mockClock.Object, Mock.Of<ILogger<FailedRequestStorage>>());

        File.GetUnixFileMode(_testFilePath).ShouldBe(ownerOnly);
        File.GetUnixFileMode(archive).ShouldBe(ownerOnly);
        Directory.GetFiles(_storageDir, "*.tmp").ShouldBeEmpty();
    }

    [Fact]
    public void RemoveOldArchives_ShouldRemoveExpiredArchives()
    {
        // Arrange
        var expiredRequest = CreateTestRequest(_startTime);
        var expiredArchiveFile = Path.Combine(_storageDir, $"archive-{expiredRequest.Id}.json");
        _storage.Store(expiredRequest);
        _storage.Remove(expiredRequest.Id);
        _mockClock.Setup(x => x.UtcNow).Returns(_startTime + Constants.RetryExpiry + TimeSpan.FromMinutes(1));

        // Act
        bool archived = File.Exists(expiredArchiveFile);
        _storage.RemoveExpiredArchives();

        // Assert
        archived.ShouldBeTrue();
        File.Exists(expiredArchiveFile).ShouldBeFalse();
    }

    [Fact]
    public void RemoveOldArchives_ShouldKeepNonExpiredArchives()
    {
        // Arrange
        var nonExpiredRequest = CreateTestRequest(_startTime);
        var nonExpiredArchiveFile = Path.Combine(_storageDir, $"archive-{nonExpiredRequest.Id}.json");
        _storage.Store(nonExpiredRequest);
        _storage.Remove(nonExpiredRequest.Id);
        _mockClock.Setup(x => x.UtcNow).Returns(_startTime + Constants.RetryExpiry - TimeSpan.FromMinutes(5));

        // Act
        _storage.RemoveExpiredArchives(); // This triggers the cleanup

        // Assert
        File.Exists(nonExpiredArchiveFile).ShouldBeTrue();
    }

    [Fact]
    public void RemoveOldArchives_ShouldRemoveUnloadableArchives()
    {
        // Arrange
        var unloadableArchiveFile = Path.Combine(_storageDir, $"archive-{Guid.NewGuid()}.json");
        File.WriteAllText(unloadableArchiveFile, "invalid json");

        // Act
        _storage.RemoveExpiredArchives(); // This triggers the cleanup

        // Assert
        File.Exists(unloadableArchiveFile).ShouldBeFalse();
    }
}