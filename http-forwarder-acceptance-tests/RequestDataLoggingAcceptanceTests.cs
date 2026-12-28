using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Google.Cloud.PubSub.V1;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using http_forwarder_app;
using http_forwarder_app.Models;
using http_forwarder_app.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using Shouldly;

namespace http_forwarder_acceptance_tests;

public sealed class RequestDataLoggingAcceptanceTests : IDisposable
{
    private const string EventName = "sensitive-event";
    private const string BodySecret = "body-secret-\u00e9";
    private const string TokenSecret = "token-secret";
    private const string Body = $$"""{"message":"{{BodySecret}}"}""";
    private const int BodyBytes = 28; // UTF-8 bytes. The body has 27 characters.

    private readonly string _storageDir = Directory.CreateTempSubdirectory("http-forwarder-tests-").FullName;
    private readonly LogCapturingProvider _logs = new();
    private readonly StubBackend _backend = new();

    public void Dispose() => Directory.Delete(_storageDir, recursive: true);

    [Theory]
    [InlineData("GET", null)]
    [InlineData("POST", null)]
    [InlineData("PUT", null)]
    [InlineData("DELETE", null)]
    [InlineData("POST", "X-Custom")]
    [InlineData("GET", "X-Custom")]
    public async Task HttpRequestIsLoggedWithoutBodyOrTokens(string method, string? maskedHeaders)
    {
        using var baseFactory = CreateBaseFactory(maskedHeaders);
        using var factory = Configure(baseFactory, new ForwardingRule(method, EventName, "https://backend.test/"));

        using var response = await Send(factory, method);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _backend.Tokens.ShouldBe([TokenSecret]);
        // The incoming and the outgoing request each log their headers.
        _logs.Entries.Count(entry => entry.Contains("{X-Serverless-Authorization=***") && entry.Contains("{Authorization=***")).ShouldBe(2);
        if (method is "POST" or "PUT") ShouldHaveLoggedBodySize(times: 1);
        ShouldNotContainSecrets();
    }

    [Fact]
    public async Task RetryIsLoggedWithoutBodyOrTokens()
    {
        _backend.StatusCode = HttpStatusCode.ServiceUnavailable;
        using var baseFactory = CreateBaseFactory();
        using var factory = Configure(baseFactory, new ForwardingRule("POST", EventName, "https://backend.test/") { Retry = RuleRetry.AllowedDefault });

        using var response = await Send(factory, "POST");
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var clock = (FakeClock)factory.Services.GetRequiredService<ISystemClock>();
        clock.AddTime(TimeSpan.FromSeconds(31));
        await factory.Services.GetRequiredService<ManualRetryBackgroundService>().ProcessPendingRequestsAsync(clock.UtcNow, CancellationToken.None);

        _backend.Bodies.ShouldBe([Body, Body]);
        ShouldHaveLoggedBodySize(times: 2);
        ShouldNotContainSecrets();
    }

    [Fact]
    public async Task PubSubMessageIsLoggedWithoutBodyOrTokens()
    {
        using var baseFactory = CreateBaseFactory();
        using var factory = Configure(baseFactory, new ForwardingRule("POST", EventName, "https://backend.test/"));
        var handler = factory.Services.GetRequiredService<CloudMessageHandlerFactory>().CreateHandler(canForwardToTopic: false, cancellationToken: CancellationToken.None);
        var data = JsonSerializer.Serialize(new
        {
            method = "POST",
            @event = EventName,
            content = Body,
            requestHeaders = new Dictionary<string, string> { ["X-Serverless-Authorization"] = TokenSecret }
        });
        var message = new PubsubMessage { MessageId = "1", Data = ByteString.CopyFromUtf8(data), PublishTime = Timestamp.FromDateTimeOffset(DateTimeOffset.UnixEpoch) };
        message.Attributes.Add(FunctionAttributes.EventAttribute, EventName);
        message.Attributes.Add(FunctionAttributes.MethodAttribute, "POST");

        (await handler.OnMessage(message, CancellationToken.None)).ShouldBe(SubscriberClient.Reply.Ack);

        _backend.Bodies.ShouldBe([Body]);
        ShouldHaveLoggedBodySize(times: 1);
        ShouldNotContainSecrets();
    }

