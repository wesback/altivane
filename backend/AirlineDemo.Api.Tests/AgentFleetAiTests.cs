using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Evaluation;
using AirlineDemo.Api.Foundry;
using AirlineDemo.Api.SourceSystems;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AirlineDemo.Api.Tests;

public sealed partial class AgentFleetAiTests : IAsyncLifetime
{
    private const string ConfigurationId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly string[] ReviewerRoles = [AgentIds.RecordsDigitisation, AgentIds.TransitionPlanning];
    private readonly string _statePath = Path.Combine(Path.GetTempPath(), $"agent-fleet-ai-{Guid.NewGuid():N}.json");
    private readonly ScriptedClient _model = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public ValueTask InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Demo:Passcode"] = "test-passcode",
                ["Demo:SeedCases"] = "true",
                ["CaseState:Path"] = _statePath,
                ["ModelGateway:Model"] = "gpt-4.1",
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
    public async Task Reviewer_run_asks_only_authorized_roles_and_logs_one_matching_managed_run()
    {
        var session = Session(AgentRoles.TechnicalReviewer);

        var run = await StartRun("cp-case-a", session);

        Assert.Equal(ReviewerRoles, _model.Workloads);
        Assert.Equal(AgentAdvisoryStatuses.Completed, run.AiStatus);
        Assert.Equal(AgentOrchestrator.Order, run.Advisories.Select(advisory => advisory.Role));
        Assert.All(run.Advisories.Where(advisory => !ReviewerRoles.Contains(advisory.Role)), advisory =>
        {
            Assert.Equal(AgentAdvisoryStatuses.NotRequested, advisory.Status);
            Assert.Equal(AgentAgreement.NotCompared, advisory.Agreement);
        });
        Assert.All(run.Advisories.Where(advisory => ReviewerRoles.Contains(advisory.Role)), advisory =>
            Assert.Equal(ManagedRoleInvocationStatus.Validated, advisory.Status));

        var record = await _factory.Services.GetRequiredService<IManagedWorkflowRunStore>()
            .ReadAsync(Assert.NotNull(run.AiRunId), session.User.Id, "cp-case-a", TestContext.Current.CancellationToken);
        Assert.NotNull(record);
        Assert.Equal("completed", record.Status);
        Assert.Equal(ReviewerRoles.Order(StringComparer.Ordinal), record.Roles.Select(role => role.Workload).Order(StringComparer.Ordinal));
        Assert.All(record.Roles, role => Assert.Equal("completed", role.Status));
    }

    [Fact]
    public async Task Advice_reports_all_three_agreement_values_without_changing_rule_outputs()
    {
        var session = Session(AgentRoles.TechnicalReviewer);
        var baseline = RuleOutputs(await _factory.Services.GetRequiredService<AgentOrchestrator>()
            .RunAsync("cp-case-a", "baseline", TestContext.Current.CancellationToken)
            ?? throw new InvalidOperationException("The baseline run did not start."));
        await Release("cp-case-a");

        _model.Behaviour = "supported";
        var agreeing = await StartRun("cp-case-a", session);
        var agreeingRules = RuleOutputs(agreeing);
        await Release("cp-case-a");
        _model.Behaviour = "insufficient";
        var differing = await StartRun("cp-case-a", session);

        Assert.All(agreeing.Advisories.Where(a => ReviewerRoles.Contains(a.Role)), a => Assert.Equal(AgentAgreement.Agrees, a.Agreement));
        Assert.All(differing.Advisories.Where(a => ReviewerRoles.Contains(a.Role)), a => Assert.Equal(AgentAgreement.Differs, a.Agreement));
        Assert.Contains(agreeing.Advisories, a => a.Agreement == AgentAgreement.NotCompared);
        Assert.Equal(baseline, agreeingRules);
        Assert.Equal(baseline, RuleOutputs(differing));
    }

