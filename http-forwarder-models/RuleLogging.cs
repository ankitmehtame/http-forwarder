namespace http_forwarder_app.Models;

public sealed record class RuleLogging
{
    /// <summary>Whether to log the caller's request body. The rule's own fixed content is not logged.</summary>
    public bool Body { get; init; }

    public static readonly RuleLogging Default = new();
}
