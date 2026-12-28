namespace http_forwarder_app.Models;

public sealed record class RuleLogging
{
    /// <summary>Whether to log the caller's request body. A rule's fixed content is never logged.</summary>
    public bool Body { get; init; }

    public static readonly RuleLogging Default = new();
}