    [Fact]
    public async Task Invalid_advice_is_not_compared_and_leaves_rules_unchanged()
    {
        var session = Session(AgentRoles.TechnicalReviewer);
        var baseline = RuleOutputs(await _factory.Services.GetRequiredService<AgentOrchestrator>()
            .RunAsync("cp-case-a", "baseline", TestContext.Current.CancellationToken)
            ?? throw new InvalidOperationException("The baseline run did not start."));
        await Release("cp-case-a");
        _model.Behaviour = "unknown-citation";

        var run = await StartRun("cp-case-a", session);

        Assert.Equal(AgentAdvisoryStatuses.Unavailable, run.AiStatus);
        Assert.All(run.Advisories, advisory =>
        {
            Assert.Equal(AgentAgreement.NotCompared, advisory.Agreement);
            Assert.Empty(advisory.Claims);
        });
        Assert.Equal(baseline, RuleOutputs(run));
        var record = await _factory.Services.GetRequiredService<IManagedWorkflowRunStore>()
            .ReadAsync(Assert.NotNull(run.AiRunId), session.User.Id, "cp-case-a", TestContext.Current.CancellationToken);
        Assert.NotNull(record);
        Assert.Equal("failed", record.Status);
        Assert.Equal("workflow_failed", record.ErrorCode);
        Assert.All(record.Roles, role => Assert.Equal("failed", role.Status));
    }

    [Fact]
    public async Task Open_sanctions_alert_routes_to_the_transition_hold_and_no_alert_to_planning()
    {
        var session = Session(AgentRoles.TechnicalReviewer);

        var clear = await StartRun("cp-case-b", session);
        await Release("cp-case-b");
        _factory.Services.GetRequiredService<SanctionsWatchlistFeed>().PublishNext();
        var held = await StartRun("cp-case-b", session);

        Assert.Equal(AgentIds.TransitionPlanning, clear.Route);
        Assert.Equal(AgentFleetGraph.HoldExecutorId, held.Route);
        Assert.Equal("on-hold", held.Agents.Single(agent => agent.AgentId == AgentIds.TransitionPlanning).Status);
        Assert.Equal(ManagedRoleInvocationStatus.Validated,
            held.Advisories.Single(advisory => advisory.Role == AgentIds.TransitionPlanning).Status);
    }

    [Fact]
    public async Task Presenter_runs_invoke_all_five_synthetic_specialists_while_monitoring_makes_no_model_calls()
    {
        var baseline = RuleOutputs(await _factory.Services.GetRequiredService<AgentOrchestrator>()
            .RunAsync("cp-case-c", "baseline", TestContext.Current.CancellationToken)
            ?? throw new InvalidOperationException("The baseline run did not start."));
        await Release("cp-case-c");

        var presenterRun = await StartRun("cp-case-c", Session(AgentRoles.Presenter));
        var presenterRules = RuleOutputs(presenterRun);
        var presenterCalls = _model.Submissions;
        var monitored = await _factory.Services.GetRequiredService<AgentOrchestrator>()
            .RerunMonitoredAsync("scheduled monitoring", TestContext.Current.CancellationToken);

        Assert.Equal(AgentOrchestrator.Order, _model.Workloads);
        Assert.Equal(AgentOrchestrator.Order.Count, presenterCalls);
        Assert.Equal(presenterCalls, _model.Submissions);
        Assert.NotNull(presenterRun.AiRunId);
        Assert.Equal(AgentAdvisoryStatuses.Completed, presenterRun.AiStatus);
        Assert.Equal(AgentIds.TransitionPlanning, presenterRun.Route);
        Assert.Equal(baseline, presenterRules);
        Assert.All(presenterRun.Advisories, advisory =>
            Assert.Equal(ManagedRoleInvocationStatus.Validated, advisory.Status));
        Assert.All(new[] { "technical", "finance", "maintenance", "records", "contracts" },
            source => Assert.False(SourceReadEndpoints.Allowed(AgentRoles.Presenter, source)));

        foreach (var run in monitored)
        {
            Assert.Null(run.AiRunId);
            Assert.Equal(AgentAdvisoryStatuses.NotRequested, run.AiStatus);
            Assert.All(run.Advisories, advisory => Assert.Equal(AgentAdvisoryStatuses.NotRequested, advisory.Status));
        }
    }

