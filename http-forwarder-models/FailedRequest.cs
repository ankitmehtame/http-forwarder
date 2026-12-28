using System.Collections.Immutable;
using System.ComponentModel;

namespace http_forwarder_app.Models;

public record class FailedRequest(
    Guid Id,
    ForwardingRuleMinimal Rule,
    string RequestHostUrl,
    [property: DefaultValue("")]
    string RequestBody,
    ImmutableSortedDictionary<string, string> RequestHeaders,
    DateTimeOffset FirstAttempt,
    DateTimeOffset LastAttempt,
    int AttemptCount,
    DateTimeOffset NextAttempt,
    string? LastError,
    // False for a rule's fixed content, and for requests stored before this field existed. See ForwardingRequest.IsCallerBody.
    bool IsCallerBody = false
)
{
    // Leaves out the body, headers and error, because they can hold secrets.
    public override string ToString() =>
        $"{nameof(Id)} = {Id}, {nameof(Rule)} = {{ {Rule} }}, {nameof(AttemptCount)} = {AttemptCount}, {nameof(NextAttempt)} = {NextAttempt:o}";
}
