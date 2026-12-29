using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Internal;
using http_forwarder_app.Models;
using http_forwarder_app.Core;
using http_forwarder_app.Utils;
using Microsoft.Extensions.Logging;

namespace http_forwarder_app.Services;

public class FailedRequestStorage : IFailedRequestStorage, IDisposable
{
    private readonly string _storageFile;
    private readonly ReaderWriterLockSlim _lock = new();
    private readonly IConfiguration _configuration;
    private readonly ISystemClock _clock;

    private int _storageHash = 0;
    private readonly ILogger<FailedRequestStorage> _logger;

    public FailedRequestStorage(IConfiguration configuration, ISystemClock clock, ILogger<FailedRequestStorage> logger)
    {
        _configuration = configuration;
        _clock = clock;
        var storageDir = configuration.GetValidStorageDirPath() ?? throw new ArgumentNullException("Storage dir path cannot be null. Please set env variable " + Constants.STORAGE_DIR_PATH);
        if (!Directory.Exists(storageDir))
        {
            Directory.CreateDirectory(storageDir);
        }
        _storageFile = configuration.GetStorageFilePath();
        _logger = logger;
        CleanUpExistingFiles(storageDir);
    }

    public int StorageHash => _storageHash;
    public event EventHandler StorageUpdated = delegate { };

    public void Store(FailedRequest request)
    {
        _lock.EnterWriteLock();
        try
        {
            var requests = Load();
            var index = requests.FindIndex(r => r.Id == request.Id);
            if (index >= 0)
            {
                requests[index] = request;
                var lastIndex = index;
                do
                {
                    lastIndex = requests.FindLastIndex(r => r.Id == request.Id);
                    if (lastIndex > index)
                    {
                        requests.RemoveAt(lastIndex);
                    }
                } while (lastIndex > index);
            }
            else
            {
                requests.Add(request);
            }
            var newContent = JsonUtils.Serialize(requests, true);
            PrivateFile.WriteAllText(_storageFile, newContent);
            var newHash = newContent.GetHashCode();
            _storageHash = newHash;
            StorageUpdated(this, EventArgs.Empty);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public List<FailedRequest> GetRequestsDue(DateTimeOffset? asOf = null)
    {
        _lock.EnterReadLock();
        try
        {
            return Load().Where(r => r.NextAttempt <= (asOf ?? _clock.UtcNow)).ToList();
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public List<FailedRequest> GetAllRequests()
    {
        _lock.EnterReadLock();
        try
        {
            return Load();
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public void Remove(Guid requestId)
    {
        _lock.EnterWriteLock();
        try
        {
            var requests = Load();
            var request = requests.FirstOrDefault(r => r.Id == requestId);
            requests.RemoveAll(r => r.Id == requestId);
            var newContent = JsonUtils.Serialize(requests, true);
            PrivateFile.WriteAllText(_storageFile, newContent);
            var newHash = newContent.GetHashCode();
            _storageHash = newHash;
            StorageUpdated(this, EventArgs.Empty);
            if (request != null)
            {
                Archive(request);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public void RemoveExpiredArchives()
    {
        _lock.EnterWriteLock();
        try
        {
            foreach (var archivePath in _configuration.GetArchiveFilePaths())
            {
                try
                {
                    RemoveArchiveIfExpired(archivePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Unable to read or remove archive {archiveFile}", Path.GetFileName(archivePath));
                }
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void RemoveArchiveIfExpired(string archivePath)
    {
        var archiveContent = File.ReadAllText(archivePath);
        ArchivedRequest? archive;
        try
        {
            // Archives from older versions hold a whole FailedRequest, which has the same FirstAttempt.
            archive = JsonUtils.Deserialize<ArchivedRequest>(archiveContent);
        }
        catch (Exception ex)
        {
            _logger.LogInformation("Removing archive {archiveFile} as it can't be loaded - {ex}", Path.GetFileName(archivePath), ex);
            File.Delete(archivePath);
            return;
        }
        // A time far in the future can only come from a damaged file
        if (archive is null || (_clock.UtcNow - archive.FirstAttempt).Duration() >= Constants.RetryExpiry)
        {
            _logger.LogInformation("Removing archive {archiveFile} as it has expired", Path.GetFileName(archivePath));
            File.Delete(archivePath);
        }
    }

    // The request is already out of the storage, so a failure here must not look like a failed removal.
    private void Archive(FailedRequest request)
    {
        var archiveFile = _configuration.GetArchiveFilePath(request.Id);
        try
        {
            var archive = new ArchivedRequest(request.Id, request.Rule.Event, request.Rule.Method, request.FirstAttempt, request.LastAttempt,
                request.AttemptCount, Encoding.UTF8.GetByteCount(request.RequestBody ?? string.Empty));
            _logger.LogInformation("Archiving request {requestId} with event {eventName} to {archiveFile}", request.Id, request.Rule.Event, Path.GetFileName(archiveFile));
            PrivateFile.WriteAllText(archiveFile, JsonUtils.Serialize(archive, true));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to archive request {requestId}", request.Id);
        }
    }

    // Older versions created files with the default mode, which other users can read. A crash can leave a temporary file.
    private void CleanUpExistingFiles(string storageDir)
    {
        var tempFiles = new[] { "storage.json", "archive-*.json" }
            .SelectMany(pattern => Directory.GetFiles(storageDir, pattern + PrivateFile.TempSuffix));
        foreach (var path in tempFiles) TryChangeFile(path, File.Delete);
        foreach (var path in _configuration.GetArchiveFilePaths().Append(_storageFile).Where(File.Exists)) TryChangeFile(path, PrivateFile.Restrict);
    }

    private void TryChangeFile(string path, Action<string> change)
    {
        try
        {
            change(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to restrict access to {file} or delete it", Path.GetFileName(path));
        }
    }

    private List<FailedRequest> Load()
    {
        if (!File.Exists(_storageFile))
        {
            return [];
        }
        var content = File.ReadAllText(_storageFile);
        _storageHash = content.GetHashCode();
        // A damaged file can hold null entries, which must not block the others
        return JsonUtils.Deserialize<List<FailedRequest?>>(content)?.OfType<FailedRequest>().ToList() ?? [];
    }

    public void Dispose()
    {
        _lock.Dispose();
        GC.SuppressFinalize(this);
    }
}
