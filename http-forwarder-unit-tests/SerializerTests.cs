using System.Collections.Immutable;
using http_forwarder_app.Models;
using http_forwarder_app.Utils;
using Shouldly;

namespace http_forwarder_unit_tests;

public class SerializerTests
{
    const string simplePostJson = """
    {
        "method": "POST",
        "event": "TEST",
        "targetUrl": "http://dummy.restapiexample.com/api/v1/create"
    }
    """;

    const string contentPostJson = """
    {
        "method": "POST",
        "event": "dummy-event",
        "hasContent": false,
        "targetUrl": "https://example.com/api/dummy",
        "content": "{ \"name\":\"dummy-name\", \"type\": \"A\", \"content\": \"1.2.3.4\"}",
        "headers": {
            "Content-Type": "application/json",
            "Accept": "*/*",
            "Accept-Encoding": "gzip, deflate, br"
        },
        "retry": {
            "allow": true,
            "expiry": "12:00:00"
        }
    }
    """;

    const string defaultRetryJson = """
    {
        "method": "POST",
        "event": "dummy-event",
        "hasContent": false,
        "targetUrl": "https://example.com/api/dummy",
        "content": "{ \"name\":\"dummy-name\", \"type\": \"A\", \"content\": \"1.2.3.4\"}",
        "headers": {
            "Content-Type": "application/json",
            "Accept": "*/*",
            "Accept-Encoding": "gzip, deflate, br"
        },
        "retry": {}
    }
    """;

    const string retryExpiryJson = """
    {
        "method": "POST",
        "event": "dummy-event",
        "hasContent": false,
        "targetUrl": "https://example.com/api/dummy",
        "content": "{ \"name\":\"dummy-name\", \"type\": \"A\", \"content\": \"1.2.3.4\"}",
        "headers": {
            "Content-Type": "application/json",
            "Accept": "*/*",
            "Accept-Encoding": "gzip, deflate, br"
        },
        "retry": {
            "expiry": "00:05:00"
        }
    }
    """;

    [Fact]
    public void SerializesSimpleCorrectly()
    {
        var simplePost = JsonUtils.Deserialize<ForwardingRuleDto>(simplePostJson)?.ToForwardingRule();
        simplePost.ShouldNotBeNull();
        simplePost.Method.ShouldBe("POST");
        simplePost.Event.ShouldBe("TEST");
        simplePost.TargetUrl.ShouldBe("http://dummy.restapiexample.com/api/v1/create");
        simplePost.HasContent.ShouldBeTrue();
        simplePost.Headers.ShouldBeEmpty();
        simplePost.Retry.Allow.ShouldBeFalse();
    }

    [Theory]
    [InlineData("ignoredRequestHeaders")]
    [InlineData("IGNOREDrequestHEADERS")]
    public void DeserializesIgnoredRequestHeaders(string key)
    {
        var json = $$"""
        {"method":"GET","event":"test","targetUrl":"http://example.com","{{key}}":["*","X-.*"]}
        """;

        var rule = JsonUtils.Deserialize<ForwardingRuleDto>(json)?.ToForwardingRule();

        rule.ShouldNotBeNull();
        rule.IgnoredRequestHeaders.SetEquals(["*", "X-.*"]).ShouldBeTrue();
    }

