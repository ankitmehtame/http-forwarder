using http_forwarder_app.Models;
using System.Net.Sockets;
using System.Security.Authentication;

namespace http_forwarder_app.Core;

/// <summary>
/// Describes outbound failures without their raw messages. .NET quotes invalid response lines in exception messages,
/// so a backend that echoes the request puts the target path and query there.
/// </summary>
public static class OutboundError
{
    /// <summary>Lists the exception types and error codes, from the outermost exception to the root cause.</summary>
    public static string Describe(Exception exception)
    {
        var parts = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            parts.Add(current switch
            {
                HttpRequestException ex => $"{ex.GetType().Name} ({ex.HttpRequestError})",
                HttpIOException ex => $"{ex.GetType().Name} ({ex.HttpRequestError})",
                SocketException ex => $"{ex.GetType().Name} ({ex.SocketErrorCode})",
                // The TLS stack writes this message. It gives the certificate problem and has no response content.
                AuthenticationException ex => $"{ex.GetType().Name} ({ex.Message})",
                _ => current.GetType().Name
            });
        }
        return string.Join(" -> ", parts);
    }

    /// <summary>
    /// Creates a replacement that is safe to log. The original is not attached, because loggers print inner exceptions.
    /// Cancellation stays a cancellation because callers handle it. .NET can attach the raw HTTP error to it.
    /// </summary>
    public static Exception Sanitize(Exception exception, string origin)
    {
        if (exception is OperationCanceledException canceled)
        {
            return new TaskCanceledException($"Request to {origin} was canceled: {Describe(exception)}", innerException: null, canceled.CancellationToken);
        }
        var http = exception as HttpRequestException;
        return new HttpRequestException(http?.HttpRequestError ?? HttpRequestError.Unknown,
            $"Request to {origin} failed: {Describe(exception)}", inner: null, http?.StatusCode);
    }

    public static bool IsResponseReadError(Exception exception) => exception is HttpRequestException or HttpIOException or OperationCanceledException;

    public static Exception Sanitize(Exception exception, HttpResponseMessage response) =>
        Sanitize(exception, GetOrigin(response));

    public static string GetOrigin(HttpResponseMessage response) =>
        UrlRedactor.ToOrigin(response.RequestMessage?.RequestUri?.ToString());
}
