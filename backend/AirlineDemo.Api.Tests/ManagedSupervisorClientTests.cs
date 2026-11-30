using System.Net;
using System.Text;
using AirlineDemo.Api.Foundry;
using Azure.Core;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Tests;

public sealed class ManagedSupervisorClientTests
{
    private static readonly IReadOnlyList<string> EligibleSteps = ["records-digitisation", "utilisation-reserves"];
    private const string ModelConfiguration = "gateway-runtime/runtime";

    private static WebApplicationFactory<Program> Host(Edge edge, Dictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Demo:Passcode"] = "test-passcode",
            ["CaseState:Path"] = Path.Combine(Path.GetTempPath(), $"managed-supervisor-{Guid.NewGuid():N}.json"),
            ["ModelGateway:Endpoint"] = "https://gateway.private.invalid/",
            ["ModelGateway:Audience"] = "api://managed-gateway",
            ["ModelGateway:DeploymentName"] = ModelConfiguration,
            ["ModelGateway:Model"] = "gpt-4.1",
            ["ModelGateway:ModelVersion"] = "2025-01-01",
        };
        foreach (var pair in overrides ?? []) settings[pair.Key] = pair.Value;
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<HttpMessageHandler>(edge);
                services.AddSingleton<Func<TokenCredential>>(_ => () =>
                {
                    edge.Credentials++;
                    return edge.Credential;
                });
                services.AddSingleton<IManagedRequestTokenizer, CountingTokenizer>();
            });
        });
    }

    [Fact]
    public async Task ConfiguredSupervisor_UsesOnlyTheConnectedRuntimeRouteAndReturnsAnEligibleProposal()
    {
        var edge = new Edge(
            """{"status":"completed","output_text":"{\"nextStep\":\"records-digitisation\"}","usage":{"input_tokens":123,"output_tokens":19}}""");
        using var host = Host(edge);
        var calls = 0;
        var context = new ManagedRoleRequestContext("presenter", "case-001", () => calls++);
        var ledger = new ManagedWorkflowTokenLedger();

        var result = await host.Services.GetRequiredService<IManagedSupervisorClient>().ProposeNextStepAsync(
            "RUN-case-001-001", "case-001", 1, EligibleSteps, context, ledger, TestContext.Current.CancellationToken);

        Assert.Equal("validated", result.Status);
        Assert.Equal("records-digitisation", result.ProposedStep);
        Assert.Equal((100, 19), (result.InputTokenEstimate, result.OutputTokens));
        Assert.Equal((1, 1, 1), (edge.Credentials, edge.Credential.Tokens, edge.Calls));
        Assert.Equal("https://gateway.private.invalid/models/openai/v1/responses", edge.Uri);
        Assert.Equal(["api://managed-gateway/.default"], edge.Scopes);
        Assert.Equal("runtime", edge.Model);
        Assert.Equal("false", edge.Store);
        Assert.Equal(["records-digitisation", "utilisation-reserves"], edge.EligibleSteps);
        using (var prompt = System.Text.Json.JsonDocument.Parse(edge.Prompt!))
        {
            Assert.Equal(
                ["caseId", "eligibleSteps", "runId"],
                prompt.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            Assert.Equal("case-001", prompt.RootElement.GetProperty("caseId").GetString());
            Assert.Equal("RUN-case-001-001", prompt.RootElement.GetProperty("runId").GetString());
        }
        Assert.Equal(ManagedSupervisorClient.ConfigurationId("gateway-runtime/runtime", "gpt-4.1", "2025-01-01"),
            edge.Headers["x-gateway-model-configuration"]);
        Assert.Equal("case-001", edge.Headers["x-gateway-case"]);
        Assert.StartsWith("call-", edge.Headers["x-gateway-call-identity"]);
        Assert.True(calls >= 4);
        Assert.Equal([100], ledger.InputTokens);
        Assert.Equal([19L], ledger.OutputTokens);
    }

    [Fact]
    public async Task Supervisor_RejectsAnIneligibleProposalAndDoesNotExceedTheBudget()
    {
        var edge = new Edge(
            """{"status":"completed","output_text":"{\"nextStep\":\"transition-planning\"}","usage":{"input_tokens":100,"output_tokens":30}}""");
        using var host = Host(edge);
        var ledger = new ManagedWorkflowTokenLedger();

        var result = await host.Services.GetRequiredService<IManagedSupervisorClient>().ProposeNextStepAsync(
            "RUN-case-001-001", "case-001", 1, EligibleSteps,
            new ManagedRoleRequestContext("presenter", "case-001", () => { }), ledger,
            TestContext.Current.CancellationToken);

        Assert.Equal("rejected", result.Status);
        Assert.Equal("supervisor_proposal_invalid", result.ErrorCode);
        Assert.Null(result.ProposedStep);
        Assert.Equal([30L], ledger.OutputTokens);
    }

    [Fact]
    public async Task Supervisor_RejectsAProposalThatAddsApprovalAuthority()
    {
        var edge = new Edge(
            """{"status":"completed","output_text":"{\"nextStep\":\"records-digitisation\",\"approve\":true}","usage":{"input_tokens":100,"output_tokens":20}}""");
        using var host = Host(edge);

        var result = await host.Services.GetRequiredService<IManagedSupervisorClient>().ProposeNextStepAsync(
            "RUN-case-001-001", "case-001", 1, EligibleSteps,
            new ManagedRoleRequestContext("presenter", "case-001", () => { }),
            new ManagedWorkflowTokenLedger(), TestContext.Current.CancellationToken);

        Assert.Equal("rejected", result.Status);
        Assert.Equal("supervisor_proposal_invalid", result.ErrorCode);
        Assert.Null(result.ProposedStep);
    }

    [Fact]
    public async Task Supervisor_RejectsDuplicateEligibleStepsBeforeCredentialsOrNetwork()
    {
        var edge = new Edge("{}");
        using var host = Host(edge);

        var result = await host.Services.GetRequiredService<IManagedSupervisorClient>().ProposeNextStepAsync(
            "RUN-case-001-001", "case-001", 1, ["records-digitisation", "records-digitisation"],
            new ManagedRoleRequestContext("presenter", "case-001", () => { }),
            new ManagedWorkflowTokenLedger(), TestContext.Current.CancellationToken);

        Assert.Equal("rejected", result.Status);
        Assert.Equal("supervisor_request_invalid", result.ErrorCode);
        Assert.Equal((0, 0, 0), (edge.Credentials, edge.Credential.Tokens, edge.Calls));
    }

    [Fact]
    public async Task Supervisor_RequiresOutputUsageBeforeAcceptingAProposal()
    {
        var edge = new Edge("""{"status":"completed","output_text":"{\"nextStep\":\"records-digitisation\"}"}""");
        using var host = Host(edge);
        var ledger = new ManagedWorkflowTokenLedger();

        var result = await host.Services.GetRequiredService<IManagedSupervisorClient>().ProposeNextStepAsync(
            "RUN-case-001-001", "case-001", 1, EligibleSteps,
            new ManagedRoleRequestContext("presenter", "case-001", () => { }), ledger,
            TestContext.Current.CancellationToken);

        Assert.Equal("rejected", result.Status);
        Assert.Equal("supervisor_usage_unavailable", result.ErrorCode);
        Assert.Null(result.ProposedStep);
        Assert.Equal([1000L], ledger.OutputTokens);
    }

    [Fact]
    public async Task Supervisor_RejectsToolCallsEvenWhenTheResponseAlsoContainsProposalText()
    {
        var edge = new Edge(
            """{"status":"completed","output_text":"{\"nextStep\":\"records-digitisation\"}","output":[{"type":"function_call","call_id":"call_1","name":"ignored","arguments":"{}"}],"usage":{"input_tokens":100,"output_tokens":12}}""");
        using var host = Host(edge);
        var ledger = new ManagedWorkflowTokenLedger();

        var result = await host.Services.GetRequiredService<IManagedSupervisorClient>().ProposeNextStepAsync(
            "RUN-case-001-001", "case-001", 1, EligibleSteps,
            new ManagedRoleRequestContext("presenter", "case-001", () => { }), ledger,
            TestContext.Current.CancellationToken);

        Assert.Equal("rejected", result.Status);
        Assert.Equal("supervisor_tool_call", result.ErrorCode);
        Assert.Null(result.ProposedStep);
        Assert.Equal([12L], ledger.OutputTokens);
    }

    [Fact]
    public async Task Supervisor_HaltsAsStaleBeforeRequestingCredentialsOrCallingTheGateway()
    {
        var edge = new Edge("{}");
        using var host = Host(edge);
        var ledger = new ManagedWorkflowTokenLedger();

        var result = await host.Services.GetRequiredService<IManagedSupervisorClient>().ProposeNextStepAsync(
            "RUN-case-001-001", "case-001", 1, EligibleSteps,
            new ManagedRoleRequestContext("presenter", "case-001",
                () => throw new ManagedWorkflowException("workflow_case_changed")),
            ledger, TestContext.Current.CancellationToken);

        Assert.Equal("stale", result.Status);
        Assert.Equal("workflow_case_changed", result.ErrorCode);
        Assert.Equal((0, 0, 0), (edge.Credentials, edge.Credential.Tokens, edge.Calls));
        Assert.Equal([1000L], ledger.OutputTokens);
    }

    [Fact]
    public async Task Supervisor_RejectsMalformedProposalText()
    {
        var edge = new Edge(
            """{"status":"completed","output_text":"not-json","usage":{"input_tokens":100,"output_tokens":12}}""");
        using var host = Host(edge);

        var result = await host.Services.GetRequiredService<IManagedSupervisorClient>().ProposeNextStepAsync(
            "RUN-case-001-001", "case-001", 1, EligibleSteps,
            new ManagedRoleRequestContext("presenter", "case-001", () => { }),
            new ManagedWorkflowTokenLedger(), TestContext.Current.CancellationToken);

        Assert.Equal("rejected", result.Status);
        Assert.Equal("supervisor_response_invalid", result.ErrorCode);
    }

    [Fact]
    public async Task Supervisor_DoesNotAcceptNonSuccessfulGatewayResponses()
    {
        var edge = new Edge("{}", HttpStatusCode.ServiceUnavailable);
        using var host = Host(edge);

        var result = await host.Services.GetRequiredService<IManagedSupervisorClient>().ProposeNextStepAsync(
            "RUN-case-001-001", "case-001", 1, EligibleSteps,
            new ManagedRoleRequestContext("presenter", "case-001", () => { }),
            new ManagedWorkflowTokenLedger(), TestContext.Current.CancellationToken);

        Assert.Equal("unavailable", result.Status);
        Assert.Equal("supervisor_model_unavailable", result.ErrorCode);
        Assert.Equal(1, edge.Calls);
    }

    [Theory]
    [InlineData("ModelGateway:Endpoint", "https://example.openai.azure.com/")]
    [InlineData("ModelGateway:DeploymentName", "unapproved/runtime")]
    [InlineData("ModelGateway:Model", "")]
    public async Task Supervisor_RefusesUnapprovedConfigurationBeforeCredentialsOrNetwork(string key, string value)
    {
        var edge = new Edge("{}");
        using var host = Host(edge, new() { [key] = value });

        var result = await host.Services.GetRequiredService<IManagedSupervisorClient>().ProposeNextStepAsync(
            "RUN-case-001-001", "case-001", 1, EligibleSteps,
            new ManagedRoleRequestContext("presenter", "case-001", () => { }), new ManagedWorkflowTokenLedger(),
            TestContext.Current.CancellationToken);

        Assert.Equal("not-configured", result.Status);
        Assert.Equal((0, 0, 0), (edge.Credentials, edge.Credential.Tokens, edge.Calls));
    }

    private sealed class CountingTokenizer : IManagedRequestTokenizer
    {
        public int CountTokens(string modelName, string serializedRequest) => 100;
    }

    private sealed class Edge(string response, HttpStatusCode responseStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        public FakeCredential Credential { get; } = new();
        public int Credentials { get; set; }
        public int Calls { get; private set; }
        public string? Uri { get; private set; }
        public string? Model { get; private set; }
        public string? Store { get; private set; }
        public string? Prompt { get; private set; }
        public string[] EligibleSteps { get; private set; } = [];
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Scopes => Credential.Scopes;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Uri = request.RequestUri?.AbsoluteUri;
            foreach (var header in request.Headers)
                if (header.Value.SingleOrDefault() is { } value)
                    Headers[header.Key] = value;
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var json = System.Text.Json.JsonDocument.Parse(body);
            var root = json.RootElement;
            Model = root.GetProperty("model").GetString();
            Store = root.GetProperty("store").GetBoolean().ToString().ToLowerInvariant();
            var prompt = root.GetProperty("input")[1].GetProperty("content")[0].GetProperty("text").GetString()!;
            Prompt = prompt;
            using var promptJson = System.Text.Json.JsonDocument.Parse(prompt);
            EligibleSteps = promptJson.RootElement.GetProperty("eligibleSteps").EnumerateArray()
                .Select(step => step.GetString()!).ToArray();
            return new HttpResponseMessage(responseStatus)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class FakeCredential : TokenCredential
    {
        public int Tokens { get; private set; }
        public List<string> Scopes { get; } = [];

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken)
        {
            Tokens++;
            Scopes.AddRange(requestContext.Scopes);
            return ValueTask.FromResult(new AccessToken("fake-token", DateTimeOffset.UtcNow.AddMinutes(5)));
        }
    }
}