    [Theory]
    [InlineData("\"https://example.com/path-secret")]
    [InlineData("ntfy.sh/path-secret")]
    public void DeserializeFailureReportsPositionWithoutContent(string targetUrlJson)
    {
        var json = "[{\"event\":\"test\",\n\"targetUrl\":" + targetUrlJson + "}]";

        var generic = Should.Throw<Exception>(() => JsonUtils.Deserialize<ForwardingRuleDto[]>(json));
        var typed = Should.Throw<Exception>(() => JsonUtils.Deserialize(json, typeof(ForwardingRuleDto[])));

        foreach (var exception in new[] { generic, typed })
        {
            exception.Message.ShouldContain("line 2");
            exception.ToString().ShouldNotContain("path-secret");
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(""","logging":null""", false)]
    [InlineData(""","logging":{}""", false)]
    [InlineData(""","logging":{"body":false}""", false)]
    [InlineData(""","logging":{"body":true}""", true)]
    public void BodyLoggingIsOffUnlessTheRuleEnablesIt(string loggingJson, bool expected)
    {
        var json = "{\"method\":\"POST\",\"event\":\"test\",\"targetUrl\":\"http://example.com\"" + loggingJson + "}";

        var rule = JsonUtils.Deserialize<ForwardingRuleDto>(json)!.ToForwardingRule();

        rule.Logging.Body.ShouldBe(expected);
        rule.ToDto().ToForwardingRule().Logging.Body.ShouldBe(expected);
    }

    [Fact]
    public void SerializesWithContentCorrectly()
    {
        var contentPost = JsonUtils.Deserialize<ForwardingRuleDto>(contentPostJson)?.ToForwardingRule();
        contentPost.ShouldNotBeNull();
        contentPost.Method.ShouldBe("POST");
        contentPost.Event.ShouldBe("dummy-event");
        contentPost.TargetUrl.ShouldBe("https://example.com/api/dummy");
        contentPost.HasContent.ShouldBeFalse();
        contentPost.Headers.ShouldNotBeEmpty();
        contentPost.Headers.Count.ShouldBe(3);
        contentPost.Headers.ShouldContainKeyAndValue("Content-Type", "application/json");
        contentPost.Headers.ShouldContainKeyAndValue("Accept", "*/*");
        contentPost.Headers.ShouldContainKeyAndValue("Accept-Encoding", "gzip, deflate, br");
        contentPost.Retry.Allow.ShouldBeTrue();
        contentPost.Retry.Expiry.ShouldBe(new(hours: 12, minutes: 0, seconds: 0));
    }

    [Fact]
    public void SerializesWithDefaultRetryJsonCorrectly()
    {
        var contentPost = JsonUtils.Deserialize<ForwardingRuleDto>(defaultRetryJson)?.ToForwardingRule();
        contentPost.ShouldNotBeNull();
        contentPost.Retry.Allow.ShouldBeTrue();
        contentPost.Retry.Expiry.ShouldBe(new(hours: 23, minutes: 59, seconds: 59));
    }

    [Fact]
    public void SerializesWithJustRetryExpiryJsonCorrectly()
    {
        var contentPost = JsonUtils.Deserialize<ForwardingRuleDto>(retryExpiryJson)?.ToForwardingRule();
        contentPost.ShouldNotBeNull();
        contentPost.Retry.Allow.ShouldBeTrue();
        contentPost.Retry.Expiry.ShouldBe(new(hours: 0, minutes: 5, seconds: 0));
    }

    [Fact]
    public void DeserializesSerializedContentCorrectly()
    {
        var contentPost = JsonUtils.Deserialize<ForwardingRuleDto>(contentPostJson)?.ToForwardingRule();
        contentPost.ShouldNotBeNull();
        var contentPostSerialized = JsonUtils.Serialize(contentPost.ToDto(), false);
        var contentPostCloned = JsonUtils.Deserialize<ForwardingRuleDto>(contentPostSerialized)?.ToForwardingRule();
        contentPostCloned.ShouldBeEquivalentTo(contentPost);
        // Not same instance
        contentPostCloned.ShouldNotBeSameAs(contentPost);
    }

    [Fact]
    public void SerializesForwardingRequestWithHeadersCorrectly()
    {
        var reqJson = """
        {"method":"POST","event":"dummy-event","content":"hello-world","requestHeaders":{"Accept":"*/*","Accept-Encoding":"gzip, deflate, br","Content-Type":"application/json"}}
        """.Trim();
        ForwardingRequest forwardingRequest = new(
            Method: "POST",
            Event: "dummy-event",
            Content: "hello-world",
            RequestHeaders: ImmutableSortedDictionary<string, string>.Empty
                .Add("Content-Type", "application/json")
                .Add("Accept", "*/*")
                .Add("Accept-Encoding", "gzip, deflate, br")
        );
        var fwdRequest = JsonUtils.Serialize(forwardingRequest, false);
        fwdRequest.ShouldNotBeNull();
        fwdRequest.ShouldBeEquivalentTo(reqJson);
    }


    [Fact]
    public void DeserializesForwardingRequestWithHeadersCorrectly()
    {
        var reqJson = """
        {"method":"POST","event":"dummy-event","content":"hello-world","requestHeaders":{"Accept":"*/*","Accept-Encoding":"gzip, deflate, br","Content-Type":"application/json"}}
        """;
        var fwdRequest = JsonUtils.Deserialize<ForwardingRequest>(reqJson);
        fwdRequest.ShouldNotBeNull();

        fwdRequest.ShouldBeEquivalentTo(new ForwardingRequest(
            Method: "POST",
            Event: "dummy-event",
            Content: "hello-world",
            RequestHeaders: ImmutableSortedDictionary<string, string>.Empty
                .Add("Content-Type", "application/json")
                .Add("Accept", "*/*")
                .Add("Accept-Encoding", "gzip, deflate, br")
        ));
    }

    [Fact]
    public void IsCallerBodyIsSerializedAndDefaultsToFalse()
    {
        // Data from versions without the field must not count as a caller's body.
        JsonUtils.Deserialize<ForwardingRequest>("""{"method":"POST","event":"test","content":"x"}""")!.IsCallerBody.ShouldBeFalse();
        var stored = JsonUtils.Deserialize<FailedRequest>("""{"requestBody":"x"}""")!;
        stored.IsCallerBody.ShouldBeFalse();

        var request = new ForwardingRequest("POST", "test", "x") { IsCallerBody = true };
        JsonUtils.Deserialize<ForwardingRequest>(JsonUtils.Serialize(request, false))!.IsCallerBody.ShouldBeTrue();
        JsonUtils.Deserialize<FailedRequest>(JsonUtils.Serialize(stored with { IsCallerBody = true }, false))!.IsCallerBody.ShouldBeTrue();
    }

    [Fact]
    public void DeserializesForwardingRequestWithNoHeadersCorrectly()
    {
        var reqJson = """
        {"method": "POST", "event": "dummy-event", "content": "hello-world"}
        """;
        var fwdRequest = JsonUtils.Deserialize<ForwardingRequest>(reqJson);
        fwdRequest.ShouldNotBeNull();

        fwdRequest.ShouldBeEquivalentTo(new ForwardingRequest(
            Method: "POST",
            Event: "dummy-event",
            Content: "hello-world",
            RequestHeaders: ImmutableSortedDictionary<string, string>.Empty
        ));
    }
}
