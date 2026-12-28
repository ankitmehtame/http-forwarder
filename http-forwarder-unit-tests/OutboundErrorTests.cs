using System.Net.Sockets;
using System.Security.Authentication;
using http_forwarder_app.Core;
using Shouldly;

namespace http_forwarder_unit_tests;

public class OutboundErrorTests
{
    [Fact]
    public void Describe_KeepsTheRootCause()
    {
        var tls = new HttpRequestException(HttpRequestError.SecureConnectionError, "see inner exception", new AuthenticationException("UntrustedRoot"));
        var refused = new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused));

        OutboundError.Describe(tls).ShouldBe("HttpRequestException (SecureConnectionError) -> AuthenticationException (UntrustedRoot)");
        OutboundError.Describe(refused).ShouldBe("HttpRequestException (ConnectionError) -> SocketException (ConnectionRefused)");
    }

    [Fact]
    public void Sanitize_DropsTheOriginalMessageAndException()
    {
        var original = new HttpRequestException(HttpRequestError.InvalidResponse, "GET /secret", new IOException("/secret"));

        var sanitized = OutboundError.Sanitize(original, "https://example.com");

        sanitized.ShouldBeOfType<HttpRequestException>().HttpRequestError.ShouldBe(HttpRequestError.InvalidResponse);
        sanitized.InnerException.ShouldBeNull();
        sanitized.ToString().ShouldNotContain("secret");
    }

    [Fact]
    public void Sanitize_KeepsCancellationWithoutTheInnerError()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var original = new OperationCanceledException("canceled", new HttpRequestException(HttpRequestError.InvalidResponse, "GET /secret"), source.Token);

        var sanitized = OutboundError.Sanitize(original, "https://example.com").ShouldBeOfType<TaskCanceledException>();

        sanitized.CancellationToken.ShouldBe(source.Token);
        sanitized.InnerException.ShouldBeNull();
        sanitized.Message.ShouldBe("Request to https://example.com was canceled: OperationCanceledException -> HttpRequestException (InvalidResponse)");
    }
}
