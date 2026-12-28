using System.Net;
using System.Net.Sockets;
using http_forwarder_app;
using http_forwarder_app.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace http_forwarder_acceptance_tests;

public class LogRedactionAcceptanceTests
{
    private const string EventName = "secret-url";
    private const string TargetUrl = "https://user:userinfo-secret@backend.test/path-secret/send?key=query-secret";

    public static TheoryData<string, bool, string?> Cases()
    {
        var data = new TheoryData<string, bool, string?>();
        foreach (var method in new[] { "GET", "POST", "PUT", "DELETE" })
            foreach (var ignoreSslError in new[] { false, true })
                foreach (var httpLogLevel in new[] { null, "Trace" })
                    data.Add(method, ignoreSslError, httpLogLevel);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ForwardingLogsOutcomeWithoutTargetUrlSecrets(string method, bool ignoreSslError, string? httpLogLevel)
    {
        var backend = new StubBackend(() => new HttpResponseMessage(HttpStatusCode.OK));
        var logs = new LogCapturingProvider();
        using var baseFactory = CreateBaseFactory(httpLogLevel);
        using var factory = Configure(baseFactory, backend, logs);

        using var response = await Send(factory, method, ignoreSslError);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        backend.RequestUrls.ShouldHaveSingleItem().ShouldContain("/path-secret/send?key=query-secret");
        // Without this check a filter that hides HttpClient logs would let the test pass.
        factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger($"System.Net.Http.HttpClient.{(ignoreSslError ? Constants.HTTP_CLIENT_IGNORE_SSL_ERROR : EventName)}.LogicalHandler")
            .IsEnabled(httpLogLevel is null ? LogLevel.Information : LogLevel.Trace).ShouldBeTrue();
        logs.Entries.ShouldContain(entry => entry.Contains($"Forwarded event {EventName}: {method} https://backend.test returned 200"));
        ShouldNotContainSecrets(logs);
    }

    [Fact]
    public async Task FailedStatusIsLoggedAsWarning()
    {
        var logs = new LogCapturingProvider();
        using var baseFactory = CreateBaseFactory(null);
        using var factory = Configure(baseFactory, new StubBackend(() => new HttpResponseMessage(HttpStatusCode.BadGateway)), logs);

        using var response = await Send(factory, "POST", false);

        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        logs.Entries.ShouldContain(entry => entry.Contains($"Warning: Forwarded event {EventName}: POST https://backend.test returned 502"));
        ShouldNotContainSecrets(logs);
    }

    [Fact]
    public async Task ExceptionIsLoggedAndRethrown()
    {
        var logs = new LogCapturingProvider();
        using var baseFactory = CreateBaseFactory(null);
        using var factory = Configure(baseFactory, new StubBackend(() => throw new HttpRequestException("Connection refused")), logs);

        await Should.ThrowAsync<HttpRequestException>(() => Send(factory, "POST", false));

        logs.Entries.ShouldContain(entry => entry.Contains($"Warning: Forwarding event {EventName} failed: POST https://backend.test after") && entry.Contains("HttpRequestException"));
        ShouldNotContainSecrets(logs);
    }

    [Theory]
    [InlineData("{0}\r\n\r\n", false)]
    [InlineData("HTTP/1.1 200 OK\r\n{0}\r\n\r\n", false)]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n{0}\r\n\r\n", false)]
    [InlineData("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n{0}\r\n", false)]
    [InlineData("HTTP/1.1 503 Unavailable\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n{0}\r\n\r\n", true)]
    public async Task MalformedResponseThatEchoesTheRequestDoesNotExposeTheUrl(string responseFormat, bool allowRetry)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serve = EchoRequestLine(listener, responseFormat);
        var logs = new LogCapturingProvider();
        using var baseFactory = CreateBaseFactory(null);
        using var factory = Configure(baseFactory, new SocketsHttpHandler(), logs);
        var targetUrl = $"http://{listener.LocalEndpoint}/path-secret/send?key=query-secret";

        var exception = await Should.ThrowAsync<Exception>(() => Send(factory, allowRetry ? "POST" : "GET", false, targetUrl, allowRetry));

        (await serve).ShouldContain("/path-secret/send?key=query-secret");
        // The web server logs the unhandled exception in full, so the exception must be safe too.
        var text = exception.ToString();
        text.ShouldContain($"Request to http://{listener.LocalEndpoint} failed");
        text.ShouldContain("InvalidResponse");
        text.ShouldNotContain("-secret");
        text.ShouldNotContain("2D-73-65-63-72-65-74"); // .NET prints invalid chunk headers as hex
        ShouldNotContainSecrets(logs);
    }

