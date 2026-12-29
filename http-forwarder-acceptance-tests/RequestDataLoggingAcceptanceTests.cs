using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Google.Cloud.PubSub.V1;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using http_forwarder_app;
using http_forwarder_app.Cloud;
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
    private const string FixedContent = "fixed-content-value";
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
        _backend.Tokens.ShouldBeEmpty();
        // The incoming and the outgoing request each log their headers.
        _logs.Entries.Count(entry => entry.Contains("{Authorization=***")).ShouldBe(2);
        _logs.Entries.ShouldNotContain(entry => entry.Contains("{X-Serverless-Authorization="));
        if (method is "POST" or "PUT") ShouldHaveLoggedBodySize(times: 1);
        ShouldNotContainSecrets();
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task RuleServerlessTokenReachesTheBackendInsteadOfTheCallerToken(string method)
    {
        const string ruleToken = "rule-token";
        using var baseFactory = CreateBaseFactory();
        using var factory = Configure(baseFactory, new ForwardingRule(method, EventName, "https://backend.test/")
        { Headers = ImmutableDictionary<string, string>.Empty.Add("X-Serverless-Authorization", ruleToken) });

        using var response = await Send(factory, method);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _backend.Tokens.ShouldBe([ruleToken]);
        _logs.Entries.ShouldNotContain(entry => entry.Contains(ruleToken));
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
        factory.Services.GetRequiredService<IFailedRequestStorage>().GetAllRequests().ShouldHaveSingleItem()
            .RequestHeaders.Keys.ShouldNotContain("X-Serverless-Authorization", StringComparer.OrdinalIgnoreCase);
        await RunRetry(factory);

        _backend.Bodies.ShouldBe([Body, Body]);
        _backend.Tokens.ShouldBeEmpty();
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
    [InlineData("POST", null)]
    [InlineData("PUT", null)]
    [InlineData("POST", FixedContent)]
    [InlineData("PUT", FixedContent)]
    public async Task RuleCanOptInToLoggingTheCallerBodyOnly(string method, string? content)
    {
        using var baseFactory = CreateBaseFactory();
        using var factory = Configure(baseFactory, new ForwardingRule(method, EventName, "https://backend.test/")
        { Content = content, Logging = new RuleLogging { Body = true } });

        using var response = await Send(factory, method);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _backend.Bodies.ShouldBe([content ?? Body]);
        _logs.Entries.Where(entry => entry.Contains(Body)).ShouldHaveSingleItem().ShouldContain($"Debug: {method} body for event {EventName}: ");
        _logs.Entries.ShouldNotContain(entry => entry.Contains(FixedContent) || entry.Contains(TokenSecret));
    }

    [Theory]
    [InlineData("new-content-value", "new-content-value")]
    [InlineData(null, FixedContent)]
    public async Task McpFixedContentIsNotLoggedWhenTheRuleChangesBeforeTheRetry(string? newContent, string expectedRetryBody)
    {
        _backend.StatusCode = HttpStatusCode.ServiceUnavailable;
        using var baseFactory = CreateBaseFactory();
        using var factory = Configure(baseFactory, FixedContentRule());
        var state = factory.Services.GetRequiredService<AppState>();
        ForwardingMcpTools.ValidateRules(state);

        await CallMcpTool(factory, "fixed_content", []);
        state.Rules = [state.Rules.Single() with { Content = newContent }];
        ForwardingMcpTools.ValidateRules(state);
        await RunRetry(factory);

        _backend.Bodies.ShouldBe([FixedContent, expectedRetryBody]);
        _logs.Entries.ShouldNotContain(entry => entry.Contains("-content-value"));
    }

    [Fact]
    public async Task CallerBodySurvivesARuleChangeBeforeTheRetry()
    {
        _backend.StatusCode = HttpStatusCode.ServiceUnavailable;
        using var baseFactory = CreateBaseFactory();
        using var factory = Configure(baseFactory, FixedContentRule());
        var state = factory.Services.GetRequiredService<AppState>();

        using var response = await Send(factory, "POST");
        state.Rules = [state.Rules.Single() with { Content = null, HasContent = true, Mcp = null }];
        ForwardingMcpTools.ValidateRules(state);
        await RunRetry(factory);

        _backend.Bodies.ShouldBe([FixedContent, Body]);
        _logs.Entries.Count(entry => entry.Contains($"POST body for event {EventName}: {Body}")).ShouldBe(2);
        _logs.Entries.ShouldNotContain(entry => entry.Contains(FixedContent));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListenerLogsAPublishedBodyOnlyWhenTheCallerSuppliedIt(bool useMcp)
    {
        using var baseFactory = CreateBaseFactory();
        using var factory = Configure(baseFactory);
        var state = factory.Services.GetRequiredService<AppState>();
        var rule = FixedContentRule() with { Tags = ["cloud"] };
        state.Rules = [];
        state.RemoteRules = [rule];
        ForwardingMcpTools.ValidateRules(state);

        if (useMcp) await CallMcpTool(factory, "fixed_content", []);
        else (await Send(factory, "POST")).Dispose();
        var publisher = (StubPublisherClientFactory)factory.Services.GetRequiredService<IPublisherClientFactory>();
        var message = publisher.PublishedMessages.ShouldHaveSingleItem();
        message.Data.ToStringUtf8().ShouldNotContain("X-Serverless-Authorization");
        message.PublishTime = Timestamp.FromDateTimeOffset(DateTimeOffset.UnixEpoch);
        // The rule loses its content on every instance while the message is in flight.
        state.RemoteRules = [];
        state.Rules = [rule with { Content = null }];
        ForwardingMcpTools.ValidateRules(state);
        var handler = factory.Services.GetRequiredService<CloudMessageHandlerFactory>().CreateHandler(canForwardToTopic: false, cancellationToken: CancellationToken.None);
        (await handler.OnMessage(message, CancellationToken.None)).ShouldBe(SubscriberClient.Reply.Ack);

        _backend.Bodies.ShouldBe([useMcp ? FixedContent : Body]);
        _logs.Entries.Count(entry => entry.Contains($"POST body for event {EventName}: {Body}")).ShouldBe(useMcp ? 0 : 1);
        _logs.Entries.ShouldNotContain(entry => entry.Contains(FixedContent) || entry.Contains(TokenSecret));
    }

    private static ForwardingRule FixedContentRule() => new("POST", EventName, "https://backend.test/")
    {
        HasContent = false,
        Content = FixedContent,
        Mcp = new("fixed_content", "Send fixed content"),
        Retry = RuleRetry.AllowedDefault,
        Logging = new RuleLogging { Body = true }
    };

    private static async Task RunRetry(WebApplicationFactory<Program> factory)
    {
        var clock = (FakeClock)factory.Services.GetRequiredService<ISystemClock>();
        clock.AddTime(TimeSpan.FromSeconds(31));
        await factory.Services.GetRequiredService<ManualRetryBackgroundService>().ProcessPendingRequestsAsync(clock.UtcNow, CancellationToken.None);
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
