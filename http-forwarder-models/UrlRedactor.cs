namespace http_forwarder_app.Models;

public static class UrlRedactor
{
    public const string Redacted = "[redacted]";

    /// <summary>
    /// Returns scheme, host and port only. User info, path, query and fragment can hold secrets.
    /// </summary>
    public static string ToOrigin(string? url)
    {
        // On Linux an absolute path such as "/api/ping" parses as a file URI, so check the scheme too.
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return $"{uri.Scheme}://{uri.Authority}";
        }
        return Redacted;
    }
}
