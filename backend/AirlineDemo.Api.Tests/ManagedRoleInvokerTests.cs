using System.Text.Json;
using System.Text.Json.Nodes;
using AirlineDemo.Api.Evaluation;
using AirlineDemo.Api.Foundry;
using AirlineDemo.Api.SourceSystems;
using Microsoft.Extensions.Configuration;

namespace AirlineDemo.Api.Tests;

public sealed class ManagedRoleInvokerTests
{
    private const string CaseId = "case-001";
    private const string ConfigurationId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly ManagedAgentRoleDefinition Contracts =
        ManagedAgentDefinitionCatalog.Roles.Single(role => role.Workload == "contract-compliance");

    private readonly ScriptedClient _client = new();
    private readonly InMemoryManagedWorkflowRunStore _runs = new();
    private readonly FixedTokenizer _tokenizer = new();
    private readonly ManagedRoleInvoker _invoker;

    public ManagedRoleInvokerTests()
    {
        _invoker = new ManagedRoleInvoker(_runs, _client, _tokenizer,
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ModelGateway:Model"] = "gpt-4.1" }).Build(),
            TimeProvider.System);
    }

    [Fact]
    public async Task UnconfiguredRoleIsNotConfiguredWithoutRunRecordOrModelCall()
    {
        _client.Unconfigured = true;

        var admission = await _invoker.AdmitAsync(Context("user-1"), [Contracts], TestContext.Current.CancellationToken);

        Assert.Equal(ManagedRoleInvocationStatus.NotConfigured, admission.Status);
        Assert.Null(admission.Run);
        Assert.Equal(0, _client.Submissions);
        _client.Unconfigured = false;
        var next = await _invoker.AdmitAsync(Context("user-1"), [Contracts], TestContext.Current.CancellationToken);
        Assert.Equal(ManagedWorkflowAdmission.Started, next.Admission);
    }

    [Fact]
    public async Task RefusedAdmissionIsLimitReachedBeforeAnyModelCall()
    {
        var first = await _invoker.AdmitAsync(Context("user-2"), [Contracts], TestContext.Current.CancellationToken);
        var second = await _invoker.AdmitAsync(Context("user-2"), [Contracts], TestContext.Current.CancellationToken);

        Assert.Equal(ManagedWorkflowAdmission.Started, first.Admission);
        Assert.Equal(ManagedRoleInvocationStatus.LimitReached, second.Status);
        Assert.Equal(ManagedWorkflowAdmission.ActiveWorkflow, second.Admission);
        Assert.Null(second.Run);
        Assert.Equal(0, _client.Submissions);
    }

    [Theory]
    [InlineData("valid", ManagedRoleInvocationStatus.Validated, null)]
    [InlineData("filtered", ManagedRoleInvocationStatus.Filtered, "managed_response_invalid")]
    [InlineData("content-filtered-400", ManagedRoleInvocationStatus.Filtered, "managed_content_filtered")]
    [InlineData("unknown-citation", ManagedRoleInvocationStatus.Rejected, "managed_response_invalid")]
    [InlineData("unavailable", ManagedRoleInvocationStatus.Unavailable, "model_unavailable")]
    public async Task InvocationReturnsAdvisoryStatusAndRecordsRoleOutcome(
        string behaviour, string expectedStatus, string? expectedCode)
    {
        _client.Behaviour = behaviour;
        var (run, context, prepared) = await PrepareAsync("user-3", () => { });

        var outputCounts = new List<long>();
        var result = await _invoker.InvokeAsync(prepared, run, context, outputCounts,
            TestContext.Current.CancellationToken, CancellationToken.None);

        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(expectedCode, result.ErrorCode);
        Assert.Equal(expectedStatus == ManagedRoleInvocationStatus.Validated, result.Output is not null);
        Assert.Equal(expectedStatus == ManagedRoleInvocationStatus.Validated ? 1 : 0, outputCounts.Count);
        var role = Assert.Single((await _runs.ReadAsync(run.RunId, "user-3", CaseId,
            TestContext.Current.CancellationToken))!.Roles);
        Assert.Equal(expectedStatus == ManagedRoleInvocationStatus.Validated ? "completed" : "failed", role.Status);
        Assert.Equal(expectedCode, role.ErrorCode);
    }

    [Fact]
    public async Task LateOutputForChangedCaseIsStaleAndDiscarded()
    {
        var current = true;
        var (run, context, prepared) = await PrepareAsync("user-4", () =>
        {
            if (!current) throw new ManagedWorkflowException("workflow_case_changed");
        });
        _client.OnSubmit = () => current = false;

        var result = await _invoker.InvokeAsync(prepared, run, context, new List<long>(),
            TestContext.Current.CancellationToken, CancellationToken.None);

        Assert.Equal(ManagedRoleInvocationStatus.Stale, result.Status);
        Assert.Null(result.Output);
        Assert.Equal(1, _client.Submissions);
        var role = Assert.Single((await _runs.ReadAsync(run.RunId, "user-4", CaseId,
            TestContext.Current.CancellationToken))!.Roles);
        Assert.Equal("workflow_case_changed", role.ErrorCode);
    }