    [Fact]
    public async Task McpCallIsLoggedWithoutBody()
    {
        using var baseFactory = CreateBaseFactory();
        using var factory = Configure(baseFactory);

        var result = await CallMcpTool(factory, "ping_request", new() { ["message"] = BodySecret });

        result.IsError.ShouldBe(false);
        result.StructuredContent!.Value.GetProperty("body").GetString()!.ShouldContain("body-secret");
        _logs.Entries.ShouldContain(entry => entry.Contains("POST called with event ping-request, body bytes "));
        ShouldNotContainSecrets();
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    public async Task RuleCanOptInToLoggingTheCallerBody(string method)
    {
        using var baseFactory = CreateBaseFactory();
        using var factory = Configure(baseFactory, new ForwardingRule(method, EventName, "https://backend.test/")
        { Logging = new RuleLogging { Body = true } });

        using var response = await Send(factory, method);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _backend.Bodies.ShouldBe([Body]);
        _logs.Entries.Where(entry => entry.Contains(Body)).ShouldHaveSingleItem().ShouldContain($"Debug: {method} body for event {EventName}: ");
        _logs.Entries.ShouldNotContain(entry => entry.Contains(TokenSecret));
    }

    [Theory]
    [InlineData("new-content-value")]
    [InlineData(null)]
    public async Task McpFixedContentIsNotLoggedWhenTheRuleOptsIn(string? newContent)
    {
        const string fixedContent = "fixed-content-value";
        _backend.StatusCode = HttpStatusCode.ServiceUnavailable;
        using var baseFactory = CreateBaseFactory();
        using var factory = Configure(baseFactory, new ForwardingRule("POST", EventName, "https://backend.test/")
        {
            HasContent = false,
            Content = fixedContent,
            Mcp = new("fixed_content", "Send fixed content"),
            Retry = RuleRetry.AllowedDefault,
            Logging = new RuleLogging { Body = true }
        });

        ForwardingMcpTools.ValidateRules(factory.Services.GetRequiredService<AppState>());

        await CallMcpTool(factory, "fixed_content", []);
        // The rule changes while the retry is pending.
        var state = factory.Services.GetRequiredService<AppState>();
        state.Rules = [state.Rules.Single() with { Content = newContent }];
        var clock = (FakeClock)factory.Services.GetRequiredService<ISystemClock>();
        clock.AddTime(TimeSpan.FromSeconds(31));
        await factory.Services.GetRequiredService<ManualRetryBackgroundService>().ProcessPendingRequestsAsync(clock.UtcNow, CancellationToken.None);

        _backend.Bodies.ShouldBe([fixedContent, newContent ?? string.Empty]);
        _logs.Entries.ShouldNotContain(entry => entry.Contains("-content-value"));
    }

    private static async Task<ModelContextProtocol.Protocol.CallToolResult> CallMcpTool(WebApplicationFactory<Program> factory, string toolName, Dictionary<string, object?> arguments)
    {
        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-mcp-key");
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp }, http);
        await using var client = await McpClient.CreateAsync(transport, new McpClientOptions { ProtocolVersion = "2025-11-25" });
        return await client.CallToolAsync(toolName, arguments);
    }

    private CustomWebApplicationFactory<Program> CreateBaseFactory(string? maskedHeaders = null)
    {
        var settings = new Dictionary<string, string?> { [Constants.STORAGE_DIR_PATH] = _storageDir };
        if (maskedHeaders is not null) settings[Constants.MASKED_HEADERS] = maskedHeaders;
        return new CustomWebApplicationFactory<Program>().WithSettings(settings);
    }

    private WebApplicationFactory<Program> Configure(CustomWebApplicationFactory<Program> baseFactory, ForwardingRule? rule = null)
    {
        var factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(_logs);
            services.AddHttpClient(EventName).ConfigurePrimaryHttpMessageHandler(() => _backend);
        }));
        if (rule is not null) factory.Services.GetRequiredService<AppState>().Rules = [rule];
        return factory;
    }

    private static async Task<HttpResponseMessage> Send(WebApplicationFactory<Program> factory, string method)
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/forward/{EventName}");
        request.Headers.Add("X-Serverless-Authorization", TokenSecret);
        request.Headers.TryAddWithoutValidation("Authorization", TokenSecret);
        if (method is "POST" or "PUT") request.Content = new StringContent(Body, System.Text.Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private void ShouldHaveLoggedBodySize(int times) =>
        _logs.Entries.Count(entry => entry.Contains($"called with event {EventName}, body bytes {BodyBytes} and headers")).ShouldBe(times);

    private void ShouldNotContainSecrets() =>
        _logs.Entries.Where(entry => entry.Contains("body-secret") || entry.Contains(TokenSecret)).ShouldBeEmpty();

    private sealed class StubBackend : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public List<string> Bodies { get; } = [];
        public List<string> Tokens { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            if (request.Headers.TryGetValues("X-Serverless-Authorization", out var values)) Tokens.AddRange(values);
            return new HttpResponseMessage(StatusCode);
        }
    }
}