    [Fact]
    public async Task Presenter_run_uses_configured_supervisor_for_synthetic_case_pack_cases()
    {
        var supervisor = new ScriptedSupervisor(["utilisation-reserves", "contract-compliance"]);
        var statePath = Path.Combine(Path.GetTempPath(), $"agent-fleet-supervisor-{Guid.NewGuid():N}.json");
        try
        {
            await using var factory = _factory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["CaseState:Path"] = statePath,
                }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IManagedSupervisorClient>();
                    services.AddSingleton<IManagedSupervisorClient>(supervisor);
                });
            });
            using var client = factory.CreateClient();
            var session = factory.Services.GetRequiredService<DemoSessionStore>().Create(
                new DemoUser($"fleet-presenter-{Guid.NewGuid():N}", "Fleet AI test", AgentRoles.Presenter, ["cp-case-a", "cp-case-b", "cp-case-c"]));
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/cases/cp-case-a/agent-runs") { Content = JsonContent.Create(new { }) };
            request.Headers.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");
            request.Headers.Add(DemoAuthEndpoints.CsrfHeaderName, session.CsrfToken);
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            response.EnsureSuccessStatusCode();

            var run = factory.Services.GetRequiredService<AgentRunStore>().Latest("cp-case-a");
            Assert.NotNull(run);
            Assert.Equal(AgentAdvisoryStatuses.Completed, run.AiStatus);
            Assert.Equal(["validated", "validated"], run.SupervisorCalls.Select(call => call.Status));
            Assert.Equal(["utilisation-reserves", "contract-compliance"],
                run.SupervisorCalls.Select(call => call.SelectedStep));
            Assert.Equal(2, supervisor.CallCount);
        }
        finally
        {
            if (File.Exists(statePath)) File.Delete(statePath);
        }
    }

    [Fact]
    public async Task Unconfigured_agents_make_no_calls_and_keep_the_rule_run()
    {
        _model.Unconfigured = true;

        var run = await StartRun("cp-case-a", Session(AgentRoles.TechnicalReviewer));

        Assert.Equal(0, _model.Submissions);
        Assert.Equal(AgentAdvisoryStatuses.NotConfigured, run.AiStatus);
        Assert.Null(run.AiRunId);
        Assert.Equal(AgentAdvisoryStatuses.NotConfigured, run.Advisories.Single(a => a.Role == AgentIds.RecordsDigitisation).Status);
        Assert.NotEmpty(run.Findings);
    }

    [Fact]
    public async Task Each_run_takes_one_admission_and_the_rate_limit_stops_calls()
    {
        var session = Session(AgentRoles.TechnicalReviewer);
        for (var index = 0; index < ManagedWorkflowLimits.MaxStartsPer15Minutes; index++)
        {
            Assert.Equal(AgentAdvisoryStatuses.Completed, (await StartRun("cp-case-a", session)).AiStatus);
            await Release("cp-case-a");
        }
        var calls = _model.Submissions;

        var limited = await StartRun("cp-case-a", session);

        Assert.Equal(ManagedWorkflowLimits.MaxStartsPer15Minutes * ReviewerRoles.Length, calls);
        Assert.Equal(calls, _model.Submissions);
        Assert.Equal(AgentAdvisoryStatuses.LimitReached, limited.AiStatus);
        Assert.Null(limited.AiRunId);
    }

    [Fact]
    public async Task Specialists_endpoint_runs_the_fleet_and_shares_its_managed_run()
    {
        var session = Session(AgentRoles.TechnicalReviewer);

        using var started = await PostSpecialists("cp-case-a", session, ReviewerRoles);

        Assert.Equal("completed", started.RootElement.GetProperty("status").GetString());
        var runId = started.RootElement.GetProperty("runId").GetGuid();
        var results = started.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(ReviewerRoles, results.Select(result => result.GetProperty("workload").GetString()));
        Assert.All(results, result =>
        {
            Assert.Equal("1", result.GetProperty("agentVersion").GetString());
            Assert.NotEqual(0, result.GetProperty("evidence").GetArrayLength());
        });
        var run = _factory.Services.GetRequiredService<AgentRunStore>().Latest("cp-case-a");
        Assert.NotNull(run);
        Assert.Equal(runId, run.AiRunId);
        Assert.Equal($"specialists run by {session.User.Id}", run.Trigger);
        Assert.Equal(AgentAdvisoryStatuses.Completed, run.AiStatus);
        Assert.Equal(ReviewerRoles, run.Advisories
            .Where(advisory => advisory.Status == ManagedRoleInvocationStatus.Validated)
            .Select(advisory => advisory.Role));
        using var status = await Send(HttpMethod.Get, $"/api/v1/cases/cp-case-a/specialists/runs/{runId}", session);
        Assert.Equal("completed", status.RootElement.GetProperty("status").GetString());
        Assert.Equal(ReviewerRoles.Length, _model.Submissions);
    }

    [Fact]
    public async Task Legal_reviewer_reads_the_specialists_log_while_fleet_starts_stay_protected()
    {
        var session = Session(AgentRoles.LegalReviewer);

        using var started = await PostSpecialists("cp-case-a", session, [AgentIds.ContractCompliance]);
        var runId = started.RootElement.GetProperty("runId").GetGuid();
        using var status = await Send(HttpMethod.Get, $"/api/v1/cases/cp-case-a/specialists/runs/{runId}", session);
        using var fleetStart = await SendRaw(HttpMethod.Post, "/api/cases/cp-case-a/agent-runs", session, new { });

        Assert.Equal("completed", status.RootElement.GetProperty("status").GetString());
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, fleetStart.StatusCode);
        var run = _factory.Services.GetRequiredService<AgentRunStore>().Latest("cp-case-a");
        Assert.NotNull(run);
        Assert.Equal(runId, run.AiRunId);
        Assert.All(run.Advisories.Where(advisory => advisory.Role != AgentIds.ContractCompliance),
            advisory => Assert.Equal(AgentAdvisoryStatuses.NotRequested, advisory.Status));
    }

    [Fact]
    public async Task A_case_paused_for_approval_refuses_both_starts_before_any_model_call()
    {
        var paused = await _factory.Services.GetRequiredService<AgentOrchestrator>()
            .RunAsync("cp-case-a", "baseline", TestContext.Current.CancellationToken);
        Assert.NotNull(paused);
        Assert.Equal(AgentApprovalStatuses.Pending, paused.ApprovalStatus);
        var session = Session(AgentRoles.TechnicalReviewer);

        using var specialists = await SendRaw(HttpMethod.Post, "/api/v1/cases/cp-case-a/specialists/runs", session, new { roles = ReviewerRoles });
        using var fleet = await SendRaw(HttpMethod.Post, "/api/cases/cp-case-a/agent-runs", session, new { });

        foreach (var response in new[] { specialists, fleet })
        {
            Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            var code = body.RootElement.TryGetProperty("code", out var flat) ? flat : body.RootElement.GetProperty("error").GetProperty("code");
            Assert.Equal("approval_pending", code.GetString());
        }
        Assert.Equal(0, _model.Submissions);
        var stored = _factory.Services.GetRequiredService<AgentRunStore>().Latest("cp-case-a");
        Assert.NotNull(stored);
        Assert.NotSame(paused, stored);
        Assert.Equal(paused.RunId, stored.RunId);
    }

    [Fact]
    public async Task Specialists_endpoint_reports_a_fleet_run_with_no_valid_advice_as_failed()
    {
        _model.Behaviour = "unknown-citation";

        using var started = await PostSpecialists("cp-case-a", Session(AgentRoles.TechnicalReviewer), ReviewerRoles);

        Assert.Equal("failed", started.RootElement.GetProperty("status").GetString());
        Assert.Equal(0, started.RootElement.GetProperty("results").GetArrayLength());
    }

    private async Task<JsonDocument> PostSpecialists(string caseId, DemoSession session, IReadOnlyList<string> roles) =>
        await Send(HttpMethod.Post, $"/api/v1/cases/{caseId}/specialists/runs", session, new { roles });

    private async Task<JsonDocument> Send(HttpMethod method, string path, DemoSession session, object? body = null)
    {
        using var response = await SendRaw(method, path, session, body);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text);
    }

    private async Task<HttpResponseMessage> SendRaw(HttpMethod method, string path, DemoSession session, object? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");
        request.Headers.Add(DemoAuthEndpoints.CsrfHeaderName, session.CsrfToken);
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static string RuleOutputs(AgentRun run) => JsonSerializer.Serialize(new
    {
        run.Findings,
        run.Agents,
        run.Route,
        actions = run.Actions.Select(action => new { action.AgentId, action.Kind, action.Status, action.Title }),
        recommendations = run.Recommendations.Select(item => new { item.AgentId, item.Kind, item.Status, item.Title }),
    });

    /// <summary>Cancels the case's approval pause through the endpoint so the next test step can start a run.</summary>
    private async Task Release(string caseId)
    {
        var run = _factory.Services.GetRequiredService<AgentRunStore>().Latest(caseId);
        Assert.NotNull(run);
        if (run.ApprovalStatus != AgentApprovalStatuses.Pending) return;
        var role = run.Actions.First(action => action.Status == ActionStatuses.PendingApproval).ApprovalRole!;
        using var response = await SendRaw(HttpMethod.Post, $"/api/cases/{caseId}/agent-runs/{run.RunId}/approval/cancel",
            Session(role), new { reason = "Release the case for the next test run." });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    private DemoSession Session(string role) =>
        _factory.Services.GetRequiredService<DemoSessionStore>().Create(
            new DemoUser($"fleet-{role}-{Guid.NewGuid():N}", "Fleet AI test", role, ["cp-case-a", "cp-case-b", "cp-case-c"]));

    private async Task<AgentRun> StartRun(string caseId, DemoSession session)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/cases/{caseId}/agent-runs") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");
        request.Headers.Add(DemoAuthEndpoints.CsrfHeaderName, session.CsrfToken);
        using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var run = _factory.Services.GetRequiredService<AgentRunStore>().Latest(caseId);
        Assert.NotNull(run);
        Assert.Equal(run.RunId, body.RootElement.GetProperty("runId").GetString());
        Assert.Equal(run.AiStatus, body.RootElement.GetProperty("aiStatus").GetString());
        Assert.Equal(run.Advisories.Count, body.RootElement.GetProperty("advisories").GetArrayLength());
        return run;
    }

    private sealed class FixedTokenizer : IManagedRequestTokenizer
    {
        public int CountTokens(string modelName, string serializedRequest) => 25;
    }

    private sealed class ScriptedSupervisor(IReadOnlyList<string> proposals) : IManagedSupervisorClient
    {
        public int CallCount { get; private set; }

        public Task<ManagedSupervisorResult> ProposeNextStepAsync(
            string runId,
            string caseId,
            int sequence,
            IReadOnlyList<string> eligibleSteps,
            ManagedRoleRequestContext context,
            ManagedWorkflowTokenLedger tokenLedger,
            CancellationToken cancellationToken)
        {
            var index = CallCount++;
            var proposed = index < proposals.Count ? proposals[index] : eligibleSteps[0];
            return Task.FromResult(new ManagedSupervisorResult(
                "validated", proposed, null, 100, 15, "gateway-runtime/runtime", "gpt-4.1", "2025-01-01",
                ConfigurationId, $"call-sup-{sequence}"));
        }
    }

    [GeneratedRegex("\"evidenceId\"\\s*:\\s*\"([^\"]+)\"")]
    private static partial Regex EvidenceIdPattern();

    private sealed class ScriptedClient : IManagedProjectClient
    {
        private readonly Lock _gate = new();
        private readonly List<string> _workloads = [];

        public bool Unconfigured { get; set; }
        public string Behaviour { get; set; } = "supported";
        public int Submissions { get { lock (_gate) return _workloads.Count; } }
        public IReadOnlyList<string> Workloads { get { lock (_gate) return [.. _workloads]; } }

        public ManagedAgentTarget Agent(string workload) => Unconfigured
            ? throw new ManagedProjectException("managed_agent_unconfigured")
            : new($"airline-{workload}-g3", "1", ConfigurationId);

        public ManagedAgentSubmission PrepareStatelessResponse(
            string workload, JsonArray input, int maxOutputTokens, string callIdentity) =>
            new(workload, Agent(workload), new JsonObject { ["input"] = input.DeepClone() }.ToJsonString());

        public Task<JsonObject> SubmitStatelessResponseAsync(
            ManagedAgentSubmission submission, GatewayCorrelation correlation, CancellationToken cancellationToken)
        {
            lock (_gate) _workloads.Add(submission.Workload);
            var cited = EvidenceIdPattern().Match(Regex.Unescape(Regex.Unescape(submission.SerializedBody))) is { Success: true } match
                ? match.Groups[1].Value
                : null;
            var finding = Behaviour switch
            {
                "supported" when cited is not null => new { statement = "The packet supports the rule result.", status = "supported", evidenceIds = new[] { cited }, uncertainty = "" },
                "unknown-citation" => new { statement = "Cites unknown evidence.", status = "supported", evidenceIds = new[] { "ev-unknown" }, uncertainty = "" },
                _ => new { statement = "The packet is not enough to decide.", status = "insufficient-evidence", evidenceIds = Array.Empty<string>(), uncertainty = "" },
            };
            var output = JsonSerializer.Serialize(new
            {
                role = submission.Workload,
                summary = "Evidence review completed.",
                findings = new[] { finding },
                limitations = Array.Empty<string>(),
            });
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
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = output }),
                }),
                ["usage"] = new JsonObject { ["input_tokens"] = 20, ["output_tokens"] = 25 },
            });
        }

        public Task<JsonObject> ReadResponseAsync(string workload, string id,
            GatewayCorrelation correlation, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
