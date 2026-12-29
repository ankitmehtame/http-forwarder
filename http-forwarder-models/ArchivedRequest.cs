namespace http_forwarder_app.Models;

/// <summary>
/// What is kept of a stored request after its last attempt. It leaves out the headers, the body and the last error,
/// because they can hold secrets. The last error is the backend's response body, which can quote the request.
/// </summary>
public record class ArchivedRequest(
    Guid Id,
    string Event,
    string Method,
    DateTimeOffset FirstAttempt,
    DateTimeOffset LastAttempt,
    int AttemptCount,
    int BodyBytes);
