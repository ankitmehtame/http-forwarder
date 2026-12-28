using http_forwarder_app.Models;
using Shouldly;

namespace http_forwarder_unit_tests;

public class UrlRedactorTests
{
    [Theory]
    [InlineData("https://api.telegram.org/botsecret/sendMessage", "https://api.telegram.org")]
    [InlineData("https://user:secret@example.com:8443/secret?key=secret#secret", "https://example.com:8443")]
    [InlineData("http://192.168.1.20", "http://192.168.1.20")]
    [InlineData("http://[::1]:5000/secret", "http://[::1]:5000")]
    [InlineData("/api/webhook/secret", UrlRedactor.Redacted)]
    [InlineData("http://bad host/secret", UrlRedactor.Redacted)]
    [InlineData("", UrlRedactor.Redacted)]
    [InlineData(null, UrlRedactor.Redacted)]
    public void ToOrigin_KeepsOnlySchemeHostAndPort(string? url, string expected)
    {
        UrlRedactor.ToOrigin(url).ShouldBe(expected);
    }

    [Fact]
    public void RuleDtoToString_RedactsTargetUrl()
    {
        new ForwardingRuleDto("GET", "test", "https://user:secret@example.com/secret?key=secret").ToString()
            .ShouldBe("Method = GET, Event = test, TargetUrl = https://example.com");
    }
}
