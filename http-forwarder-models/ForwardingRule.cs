using System.Collections.Immutable;
using System.ComponentModel;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace http_forwarder_app.Models;

public record class ForwardingRule
{
    public const string IgnoreAllRequestHeaders = "*";

    public ForwardingRule(string method, string @event, string targetUrl, bool hasContent, string? content, bool ignoreSslError, ImmutableDictionary<string, string> headers, ImmutableHashSet<string> ignoredRequestHeaders, ImmutableHashSet<string> tags, RuleRetry retry, ForwardingRuleMcp? mcp = null, JsonElement? bodySchema = null, RuleLogging? logging = null)
    {
        Method = method;
        Event = @event;
        TargetUrl = targetUrl;
        HasContent = hasContent;
        Content = content;
        IgnoreSslError = ignoreSslError;
        Headers = headers;
        IgnoredRequestHeaders = ignoredRequestHeaders;
        Tags = tags;
        Retry = retry;
        Mcp = mcp;
        BodySchema = bodySchema;
        Logging = logging ?? RuleLogging.Default;
    }

    public ForwardingRule(string method, string @event, string targetUrl) : this(method, @event, targetUrl, true, null, false, ImmutableDictionary<string, string>.Empty, ImmutableHashSet<string>.Empty, ImmutableHashSet<string>.Empty, RuleRetry.DisabledDefault)
    { }

    public ForwardingRule(ForwardingRuleDto dto) : this(
        dto.Method,
        dto.Event,
        dto.TargetUrl,
        dto.HasContent ?? true,
        dto.Content,
        dto.IgnoreSslError ?? false,
        dto.Headers ?? ImmutableDictionary<string, string>.Empty,
        dto.IgnoredRequestHeaders ?? ImmutableHashSet<string>.Empty,
        dto.Tags ?? ImmutableHashSet<string>.Empty,
        dto.Retry ?? RuleRetry.DisabledDefault,
        dto.Mcp,
        dto.BodySchema,
        dto.Logging)
    { }


    public string Method { get; init; }

    public string Event { get; init; }

    public string TargetUrl { get; init; }

    [DefaultValue(true)]
    public bool HasContent { get; init; }

    public string? Content { get; init; }

    public bool IgnoreSslError { get; init; }

    public ImmutableDictionary<string, string> Headers { get; init; }

    public ImmutableHashSet<string> IgnoredRequestHeaders { get; init; }

    public ImmutableHashSet<string> Tags { get; init; }

    [JsonIgnore]
    public PrettyDictionary? __PrettyHeaders { get; private set; } = null;

    [JsonIgnore]
    public string? __PrettyIgnoredRequestHeaders { get; private set; } = null;

    [JsonIgnore]
    public string? __PrettyTags { get; private set; } = null;

    public bool HasTag(string tag) => Tags.Contains(tag);

    public RuleRetry Retry { get; init; }

    public ForwardingRuleMcp? Mcp { get; init; }

    public JsonElement? BodySchema { get; init; }

    public RuleLogging Logging { get; init; }

    public override string ToString()
    {
        __PrettyHeaders ??= new(Headers);
        __PrettyIgnoredRequestHeaders ??= "[" + string.Join(", ", IgnoredRequestHeaders.Order(StringComparer.OrdinalIgnoreCase)) + "]";
        __PrettyTags ??= "[" + string.Join(", ", Tags.Order(StringComparer.OrdinalIgnoreCase)) + "]";
        var builder = new StringBuilder();
        (this with { Content = string.IsNullOrEmpty(Content) ? Content : "***" }).PrintMembers(builder);
        builder.Replace($", {nameof(TargetUrl)} = {TargetUrl}, {nameof(HasContent)} = ", $", {nameof(TargetUrl)} = {UrlRedactor.ToOrigin(TargetUrl)}, {nameof(HasContent)} = ");
        builder.Replace($", {nameof(Headers)} = System.Collections.Generic.Dictionary`2[System.String,System.String]", string.Empty);
        builder.Replace($", {nameof(Headers)} = System.Collections.Immutable.ImmutableDictionary`2[System.String,System.String]", string.Empty);
        builder.Replace($", {nameof(__PrettyHeaders)} = ", $", {nameof(Headers)} = ");
        builder.Replace($", {nameof(IgnoredRequestHeaders)} = System.Collections.Immutable.ImmutableHashSet`1[System.String]", string.Empty);
        builder.Replace($", {nameof(__PrettyIgnoredRequestHeaders)} = ", $", {nameof(IgnoredRequestHeaders)} = ");
        builder.Replace($", {nameof(Tags)} = System.Collections.Generic.HashSet`1[System.String]", string.Empty);
        builder.Replace($", {nameof(Tags)} = System.Collections.Immutable.ImmutableHashSet`1[System.String]", string.Empty);
        builder.Replace($", {nameof(__PrettyTags)} = ", $", {nameof(Tags)} = ");
        builder.Replace($", {nameof(Retry)} = {nameof(RuleRetry)} ", $", {nameof(Retry)} = ");
        var mcpIndex = builder.ToString().LastIndexOf($", {nameof(Mcp)} = ", StringComparison.Ordinal);
        if (mcpIndex >= 0) builder.Length = mcpIndex;

        return builder.ToString();
    }

