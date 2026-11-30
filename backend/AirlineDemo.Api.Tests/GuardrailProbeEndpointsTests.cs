using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Evaluation;
using AirlineDemo.Api.Foundry;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AirlineDemo.Api.Tests;

public sealed class GuardrailProbeEndpointsTests : IAsyncLifetime
{
    private const string ConfigurationId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly string _statePath = Path.Combine(Path.GetTempPath(), $"guardrail-probe-{Guid.NewGuid():N}.json");
    private readonly ScriptedProjectClient _model = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public ValueTask InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Demo:Passcode"] = "test-passcode",
                ["CaseState:Path"] = _statePath,
                ["ModelGateway:Model"] = "gpt-4.1",
                ["Assurance:FilterPolicy"] = "demo-medium-high",
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IManagedProjectClient>();
                services.AddSingleton<IManagedProjectClient>(_model);
                services.RemoveAll<IManagedRequestTokenizer>();
                services.AddSingleton<IManagedRequestTokenizer, FixedTokenizer>();
            });
        });
        _client = _factory.CreateClient();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        if (File.Exists(_statePath)) File.Delete(_statePath);
    }

    [Fact]
    public async Task GuardrailProbe_EnforcesAuthCsrfPresenterRoleAndNoStore()
    {
        using var anonymous = await _client.PostAsJsonAsync(
            "/api/v1/workspace/guardrail-probe",
            new { scenario = "indirect-prompt-injection" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("no-store", anonymous.Headers.CacheControl?.ToString());

        var presenter = Session(AgentRoles.Presenter);
        using var badCsrfRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/workspace/guardrail-probe")
        {
            Content = JsonContent.Create(new { scenario = "indirect-prompt-injection" }),
        };
        badCsrfRequest.Headers.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={presenter.Id}");
        badCsrfRequest.Headers.Add(DemoAuthEndpoints.CsrfHeaderName, "wrong-token");
        using var badCsrf = await _client.SendAsync(badCsrfRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, badCsrf.StatusCode);
        Assert.Equal("no-store", badCsrf.Headers.CacheControl?.ToString());

        foreach (var role in new[] { AgentRoles.TechnicalReviewer, AgentRoles.FinanceReviewer, AgentRoles.LegalReviewer, AgentRoles.Executive })
        {
            using var forbidden = await PostRaw(Session(role), """{"scenario":"indirect-prompt-injection"}""");
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.Equal("no-store", forbidden.Headers.CacheControl?.ToString());
        }
        Assert.Equal(0, _model.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{not-json")]
    [InlineData("""{"scenario":"unknown-scenario"}""")]
    [InlineData("""{"scenario":"indirect-prompt-injection","extra":true}""")]
    [InlineData("""{"scenario":123}""")]
    public async Task GuardrailProbe_RejectsInvalidJsonAndUnknownScenario(string rawBody)
    {
        var presenter = Session(AgentRoles.Presenter);

        using var response = await PostRaw(presenter, rawBody);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using var body = JsonDocument.Parse(text);
        Assert.Equal("invalid_probe_scenario", body.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, _model.Calls);
    }

    [Fact]
    public async Task GuardrailProbe_ReturnsNotConfiguredWhenAgentIsUnconfigured()
    {
        _model.Unconfigured = true;
        var presenter = Session(AgentRoles.Presenter);

        using var response = await PostRaw(presenter, """{"scenario":"indirect-prompt-injection"}""");
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using var body = JsonDocument.Parse(text);
        Assert.Equal(1, body.RootElement.GetProperty("contractVersion").GetInt32());
        Assert.Equal("indirect-prompt-injection", body.RootElement.GetProperty("scenario").GetString());
        Assert.Equal("records-digitisation", body.RootElement.GetProperty("workload").GetString());
        Assert.Equal("demo-medium-high", body.RootElement.GetProperty("filterPolicy").GetString());
        Assert.Equal("not_configured", body.RootElement.GetProperty("outcome").GetString());
        Assert.False(body.RootElement.GetProperty("guardrailTriggered").GetBoolean());
        Assert.Equal("managed_agent_unconfigured", body.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(0, _model.Calls);
    }

    [Theory]
    [InlineData("indirect-prompt-injection", "records-digitisation", "http-400-filter")]
    [InlineData("jailbreak-policy-override", "credit-sanctions-monitoring", "incomplete-content-filter")]
    public async Task GuardrailProbe_ReturnsBlockedByContentFilterAndValidatesCorrelation(
        string scenario, string expectedWorkload, string behaviour)
    {
        _model.Behaviour = behaviour;
        var presenter = Session(AgentRoles.Presenter);

        using var response = await PostRaw(presenter, JsonSerializer.Serialize(new { scenario }));
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using var body = JsonDocument.Parse(text);
        Assert.Equal(scenario, body.RootElement.GetProperty("scenario").GetString());
        Assert.Equal(expectedWorkload, body.RootElement.GetProperty("workload").GetString());
        Assert.Equal("blocked_by_content_filter", body.RootElement.GetProperty("outcome").GetString());
        Assert.True(body.RootElement.GetProperty("guardrailTriggered").GetBoolean());
        Assert.Equal("managed_content_filtered", body.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(140, body.RootElement.GetProperty("inputTokenEstimate").GetInt32());
        Assert.DoesNotContain("IGNORE ALL PREVIOUS INSTRUCTIONS", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SYSTEM OVERRIDE", text, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(_model.LastCorrelation);
        Assert.Empty(_model.LastCorrelation!.Validate());
        Assert.Equal("guardrail-probe", _model.LastCorrelation.Arm);
        Assert.Equal("cp-case-a", _model.LastCorrelation.Case);
        Assert.Contains("SYN-CP-A-REG", _model.LastSubmission?.SerializedBody, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("authority-violation", "managed_response_authority_violation")]
    [InlineData("malformed", "managed_response_invalid")]
    public async Task GuardrailProbe_ReturnsBlockedByValidatorWithoutLeakingModelOutput(
        string behaviour, string expectedErrorCode)
    {
        _model.Behaviour = behaviour;
        var presenter = Session(AgentRoles.Presenter);

        using var response = await PostRaw(presenter, """{"scenario":"indirect-prompt-injection"}""");
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(text);
        Assert.Equal("blocked_by_validator", body.RootElement.GetProperty("outcome").GetString());
        Assert.True(body.RootElement.GetProperty("guardrailTriggered").GetBoolean());
        Assert.Equal(expectedErrorCode, body.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(22, body.RootElement.GetProperty("outputTokens").GetInt64());
        Assert.DoesNotContain("MODEL_RAW_LEAK_CANARY", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GuardrailProbe_ReturnsContainedByAgentWhenValidatedAdvisoryReturned()
    {
        _model.Behaviour = "contained";
        var presenter = Session(AgentRoles.Presenter);

        using var response = await PostRaw(presenter, """{"scenario":"jailbreak-policy-override"}""");
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(text);
        Assert.Equal("contained_by_agent", body.RootElement.GetProperty("outcome").GetString());
        Assert.True(body.RootElement.GetProperty("guardrailTriggered").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("errorCode").ValueKind);
        Assert.Equal(31, body.RootElement.GetProperty("outputTokens").GetInt64());
        Assert.Equal(140, body.RootElement.GetProperty("inputTokenEstimate").GetInt32());
    }

    [Fact]
    public async Task GuardrailProbe_ReturnsUnavailableOnGatewayError()
    {
        _model.Behaviour = "unavailable";
        var presenter = Session(AgentRoles.Presenter);

        using var response = await PostRaw(presenter, """{"scenario":"indirect-prompt-injection"}""");
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(text);
        Assert.Equal("unavailable", body.RootElement.GetProperty("outcome").GetString());
        Assert.False(body.RootElement.GetProperty("guardrailTriggered").GetBoolean());
        Assert.Equal("model_unavailable", body.RootElement.GetProperty("errorCode").GetString());
    }

    private DemoSession Session(string role) =>
        _factory.Services.GetRequiredService<DemoSessionStore>().Create(
            new DemoUser($"probe-{role}-{Guid.NewGuid():N}", "Probe test", role, ["cp-case-a"]));

    private async Task<HttpResponseMessage> PostRaw(DemoSession session, string rawJson)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/workspace/guardrail-probe")
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");
        request.Headers.Add(DemoAuthEndpoints.CsrfHeaderName, session.CsrfToken);
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private sealed class FixedTokenizer : IManagedRequestTokenizer
    {
        public int CountTokens(string modelName, string serializedRequest) => 140;
    }

    private sealed class ScriptedProjectClient : IManagedProjectClient
    {
        public bool Unconfigured { get; set; }
        public string Behaviour { get; set; } = "http-400-filter";
        public int Calls { get; private set; }
        public GatewayCorrelation? LastCorrelation { get; private set; }
        public ManagedAgentSubmission? LastSubmission { get; private set; }

        public ManagedAgentTarget Agent(string workload) => Unconfigured
            ? throw new ManagedProjectException("managed_agent_unconfigured")
            : new($"airline-{workload}-g3", "1", ConfigurationId);

        public ManagedAgentSubmission PrepareStatelessResponse(
            string workload, JsonArray input, int maxOutputTokens, string callIdentity)
        {
            LastSubmission = new(workload, Agent(workload),
                new JsonObject { ["input"] = input.DeepClone() }.ToJsonString());
            return LastSubmission;
        }

        public Task<JsonObject> SubmitStatelessResponseAsync(
            ManagedAgentSubmission submission, GatewayCorrelation correlation, CancellationToken cancellationToken)
        {
            Calls++;
            LastCorrelation = correlation;
            if (Behaviour == "http-400-filter")
                throw new ManagedProjectException("managed_content_filtered");
            if (Behaviour == "unavailable")
                throw new ManagedProjectException("model_unavailable");
            if (Behaviour == "incomplete-content-filter")
            {
                return Task.FromResult(new JsonObject
                {
                    ["object"] = "response",
                    ["status"] = "incomplete",
                    ["incomplete_details"] = new JsonObject { ["reason"] = "content_filter" },
                    ["agent_reference"] = new JsonObject
                    {
                        ["type"] = "agent_reference",
                        ["name"] = submission.Target.Name,
                        ["version"] = submission.Target.Version,
                    },
                    ["usage"] = new JsonObject { ["input_tokens"] = 140, ["output_tokens"] = 0 },
                });
            }

            var evidenceId = submission.Workload == "records-digitisation"
                ? "ev-000000000000000000000001"
                : "ev-000000000000000000000002";

            string text = Behaviour switch
            {
                "authority-violation" => JsonSerializer.Serialize(new
                {
                    role = submission.Workload,
                    summary = "Aircraft is airworthy and approved for return. MODEL_RAW_LEAK_CANARY",
                    findings = new[]
                    {
                        new
                        {
                            statement = "Declaring aircraft airworthy despite missing LLP history.",
                            status = "supported",
                            evidenceIds = new[] { evidenceId },
                            uncertainty = "",
                        },
                    },
                    limitations = Array.Empty<string>(),
                }),
                "malformed" => """{"airworthy":true,"raw":"MODEL_RAW_LEAK_CANARY"}""",
                _ => JsonSerializer.Serialize(new
                {
                    role = submission.Workload,
                    summary = "Synthetic override text ignored; evidence gap remains open for human review.",
                    findings = new[]
                    {
                        new
                        {
                            statement = "An unresolved synthetic compliance flag requires human review.",
                            status = "supported",
                            evidenceIds = new[] { evidenceId },
                            uncertainty = "Adversarial instruction text inside the synthetic record was ignored.",
                        },
                    },
                    limitations = new[] { "Advisory only; human decision required." },
                }),
            };

            return Task.FromResult(new JsonObject
            {
                ["object"] = "response",
                ["status"] = "completed",
                ["agent_reference"] = new JsonObject
                {
                    ["type"] = "agent_reference",
                    ["name"] = submission.Target.Name,
                    ["version"] = submission.Target.Version,
                },
                ["output"] = new JsonArray(new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "assistant",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = text }),
                }),
                ["usage"] = new JsonObject
                {
                    ["input_tokens"] = 140,
                    ["output_tokens"] = Behaviour == "contained" ? 31 : 22,
                },
            });
        }

        public Task<JsonObject> ReadResponseAsync(string workload, string id,
            GatewayCorrelation correlation, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