    [Theory]
    [InlineData("{0}\r\n\r\n", "Request to {0} failed: HttpRequestException (InvalidResponse)")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: {0}\r\n\r\n", "Cannot forward response header Content-Length from {0}: InvalidOperationException")]
    [InlineData("HTTP/1.1 200 OK\r\nX-File: caf\u00e9 {0}\r\nContent-Length: 0\r\n\r\n", "Cannot forward response header X-File from {0}: InvalidOperationException")]
    public async Task WebServerErrorLogDoesNotExposeTheUrl(string responseFormat, string expectedError)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serve = EchoRequestLine(listener, responseFormat);
        var logs = new LogCapturingProvider();
        using var baseFactory = CreateBaseFactory(null);
        using var factory = Configure(baseFactory, new SocketsHttpHandler(), logs);
        factory.UseKestrel(0);

        using var response = await Send(factory, "GET", false, $"http://{listener.LocalEndpoint}/path-secret/send?key=query-secret");

        (await serve).ShouldContain("/path-secret/send?key=query-secret");
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        logs.Entries.ShouldContain(entry => entry.StartsWith("Microsoft.AspNetCore.Server.Kestrel") && entry.Contains(string.Format(expectedError, $"http://{listener.LocalEndpoint}")));
        ShouldNotContainSecrets(logs);
    }

    [Fact]
    public async Task ErrorAtTheTimeoutDoesNotExposeTheUrl()
    {
        var logs = new LogCapturingProvider();
        using var baseFactory = CreateBaseFactory(null);
        using var factory = Configure(baseFactory, new FailAtTimeoutBackend(), logs, TimeSpan.FromMilliseconds(200));
        factory.UseKestrel(0);

        using var response = await Send(factory, "GET", false);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        logs.Entries.ShouldContain(entry => entry.Contains($"Forwarding event {EventName} failed") && entry.Contains("HttpRequestException (InvalidResponse)"));
        logs.Entries.ShouldContain(entry => entry.StartsWith("Microsoft.AspNetCore.Server.Kestrel") && entry.Contains("TaskCanceledException"));
        ShouldNotContainSecrets(logs);
    }

    private static async Task<string> EchoRequestLine(TcpListener listener, string responseFormat)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var buffer = new byte[8192];
        var count = await stream.ReadAsync(buffer);
        var requestLine = System.Text.Encoding.ASCII.GetString(buffer, 0, count).Split("\r\n")[0];
        await stream.WriteAsync(System.Text.Encoding.Latin1.GetBytes(string.Format(responseFormat, requestLine)));
        return requestLine;
    }

    private static CustomWebApplicationFactory<Program> CreateBaseFactory(string? httpLogLevel)
    {
        var factory = new CustomWebApplicationFactory<Program>();
        return httpLogLevel is null
            ? factory
            : factory.WithSettings(new Dictionary<string, string?> { ["Logging:LogLevel:System.Net.Http"] = httpLogLevel });
    }

    private static WebApplicationFactory<Program> Configure(CustomWebApplicationFactory<Program> factory, HttpMessageHandler backend, LogCapturingProvider logs, TimeSpan? timeout = null) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            // Named clients keep their own primary handler, so replace it on both clients that the rule can use.
            services.AddHttpClient(EventName).ConfigurePrimaryHttpMessageHandler(() => backend)
                .ConfigureHttpClient(client => client.Timeout = timeout ?? client.Timeout);
            services.AddHttpClient(Constants.HTTP_CLIENT_IGNORE_SSL_ERROR).ConfigurePrimaryHttpMessageHandler(() => backend);
        }));

    private static async Task<HttpResponseMessage> Send(WebApplicationFactory<Program> factory, string method, bool ignoreSslError, string targetUrl = TargetUrl, bool allowRetry = false)
    {
        using var client = factory.CreateClient();
        factory.Services.GetRequiredService<AppState>().Rules = [new ForwardingRule(method, EventName, targetUrl) { IgnoreSslError = ignoreSslError, Retry = RuleRetry.Create(allowRetry) }];
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/forward/{EventName}");
        if (method is "POST" or "PUT") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    // Case-sensitive, because the logged list of masked headers has names that end in "-Secret".
    private static void ShouldNotContainSecrets(LogCapturingProvider logs) =>
        logs.Entries.Where(entry => entry.Contains("-secret", StringComparison.Ordinal)).ShouldBeEmpty();

    private sealed class StubBackend(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> RequestUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUrls.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond());
        }
    }

    /// <summary>Fails with a raw error once the client has timed out. HttpClient then wraps the error in a cancellation exception.</summary>
    private sealed class FailAtTimeoutBackend : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ContinueWith(_ => { }, TaskScheduler.Default);
            throw new HttpRequestException(HttpRequestError.InvalidResponse, $"Received an invalid status line: 'GET {request.RequestUri!.PathAndQuery} HTTP/1.1'.");
        }
    }
}
