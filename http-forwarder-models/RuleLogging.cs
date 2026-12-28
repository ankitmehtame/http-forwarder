namespace http_forwarder_app.Models;

public sealed record class RuleLogging
{
    /// <summary>Whether to log the caller's request body. Has no effect when the rule has fixed content, which is never logged.</summary>
    public bool Body { get; init; }

    public static readonly RuleLogging Default = new();
}
