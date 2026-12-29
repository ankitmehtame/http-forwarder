using OneOf;

namespace http_forwarder_app.Models;

public interface IForwardingService
{
    /// <summary>Finds the rule that this location processes, or null if there is none.</summary>
    ForwardingRule? FindLocalRule(string method, string eventName);
    Task<OneOf<HttpResponseRuleResult, NoMatchingRuleResult, RemoteRuleFoundResult>> ProcessGetEvent(
        string eventName,
        string? requestHostUrl,
        IDictionary<string, string> requestHeaders);
    Task<OneOf<HttpResponseRuleResult, NoMatchingRuleResult, NoBodyRuleResult, RemoteRuleFoundResult>> ProcessPostEvent(
        string eventName,
        string? requestHostUrl,
        string requestContent,
        IDictionary<string, string> requestHeaders,
        bool isCallerBody);
    Task<OneOf<HttpResponseRuleResult, NoMatchingRuleResult, NoBodyRuleResult, RemoteRuleFoundResult>> ProcessPutEvent(
        string eventName,
        string? requestHostUrl,
        string requestContent,
        IDictionary<string, string> requestHeaders,
        bool isCallerBody);
    Task<OneOf<HttpResponseRuleResult, NoMatchingRuleResult, RemoteRuleFoundResult>> ProcessDeleteEvent(
        string eventName,
        string? requestHostUrl,
        IDictionary<string, string> requestHeaders);
}
