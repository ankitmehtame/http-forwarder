using System.Net;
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
        factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger($"System.Net.Http.HttpClient.{EventName}.LogicalHandler")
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

        logs.Entries.ShouldContain(entry => entry.Contains($"Warning: Forwarding event {EventName} failed: POST https://backend.test threw HttpRequestException"));
        ShouldNotContainSecrets(logs);
    }

    private static CustomWebApplicationFactory<Program> CreateBaseFactory(string? httpLogLevel)
    {
        var factory = new CustomWebApplicationFactory<Program>();
        return httpLogLevel is null
            ? factory
            : factory.WithSettings(new Dictionary<string, string?> { ["Logging:LogLevel:System.Net.Http"] = httpLogLevel });
    }

    private static WebApplicationFactory<Program> Configure(CustomWebApplicationFactory<Program> factory, StubBackend backend, LogCapturingProvider logs) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            // Named clients keep their own primary handler, so replace it on both clients that the rule can use.
            services.AddHttpClient(EventName).ConfigurePrimaryHttpMessageHandler(() => backend);
            services.AddHttpClient(Constants.HTTP_CLIENT_IGNORE_SSL_ERROR).ConfigurePrimaryHttpMessageHandler(() => backend);
        }));

    private static async Task<HttpResponseMessage> Send(WebApplicationFactory<Program> factory, string method, bool ignoreSslError)
    {
        using var client = factory.CreateClient();
        factory.Services.GetRequiredService<AppState>().Rules = [new ForwardingRule(method, EventName, TargetUrl) { IgnoreSslError = ignoreSslError }];
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/forward/{EventName}");
        if (method is "POST" or "PUT") request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static void ShouldNotContainSecrets(LogCapturingProvider logs) =>
        logs.Entries.Where(entry => entry.Contains("-secret", StringComparison.OrdinalIgnoreCase)).ShouldBeEmpty();

    private sealed class StubBackend(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> RequestUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUrls.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond());
        }
    }
}