    [Fact]
    public async Task InvalidPacketRefusesOnlyThatRoleWithoutModelCall()
    {
        var context = Context("user-5");
        var admission = await _invoker.AdmitAsync(context, [Contracts], TestContext.Current.CancellationToken);

        var preparation = await _invoker.PrepareAsync(admission.Run!, context, Contracts,
            admission.Targets[Contracts.Workload], () => throw new ManagedWorkflowException("prior_finding_invalid"),
            1, TestContext.Current.CancellationToken);

        Assert.Null(preparation.Prepared);
        Assert.Equal(ManagedRoleInvocationStatus.Rejected, preparation.Status);
        Assert.Equal(0, _client.Submissions);
    }

    [Theory]
    [InlineData(8_000, true)]
    [InlineData(8_001, false)]
    public async Task InputLimitAdmitsTheBoundaryAndRecordsRefusedEstimates(int count, bool admitted)
    {
        _tokenizer.Count = count;
        var context = Context("user-limit");
        var admission = await _invoker.AdmitAsync(context, [Contracts], TestContext.Current.CancellationToken);

        var preparation = await _invoker.PrepareAsync(admission.Run!, context, Contracts,
            admission.Targets[Contracts.Workload],
            () => ManagedWorkflowEvidenceProjector.CreateInput(Contracts.Workload, CaseId, EmptyReads()),
            1, TestContext.Current.CancellationToken);

        Assert.Equal(admitted, preparation.Prepared is not null);
        Assert.Equal(0, _client.Submissions);
        if (!admitted)
        {
            Assert.Equal(ManagedRoleInvocationStatus.LimitReached, preparation.Status);
            Assert.Equal("role_input_token_limit", preparation.ErrorCode);
            var role = Assert.Single((await _runs.ReadAsync(admission.Run!.RunId, context.UserId, CaseId,
                TestContext.Current.CancellationToken))!.Roles);
            Assert.Equal("failed", role.Status);
            Assert.Equal(count, role.InputTokenEstimate);
            Assert.Equal("role_input_token_limit", role.ErrorCode);
        }
    }

    private async Task<(ManagedWorkflowRunSnapshot, ManagedRoleRequestContext, ManagedPreparedRole)> PrepareAsync(
        string userId, Action ensureCurrent)
    {
        var context = new ManagedRoleRequestContext(userId, CaseId, ensureCurrent);
        var admission = await _invoker.AdmitAsync(context, [Contracts], TestContext.Current.CancellationToken);
        var preparation = await _invoker.PrepareAsync(admission.Run!, context, Contracts,
            admission.Targets[Contracts.Workload],
            () => ManagedWorkflowEvidenceProjector.CreateInput(Contracts.Workload, CaseId, EmptyReads()),
            1, TestContext.Current.CancellationToken);
        return (admission.Run!, context, Assert.IsType<ManagedPreparedRole>(preparation.Prepared));
    }

    private static ManagedRoleRequestContext Context(string userId) => new(userId, CaseId, () => { });

    private static IReadOnlyDictionary<string, GovernedSourceReadResult> EmptyReads() =>
        new Dictionary<string, GovernedSourceReadResult>(StringComparer.Ordinal)
        {
            ["contracts"] = new("contracts", "available",
                (IReadOnlyList<SourceRecord<ContractsPayload>>)[], 0, "empty", null, []),
        };

    private sealed class FixedTokenizer : IManagedRequestTokenizer
    {
        public int Count { get; set; } = 25;
        public int CountTokens(string modelName, string serializedRequest) => Count;
    }

    private sealed class ScriptedClient : IManagedProjectClient
    {
        public bool Unconfigured { get; set; }
        public string Behaviour { get; set; } = "valid";
        public Action? OnSubmit { get; set; }
        public int Submissions { get; private set; }

        public ManagedAgentTarget Agent(string workload) => Unconfigured
            ? throw new ManagedProjectException("managed_agent_unconfigured")
            : new("airline-contract-compliance-g3", "1", ConfigurationId);

        public ManagedAgentSubmission PrepareStatelessResponse(
            string workload, JsonArray input, int maxOutputTokens, string callIdentity) =>
            new(workload, Agent(workload), new JsonObject { ["input"] = input.DeepClone() }.ToJsonString());

        public Task<JsonObject> SubmitStatelessResponseAsync(
            ManagedAgentSubmission submission, GatewayCorrelation correlation, CancellationToken cancellationToken)
        {
            Submissions++;
            OnSubmit?.Invoke();
            if (Behaviour == "unavailable") throw new ManagedProjectException("model_unavailable");
            if (Behaviour == "content-filtered-400") throw new ManagedProjectException("managed_content_filtered");
            var output = JsonSerializer.Serialize(new
            {
                role = submission.Workload,
                summary = "Evidence review completed.",
                findings = new[]
                {
                    new
                    {
                        statement = "The supplied packet has no contract evidence to review.",
                        status = "insufficient-evidence",
                        evidenceIds = Behaviour == "unknown-citation" ? new[] { "ev-unknown" } : Array.Empty<string>(),
                        uncertainty = "",
                    },
                },
                limitations = Array.Empty<string>(),
            });
            var response = new JsonObject
            {
                ["object"] = "response",
                ["status"] = Behaviour == "filtered" ? "incomplete" : "completed",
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
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = output }),
                }),
                ["usage"] = new JsonObject { ["input_tokens"] = 20, ["output_tokens"] = 25 },
            };
            if (Behaviour == "filtered")
                response["incomplete_details"] = new JsonObject { ["reason"] = "content_filter" };
            return Task.FromResult(response);
        }

        public Task<JsonObject> ReadResponseAsync(string workload, string id,
            GatewayCorrelation correlation, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
