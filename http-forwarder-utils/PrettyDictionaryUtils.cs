using http_forwarder_app.Core;
using http_forwarder_app.Models;
using Microsoft.Extensions.Configuration;

namespace http_forwarder_app.Utils;

public static class PrettyDictionaryUtils
{
    // MASKED_HEADERS adds to this list and cannot remove names from it.
    private static readonly string[] DefaultMaskedHeaders =
    [
        "Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie", "X-Api-Key", "ApiKey", "Api-Key", "X-Csrf-Token", "X-XSRF-TOKEN", "Referer",
        "X-Serverless-Authorization", "X-Forwarded-Authorization", "X-Auth-Token", "X-Access-Token",
        "X-Goog-IAP-JWT-Assertion", "X-Amz-Security-Token", "CF-Access-Jwt-Assertion", "CF-Access-Client-Secret", "X-Telegram-Bot-Api-Secret-Token"
    ];

    public static PrettyDictionary CreatePrettyDictionary(this IConfiguration configuration, IDictionary<string, string> dictionary)
    {
        return new PrettyDictionary(dictionary, configuration.CreateMaskedHeaders());
    }

    public static HashSet<string> CreateMaskedHeaders(this IConfiguration configuration)
    {
        return _memoizeMaskedHeaders.Memoize(configuration.GetMaskedHeadersValue());
    }

    private static HashSet<string> CreateMaskedHeaders(string headersValue)
    {
        return headersValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Concat(DefaultMaskedHeaders).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly Memoizer<string, HashSet<string>> _memoizeMaskedHeaders = new(CreateMaskedHeaders);
}