    public ForwardingRuleMinimal ToMinimal()
    {
        return new ForwardingRuleMinimal(Method: Method, Event: Event, Tags: Tags);
    }
}

public record class ForwardingRuleMinimal(string Method, string Event, ImmutableHashSet<string> Tags)
{
    [JsonIgnore]
    public string __PrettyTags { get; init; } = "[" + string.Join(", ", Tags.Order(StringComparer.OrdinalIgnoreCase)) + "]";

    public override string ToString()
    {
        /*
        Tags = System.Collections.Immutable.ImmutableHashSet`1[System.String], __PrettyTags = [local, test]
        */
        var builder = new StringBuilder();
        PrintMembers(builder);
        builder.Replace($", {nameof(Tags)} = System.Collections.Immutable.ImmutableHashSet`1[System.String]", string.Empty);
        builder.Replace($", {nameof(__PrettyTags)} = ", $", {nameof(Tags)} = ");

        return builder.ToString();
    }
}

public record class ForwardingRuleDto(string Method,
    string Event,
    string TargetUrl,
    bool? HasContent = null,
    string? Content = null,
    bool? IgnoreSslError = null,
    ImmutableDictionary<string, string>? Headers = null,
    ImmutableHashSet<string>? IgnoredRequestHeaders = null,
    ImmutableHashSet<string>? Tags = null,
    RuleRetry? Retry = null,
    ForwardingRuleMcp? Mcp = null,
    JsonElement? BodySchema = null,
    RuleLogging? Logging = null)
{
    public ForwardingRule ToForwardingRule()
    {
        return new(this);
    }

    public ForwardingRuleDto(ForwardingRule rule) :
        this(
            Method: rule.Method,
            Event: rule.Event,
            TargetUrl: rule.TargetUrl,
            HasContent: rule.HasContent,
            Content: rule.Content,
            IgnoreSslError: rule.IgnoreSslError,
            Headers: rule.Headers,
            IgnoredRequestHeaders: rule.IgnoredRequestHeaders,
            Tags: rule.Tags,
            Retry: rule.Retry,
            Mcp: rule.Mcp,
            BodySchema: rule.BodySchema,
            Logging: rule.Logging
        )
    { }

    public ForwardingRuleDto() : this(string.Empty, string.Empty, string.Empty) { }

    public override string ToString() =>
        $"{nameof(Method)} = {Method}, {nameof(Event)} = {Event}, {nameof(TargetUrl)} = {UrlRedactor.ToOrigin(TargetUrl)}";
}

public sealed record ForwardingRuleMcp(string ToolName, string Description);

public static class ForwardingRuleExtensions
{
    public static ForwardingRule[] ToForwardingRules(this ForwardingRuleDto[] forwardingRuleDtoList)
    {
        return forwardingRuleDtoList.Select(dto => dto.ToForwardingRule()).ToArray();
    }

    public static ForwardingRuleDto ToDto(this ForwardingRule rule)
    {
        return new ForwardingRuleDto(rule);
    }

    public static string PrintMinimal(this IEnumerable<ForwardingRule> rules)
    {
        return "[" + string.Join(", ", rules.Select(r => "{" + r.ToMinimal().ToString() + "}")) + "]";
    }

    public static ImmutableDictionary<string, string> MergeHeaders(this ForwardingRule forwardingRule, IDictionary<string, string> requestHeaders, ILogger? logger = null)
    {
        if (requestHeaders.Count == 0 || forwardingRule.IgnoredRequestHeaders.Contains(ForwardingRule.IgnoreAllRequestHeaders)) return forwardingRule.Headers;

        bool IsSafeRegexMatchAny(string input, IEnumerable<string> patterns)
        {
            return patterns.Any(pattern => SafeRegex.IsMatch(input, pattern, logger: logger));
        }

        var mergedHeaders = forwardingRule.Headers.ToDictionary();
        foreach (var requestHeader in requestHeaders)
        {
            if (requestHeader.Key == "Content-Type" && !forwardingRule.HasContent)
            {
                continue;
            }
            if (forwardingRule.IgnoredRequestHeaders.Contains(requestHeader.Key) || IsSafeRegexMatchAny(requestHeader.Key, forwardingRule.IgnoredRequestHeaders))
            {
                continue;
            }
            mergedHeaders[requestHeader.Key] = requestHeader.Value;
        }
        return mergedHeaders.ToImmutableDictionary();
    }
}
