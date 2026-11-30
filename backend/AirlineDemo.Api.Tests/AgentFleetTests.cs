using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Foundry;
using AirlineDemo.Api.SourceSystems;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AirlineDemo.Api.Tests;

public sealed class AgentAutonomyPolicyTests
{
    [Fact]
    public void L4_records_agent_executes_its_own_actions()
    {
        var decision = AutonomyPolicy.Evaluate(AgentCatalog.RecordsDigitisation, AgentActionKinds.RequestMissingRecords);

        Assert.Equal(PolicyOutcomes.Execute, decision.Outcome);
        Assert.Null(decision.ApprovalRole);
    }

    [Theory]
    [InlineData(AgentIds.UtilisationReserves, AgentActionKinds.IssueInvoice, AgentRoles.FinanceReviewer)]
    [InlineData(AgentIds.ContractCompliance, AgentActionKinds.SendNotice, AgentRoles.LegalReviewer)]
    public void L3_agents_need_the_named_human_approval(string agentId, string kind, string role)
    {
        var decision = AutonomyPolicy.Evaluate(AgentCatalog.Get(agentId), kind);

        Assert.Equal(PolicyOutcomes.ApprovalRequired, decision.Outcome);
        Assert.Equal(role, decision.ApprovalRole);
    }

    [Theory]
    [InlineData(AgentIds.TransitionPlanning, AgentActionKinds.BookMroSlot)]
    [InlineData(AgentIds.CreditSanctions, AgentActionKinds.RestrictCounterparty)]
    public void L2_agents_can_only_recommend(string agentId, string kind) =>
        Assert.Equal(PolicyOutcomes.RecommendOnly, AutonomyPolicy.Evaluate(AgentCatalog.Get(agentId), kind).Outcome);

    [Theory]
    [InlineData(AgentIds.RecordsDigitisation, AgentActionKinds.IssueInvoice)]
    [InlineData(AgentIds.UtilisationReserves, AgentActionKinds.SendNotice)]
    [InlineData(AgentIds.TransitionPlanning, AgentActionKinds.IssueInvoice)]
    public void Agents_cannot_take_actions_they_do_not_own(string agentId, string kind) =>
        Assert.Equal(PolicyOutcomes.Forbidden, AutonomyPolicy.Evaluate(AgentCatalog.Get(agentId), kind).Outcome);

    [Fact]
    public void Catalog_exposes_the_five_specialist_autonomy_levels()
    {
        Assert.Equal(
            ["L4", "L3", "L2", "L2", "L3"],
            new[] { AgentIds.RecordsDigitisation, AgentIds.UtilisationReserves, AgentIds.TransitionPlanning, AgentIds.CreditSanctions, AgentIds.ContractCompliance }
                .Select(id => AgentCatalog.Get(id).Autonomy));
    }

    [Fact]
    public void Credit_sanctions_catalog_describes_event_triggered_synthetic_scope()
    {
        var definition = AgentCatalog.CreditSanctions;

        Assert.Contains("event-triggered", definition.Guardrails[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("illustrative", definition.Guardrails[1], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("continuously", definition.Owns, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sanctions_screening_ignores_legal_form_suffixes()
    {
        var list = new WatchlistVersion(2, new DateOnly(2026, 10, 15), [new("SYN-1", "SYN OWNER B LTD", "P")]);

        Assert.Single(SanctionsScreening.Screen(["SYN OWNER B LIMITED"], list));
        Assert.Empty(SanctionsScreening.Screen(["SYN LESSEE BRAVO"], list));
    }
}

public sealed class AgentFleetTests : IAsyncLifetime
{
    private const string Passcode = "test-passcode";
    private readonly string _statePath = Path.Combine(Path.GetTempPath(), $"agent-fleet-{Guid.NewGuid():N}.json");
    private readonly AdjustableClock _clock = new();
    private readonly List<IAsyncDisposable> _factories = [];
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public ValueTask InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Demo:Passcode"] = Passcode,
                ["CaseState:Path"] = _statePath,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
            });
        });
        _factories.Add(_factory);
        _client = _factory.CreateClient();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        foreach (var factory in _factories) await factory.DisposeAsync();
        File.Delete(_statePath);
    }

    private Task<AgentRun> Run(string caseId) =>
        _factory.Services.GetRequiredService<AgentOrchestrator>().RunAsync(caseId, "test", CancellationToken.None)!;

    [Fact]
    public async Task Run_records_structured_policy_checks_and_autonomy_metadata_for_L4_L3_and_L2()
    {
        var run = await Run("cp-case-a");
        var session = await SignIn("presenter");

        var latest = await Latest("cp-case-a", session);

        Assert.Contains(latest.PolicyChecks, check =>
            check.AgentId == AgentIds.RecordsDigitisation
            && check.Autonomy == AutonomyLevels.L4Autonomous
            && check.ActionKind == AgentActionKinds.PublishRecordsRegister
            && check.Outcome == PolicyOutcomes.Execute);
        Assert.Contains(latest.PolicyChecks, check =>
            check.AgentId == AgentIds.ContractCompliance
            && check.Autonomy == AutonomyLevels.L3ActWithApproval
            && check.ActionKind == AgentActionKinds.SendNotice
            && check.Outcome == PolicyOutcomes.ApprovalRequired
            && check.ApprovalRole == AgentRoles.LegalReviewer);
        Assert.Contains(latest.PolicyChecks, check =>
            check.AgentId == AgentIds.TransitionPlanning
            && check.Autonomy == AutonomyLevels.L2Recommend
            && check.ActionKind == AgentActionKinds.BookMroSlot
            && check.Outcome == PolicyOutcomes.RecommendOnly);

        Assert.All(latest.Actions, action =>
        {
            Assert.Equal(AgentCatalog.Get(action.AgentId).Autonomy, action.Autonomy);
            Assert.False(string.IsNullOrWhiteSpace(action.PolicyReason));
        });
        Assert.All(latest.Recommendations, rec =>
            Assert.Equal(AgentCatalog.Get(rec.AgentId).Autonomy, rec.Autonomy));

        using var fleetRequest = new HttpRequestMessage(HttpMethod.Get, "/api/agents");
        fleetRequest.Headers.Add("Cookie", session.Cookie);
        using var fleetResponse = await _client.SendAsync(fleetRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, fleetResponse.StatusCode);
        using var fleetDoc = JsonDocument.Parse(await fleetResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var caseA = fleetDoc.RootElement.GetProperty("cases").EnumerateArray()
            .Single(item => item.GetProperty("caseId").GetString() == "cp-case-a");
        var latestSummary = caseA.GetProperty("latestRun");
        Assert.Equal("transition-planning", latestSummary.GetProperty("route").GetString());
        Assert.Equal(AgentApprovalStatuses.Pending, latestSummary.GetProperty("approvalStatus").GetString());
        Assert.True(latestSummary.GetProperty("pendingApprovals").GetInt32() > 0);
        Assert.True(latestSummary.GetProperty("pendingRecommendations").GetInt32() > 0);
    }

    [Theory]
    [InlineData("presenter")]
    [InlineData("reviewer")]
    [InlineData("fin-1")]
    [InlineData("legal-1")]
    [InlineData("exec-1")]
    public async Task Case_scoped_personas_can_read_the_run_trace(string userId)
    {
        var run = await Run("cp-case-a");
        var session = await SignIn(userId);

        var latest = await Latest("cp-case-a", session);

        Assert.Equal(run.RunId, latest.RunId);
        Assert.NotEmpty(latest.Steps);
    }

    [Fact]
    public async Task A_persona_cannot_read_another_cases_run_trace()
    {
        await Run("cp-case-a");
        var session = _factory.Services.GetRequiredService<DemoSessionStore>()
            .Create(new DemoUser("restricted", "Restricted", "presenter", ["cp-case-b"]));
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/cases/cp-case-a/agent-runs/latest");
        request.Headers.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");

        using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Progress_reports_each_correlated_request_and_respects_case_scope()
    {
        var specialist = UseControlledRecordsAgent();
        var presenter = await SignIn("presenter");
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var first = Post($"/api/cases/cp-case-a/agent-runs?progressId={firstId}", new { }, presenter);
        await specialist.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        try
        {
            var running = await Progress("cp-case-a", firstId, presenter.Cookie);
            Assert.Equal("running", running.Status);
            Assert.Equal("running", running.Roles.Single(r => r.AgentId == AgentIds.RecordsDigitisation).Status);
            Assert.Contains(running.Roles, r => r.Status == "queued");

            var second = Post($"/api/cases/cp-case-b/agent-runs?progressId={secondId}", new { }, presenter);
            await WaitUntilAsync(() => _factory.Services.GetRequiredService<AgentRunProgressStore>().Get(secondId, "cp-case-b") is not null);
            var queued = await Progress("cp-case-b", secondId, presenter.Cookie);
            Assert.Equal("queued", queued.Status);
            Assert.All(queued.Roles, role => Assert.Equal("queued", role.Status));

            using var duplicate = await Post($"/api/cases/cp-case-b/agent-runs?progressId={firstId}", new { }, presenter);
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
            using var wrongCase = await ProgressResponse("cp-case-b", firstId, presenter.Cookie);
            Assert.Equal(HttpStatusCode.NotFound, wrongCase.StatusCode);
            using var cache = await ProgressResponse("cp-case-a", firstId, presenter.Cookie);
            Assert.Equal("no-store", cache.Headers.CacheControl?.ToString());
            var restricted = _factory.Services.GetRequiredService<DemoSessionStore>()
                .Create(new DemoUser("restricted", "Restricted", "presenter", ["cp-case-b"]));
            using var denied = await ProgressResponse("cp-case-a", firstId, $"{DemoAuthEndpoints.CookieName}={restricted.Id}");
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            using var anonymous = await ProgressResponse("cp-case-a", firstId, null);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

            specialist.Release.TrySetResult();
            using var firstResponse = await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            using var secondResponse = await second.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
            Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
            var completed = await Progress("cp-case-a", firstId, presenter.Cookie);
            Assert.Equal("completed", completed.Status);
            Assert.All(completed.Roles, role => Assert.Equal("completed", role.Status));
        }
        finally { specialist.Release.TrySetResult(); }
    }

    [Fact]
    public async Task Latest_run_read_does_not_wait_for_an_unrelated_run_and_rejects_a_revoked_session()
    {
        var specialist = UseControlledRecordsAgent(blockCase: "cp-case-a");
        var presenter = await SignIn("presenter");
        using (var started = await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var pending = Post("/api/cases/cp-case-a/agent-runs", new { }, presenter);
        await specialist.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        try
        {
            var latest = await Latest("cp-case-c", presenter).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(AgentApprovalStatuses.Pending, latest.ApprovalStatus);
            var sessionId = presenter.Cookie.Split('=', 2)[1];
            _factory.Services.GetRequiredService<DemoSessionStore>().Remove(sessionId);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/cases/cp-case-c/agent-runs/latest");
            request.Headers.Add("Cookie", presenter.Cookie);
            using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        finally
        {
            specialist.Release.TrySetResult();
            using var response = await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Latest_run_rechecks_session_after_waiting_for_store_state()
    {
        await Run("cp-case-c");
        var presenter = await SignIn("presenter");
        var store = _factory.Services.GetRequiredService<AgentRunStore>();
        var sessions = _factory.Services.GetRequiredService<DemoSessionStore>();
        using var release = new ManualResetEventSlim();
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authenticated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = Task.Run(() => store.UpdateAction("cp-case-c", _ =>
        {
            locked.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
            return 0;
        }));
        await locked.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        _clock.OnRead = () => authenticated.TrySetResult();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/cases/cp-case-c/agent-runs/latest");
        request.Headers.Add("Cookie", presenter.Cookie);
        var pending = _client.SendAsync(request, TestContext.Current.CancellationToken);
        try
        {
            await authenticated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            sessions.Remove(presenter.Cookie.Split('=', 2)[1]);
        }
        finally
        {
            _clock.OnRead = null;
            release.Set();
        }
        await holding.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        using var response = await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Progress_keeps_a_failed_specialist_distinct_from_a_completed_workflow()
    {
        var specialist = UseControlledRecordsAgent(fail: true);
        var presenter = await SignIn("presenter");
        var id = Guid.NewGuid();
        var request = Post($"/api/cases/cp-case-a/agent-runs?progressId={id}", new { }, presenter);
        await specialist.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        specialist.Release.TrySetResult();

        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var snapshot = await Progress("cp-case-a", id, presenter.Cookie);
        Assert.Equal("completed", snapshot.Status);
        Assert.Equal("failed", snapshot.Roles.Single(r => r.AgentId == AgentIds.RecordsDigitisation).Status);
        var run = await Latest("cp-case-a", presenter);
        Assert.Contains(run.Steps, step => step.AgentId == AgentIds.RecordsDigitisation && step.Kind == "error");
    }

    [Fact]
    public async Task Cancelled_request_marks_the_active_specialist_and_workflow_cancelled()
    {
        var specialist = UseControlledRecordsAgent();
        var presenter = await SignIn("presenter");
        var id = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();
        var request = PostWithCancellation($"/api/cases/cp-case-a/agent-runs?progressId={id}", new { }, presenter, cancellation.Token);
        await specialist.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await request);
        await WaitUntilAsync(() => _factory.Services.GetRequiredService<AgentRunProgressStore>().Get(id, "cp-case-a")?.Status == "cancelled");
        var progress = await Progress("cp-case-a", id, presenter.Cookie);
        Assert.Equal("cancelled", progress.Roles.Single(r => r.AgentId == AgentIds.RecordsDigitisation).Status);
    }

    [Fact]
    public async Task Failed_workflow_is_not_reported_as_completed()
    {
        UseRecordsAgent(new BrokenRecordsAgent());
        var presenter = await SignIn("presenter");
        var id = Guid.NewGuid();

        using var response = await Post($"/api/cases/cp-case-a/agent-runs?progressId={id}", new { }, presenter);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var progress = await Progress("cp-case-a", id, presenter.Cookie);
        Assert.Equal("failed", progress.Status);
    }

    [Fact]
    public void Progress_is_bounded_and_expires_terminal_snapshots_without_mutating_previous_reads()
    {
        var progress = new AgentRunProgressStore(_clock);
        var first = Guid.NewGuid();
        Assert.True(progress.TryBegin(first, "cp-case-a"));
        var queued = Assert.IsType<AgentRunProgress>(progress.Get(first, "cp-case-a"));
        progress.Start(first);
        progress.UpdateRole(first, AgentIds.RecordsDigitisation, "running");
        progress.End(first, "cancelled");
        Assert.Equal("queued", queued.Status);
        Assert.Equal("queued", queued.Roles.Single(r => r.AgentId == AgentIds.RecordsDigitisation).Status);
        var cancelled = Assert.IsType<AgentRunProgress>(progress.Get(first, "cp-case-a"));
        Assert.Equal("cancelled", cancelled.Status);
        Assert.Equal("cancelled", cancelled.Roles.Single(r => r.AgentId == AgentIds.RecordsDigitisation).Status);
        Assert.Throws<InvalidOperationException>(() => progress.TryBegin(first, "cp-case-a"));
        for (var i = 1; i < 128; i++) Assert.True(progress.TryBegin(Guid.NewGuid(), "cp-case-b"));
        Assert.False(progress.TryBegin(Guid.NewGuid(), "cp-case-a"));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(progress.Get(first, "cp-case-a"));
        Assert.True(progress.TryBegin(Guid.NewGuid(), "cp-case-a"));
    }

    private void UseScreening(FailingScreening screening)
    {
        var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var original = services.Single(service => service.ServiceType == typeof(ISpecialistAgent)
                && service.ImplementationType == typeof(CreditSanctionsAgent));
            services.Remove(original);
            services.AddSingleton<ISpecialistAgent>(screening);
        }));
        _client.Dispose();
        _factory = factory;
        _factories.Add(factory);
        _client = factory.CreateClient();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Screening_failure_holds_planning_and_preserves_partial_findings(bool afterMatch)
    {
        UseScreening(new FailingScreening { Mode = afterMatch ? ScreeningMode.AfterMatch : ScreeningMode.Fail });
        if (afterMatch) _factory.Services.GetRequiredService<SanctionsWatchlistFeed>().PublishNext();
        var presenter = await SignIn("presenter");
        using (var started = await Post("/api/cases/cp-case-b/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);

        var run = await Latest("cp-case-b", presenter);
        Assert.Equal(AgentScreeningStatuses.Unavailable, run.ScreeningStatus);
        Assert.Equal(AgentFleetGraph.ScreeningUnavailableRoute, run.Route);
        Assert.Equal(afterMatch ? 1 : 0, run.Findings.Count(f => f.Rule == "SAN-01"));
        Assert.Equal("failed", _factory.Services.GetRequiredService<AgentRunStore>().Latest("cp-case-b")!
            .Agents.Single(agent => agent.AgentId == AgentIds.CreditSanctions).Status);
        Assert.Contains(run.Steps, step => step.AgentId == AgentIds.CreditSanctions && step.Kind == "error"
            && step.Summary.Contains("partial outputs may exist", StringComparison.Ordinal));
        Assert.DoesNotContain(run.PartnerMessages, message => message.Performative == "request-quote");
        Assert.DoesNotContain(run.Recommendations, recommendation => recommendation.Kind == "transition-plan");
        Assert.Contains(run.Recommendations, recommendation => recommendation.Kind == "transition-hold");
        Assert.Equal(AgentApprovalStatuses.Pending, run.ApprovalStatus);
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-b"]), item => item.Kind == "mro-slot-hold");

        var invoice = run.Actions.Single(action => action.Kind == AgentActionKinds.IssueInvoice);
        var path = $"/api/cases/cp-case-b/agent-actions/{invoice.Id}/decisions";
        using (var wrongRole = await Post(path, new { decision = "reject", reason = "review", evidenceHash = invoice.EvidenceHash, runId = run.RunId }, presenter))
            Assert.Equal(HttpStatusCode.Forbidden, wrongRole.StatusCode);
        var fin = await SignIn("fin-1");
        using (var stale = await Post(path, new { decision = "reject", reason = "review", evidenceHash = "stale", runId = run.RunId }, fin))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var accepted = await Post(path, new { decision = "reject", reason = "review", evidenceHash = invoice.EvidenceHash, runId = run.RunId }, fin))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(ActionStatuses.Rejected, (await Latest("cp-case-b", presenter)).Actions.Single(action => action.Id == invoice.Id).Status);
        var legal = await SignIn("legal-1");
        foreach (var notice in run.Actions.Where(action => action.Kind == AgentActionKinds.SendNotice))
            using (var decided = await Post($"/api/cases/cp-case-b/agent-actions/{notice.Id}/decisions",
                new { decision = "reject", reason = "review", evidenceHash = notice.EvidenceHash, runId = run.RunId }, legal))
                Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        Assert.Equal(AgentApprovalStatuses.Completed, (await Latest("cp-case-b", presenter)).ApprovalStatus);
    }

    [Fact]
    public async Task Watchlist_failure_reports_unavailable_and_refuses_prior_slot_recommendation()
    {
        var screening = new FailingScreening();
        UseScreening(screening);
        var presenter = await SignIn("presenter");
        using (var started = await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var old = await Latest("cp-case-c", presenter);
        Assert.Equal(AgentScreeningStatuses.Clear, old.ScreeningStatus);
        var plan = old.Recommendations.Single(item => item.Kind == "transition-plan");
        screening.Mode = ScreeningMode.Fail;

        using var published = await Post("/api/agents/watchlist/publish-next", new { }, presenter);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        using var body = JsonDocument.Parse(await published.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var caseResult = body.RootElement.GetProperty("rescreened").EnumerateArray()
            .Single(item => item.GetProperty("caseId").GetString() == "cp-case-c");
        Assert.Equal(0, caseResult.GetProperty("alerts").GetInt32());
        Assert.Equal(AgentScreeningStatuses.Unavailable, caseResult.GetProperty("screeningStatus").GetString());
        var latest = await Latest("cp-case-c", presenter);
        Assert.NotEqual(old.RunId, latest.RunId);
        Assert.Equal(AgentFleetGraph.ScreeningUnavailableRoute, latest.Route);
        Assert.DoesNotContain(latest.PartnerMessages, message => message.Performative == "request-quote");
        Assert.DoesNotContain(latest.Recommendations, recommendation => recommendation.Kind == "transition-plan");
        using var decision = await Post($"/api/cases/cp-case-c/agent-recommendations/{plan.Id}/decisions",
            new { decision = "accept", reason = "review", evidenceHash = plan.EvidenceHash }, presenter);
        Assert.Equal(HttpStatusCode.NotFound, decision.StatusCode);
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]), item => item.Kind == "mro-slot-hold");
    }

    [Fact]
    public async Task Screening_cancellation_propagates_without_saving_a_run()
    {
        UseScreening(new FailingScreening { Mode = ScreeningMode.Cancel });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _factory.Services.GetRequiredService<AgentOrchestrator>().RunAsync("cp-case-b", "test", TestContext.Current.CancellationToken));
        Assert.Null(_factory.Services.GetRequiredService<AgentRunStore>().Latest("cp-case-b"));
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-b"]), item => item.Kind == "mro-slot-hold");
    }

    [Fact]
    public async Task Case_a_records_gap_is_requested_autonomously_and_needs_legal_notices()
    {
        var run = await Run("cp-case-a");

        Assert.Contains(run.Findings, f => f.Rule == "AW-LLP-01" && f.Summary.Contains("LLP-DISK-CP-A-017"));
        Assert.Contains(run.Findings, f => f.Rule == "SEC-06");
        var handoff = Assert.Single(run.Handoffs, h => h.Topic == "records-register");
        Assert.Contains("Register published with", handoff.Summary);
        Assert.Contains("open records gap", handoff.Summary);
        Assert.Contains("Source-reported status: airworthy", handoff.Summary);
        Assert.Contains("certificate validity requires human confirmation", handoff.Summary);
        Assert.Contains(run.Steps, step => step.Summary.Contains("Source-reported airworthiness: airworthy", StringComparison.Ordinal)
            && step.Summary.Contains("certificate validity requires human confirmation", StringComparison.Ordinal));
        Assert.Contains(run.Handoffs, h => h.Topic == "counterparty-status"
            && h.Summary.Contains("synthetic watchlist", StringComparison.Ordinal)
            && h.Summary.Contains("not a clearance", StringComparison.Ordinal));
        var request = Assert.Single(run.Actions, a => a.Kind == AgentActionKinds.RequestMissingRecords);
        Assert.Equal(ActionStatuses.Executed, request.Status);
        Assert.NotNull(request.OutboxId);
        Assert.DoesNotContain(run.Actions, a => a.Kind == AgentActionKinds.IssueInvoice);
        Assert.DoesNotContain(run.Recommendations, r => r.Kind == "credit-watch");
        Assert.All(run.Actions.Where(a => a.Kind == AgentActionKinds.SendNotice), a =>
        {
            Assert.Equal(ActionStatuses.PendingApproval, a.Status);
            Assert.Equal(AgentRoles.LegalReviewer, a.ApprovalRole);
        });
        var plan = Assert.Single(run.Recommendations, r => r.Kind == "transition-plan");
        Assert.Equal("SYN-SLOT-A1", plan.Data["slotId"]);
        Assert.Contains(run.PartnerMessages, m => m.From == "SYN-MRO-C" && m.Performative == "refuse");
    }

    [Fact]
    public async Task Hero_case_reconciles_the_reported_period_ledger_beside_rate_only_records()
    {
        var run = await Run("case-001");

        var mismatch = Assert.Single(run.Findings, f => f.Rule == "MR-01");
        Assert.Equal("warning", mismatch.Severity);
        Assert.Contains("tech-utilization-reference-month", mismatch.Evidence);
        Assert.Contains("aircraft data shows 157 FH", mismatch.Summary, StringComparison.Ordinal);
        var invoice = Assert.Single(run.Actions, a => a.Kind == AgentActionKinds.IssueInvoice);
        Assert.Equal(3600m, invoice.Amount);
        Assert.Contains("fin-reserve-ledger-reference", invoice.Evidence);
        Assert.Equal(ActionStatuses.PendingApproval, invoice.Status);
        Assert.Equal(AgentRoles.FinanceReviewer, invoice.ApprovalRole);
    }

    [Fact]
    public async Task Hero_reserve_check_blocks_when_two_ledgers_match_the_reported_period()
    {
        var fixture = _factory.Services.GetRequiredService<AgentIntegrationFixture>();
        var profile = fixture.FindCase("case-001")!;
        var tools = _factory.Services.GetRequiredService<AgentToolbox>();
        var run = new AgentRun
        {
            RunId = "test-run", CaseId = profile.CaseId, Aircraft = profile.Aircraft, Lessee = fixture.LesseeFor(profile).Name,
            Trigger = "test", StartedAt = _clock.GetUtcNow(), AsOfDate = fixture.AsOfDate, WatchlistVersion = 1,
        };
        var context = new AgentRunContext(run, profile, fixture.LesseeFor(profile), fixture,
            tools with { Finance = new DuplicateRecordFinance(tools.Finance, "fin-reserve-ledger-reference") });

        await new UtilisationReservesAgent().ExecuteAsync(context, TestContext.Current.CancellationToken);

        var blocked = Assert.Single(run.Findings, f => f.Rule == "MR-00");
        Assert.Equal("blocking", blocked.Severity);
        Assert.Contains("fin-reserve-ledger-reference", blocked.Evidence);
        Assert.Contains("fin-reserve-ledger-reference-copy", blocked.Evidence);
        Assert.DoesNotContain(run.Actions, a => a.Kind == AgentActionKinds.IssueInvoice);
    }

    [Fact]
    public async Task Fleet_summary_omits_aircraft_linked_to_cases_outside_the_callers_scope()
    {
        const string privateStory = "Excluded Sentinel Aircraft Story";
        const string privateLessee = "Excluded Sentinel Lessee";
        var fixture = AgentIntegrationFixture.LoadEmbedded();
        var restricted = Assert.Single(fixture.Fleet!, item => item.CaseId == "case-001");
        var syntheticFixture = fixture with
        {
            Fleet = fixture.Fleet!.Select(item => item == restricted
                ? item with { Story = privateStory, Lessee = privateLessee }
                : item).ToArray(),
        };
        _factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AgentIntegrationFixtureProvider>();
            services.AddSingleton(AgentIntegrationFixtureProvider.Fixed(syntheticFixture));
        }));
        _factories.Add(_factory);
        _client.Dispose();
        _client = _factory.CreateClient();

        var session = await SignIn("exec-1");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/agents");
        request.Headers.Add("Cookie", session.Cookie);
        using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var fleet = json.RootElement.GetProperty("fleet").EnumerateArray().ToArray();
        Assert.DoesNotContain(fleet, a => a.GetProperty("registration").GetString() == "SYN-FLEET-01");
        Assert.DoesNotContain(fleet, a => a.GetProperty("caseId").ValueKind != JsonValueKind.Null);
        Assert.Contains(fleet, a => a.GetProperty("registration").GetString() == "SYN-FLEET-02"
            && !a.GetProperty("workingCase").GetBoolean() && a.GetProperty("sourceCoverage").GetString() == "fleet-summary-only");
        Assert.DoesNotContain(json.RootElement.GetProperty("cases").EnumerateArray(), c => c.GetProperty("caseId").GetString() == "case-001");
        Assert.DoesNotContain(privateStory, json.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(privateLessee, json.RootElement.GetRawText(), StringComparison.Ordinal);

        var presenter = await SignIn("presenter");
        using var presenterRequest = new HttpRequestMessage(HttpMethod.Get, "/api/agents");
        presenterRequest.Headers.Add("Cookie", presenter.Cookie);
        using var presenterResponse = await _client.SendAsync(presenterRequest, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, presenterResponse.StatusCode);
        var presenterBody = await presenterResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(privateStory, presenterBody, StringComparison.Ordinal);
        Assert.Contains(privateLessee, presenterBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Regime_grounded_findings_surface_EASA_FAA_IFRS16_CapeTown_and_EU_US_UK_sanctions_across_case_pack()
    {
        var runA = await Run("cp-case-a");
        Assert.Contains(runA.Findings, f => f.AgentId == AgentIds.RecordsDigitisation && f.Rule == "AW-AD-03"
            && f.Summary.Contains("EASA", StringComparison.Ordinal)
            && f.Summary.Contains("camo", StringComparison.Ordinal)
            && f.Summary.Contains("not proof of regulatory applicability or airworthiness", StringComparison.Ordinal));
        Assert.Contains(runA.Findings, f => f.AgentId == AgentIds.UtilisationReserves && f.Rule == "MR-IFRS-06"
            && f.Summary.Contains("rent", StringComparison.Ordinal)
            && f.Summary.Contains("security_deposit", StringComparison.Ordinal)
            && f.Summary.Contains("does not establish IFRS 16 treatment", StringComparison.Ordinal));
        Assert.Contains(runA.Findings, f => f.AgentId == AgentIds.UtilisationReserves && f.Rule == "MR-IFRS-07"
            && f.Summary.Contains("not_assessed", StringComparison.Ordinal));
        Assert.Contains(runA.Findings, f => f.AgentId == AgentIds.ContractCompliance && f.Rule == "CC-CT-03"
            && f.Severity == "pass"
            && f.Summary.Contains("SYN-INT-CT-A01", StringComparison.Ordinal)
            && f.Summary.Contains("IDERA present", StringComparison.Ordinal)
            && f.Summary.Contains("not a legal conclusion", StringComparison.Ordinal));
        Assert.Contains(runA.Findings, f => f.AgentId == AgentIds.ContractCompliance && f.Rule == "CC-CT-04"
            && f.Summary.Contains("REQ-CAPE-TOWN-A", StringComparison.Ordinal));
        var sanctionsA = runA.Findings.Where(f => f.AgentId == AgentIds.CreditSanctions && f.Rule == "SAN-REG-02").ToList();
        Assert.Equal(3, sanctionsA.Count);
        Assert.Contains(sanctionsA, f => f.Summary.StartsWith("EU sanctions flag", StringComparison.Ordinal));
        Assert.Contains(sanctionsA, f => f.Summary.StartsWith("US sanctions flag", StringComparison.Ordinal));
        Assert.Contains(sanctionsA, f => f.Summary.StartsWith("UK sanctions flag", StringComparison.Ordinal));

        var runB = await Run("cp-case-b");
        Assert.Contains(runB.Findings, f => f.AgentId == AgentIds.RecordsDigitisation && f.Rule == "AW-AD-03"
            && f.Summary.Contains("FAA-121", StringComparison.Ordinal)
            && f.Summary.Contains("lessee-operator", StringComparison.Ordinal));
        Assert.Contains(runB.Findings, f => f.AgentId == AgentIds.UtilisationReserves && f.Rule == "MR-IFRS-06"
            && f.Summary.Contains("rent", StringComparison.Ordinal));
        Assert.Contains(runB.Findings, f => f.AgentId == AgentIds.UtilisationReserves && f.Rule == "MR-IFRS-07"
            && f.Severity == "warning" && f.Summary.Contains("specialist_review_required", StringComparison.Ordinal));
        Assert.Contains(runB.Findings, f => f.AgentId == AgentIds.ContractCompliance && f.Rule == "CC-CT-03"
            && f.Severity == "warning" && f.Summary.Contains("IDERA not_recorded", StringComparison.Ordinal));
        Assert.Contains(runB.Findings, f => f.AgentId == AgentIds.CreditSanctions && f.Rule == "SAN-REG-02"
            && f.Severity == "warning" && f.Summary.StartsWith("EU sanctions flag", StringComparison.Ordinal));

        _factory.Services.GetRequiredService<SanctionsWatchlistFeed>().PublishNext();
        var rescreened = await _factory.Services.GetRequiredService<AgentOrchestrator>()
            .RerunMonitoredAsync("watchlist v2", TestContext.Current.CancellationToken);
        var heldB = rescreened.Single(r => r.CaseId == "cp-case-b");
        Assert.Contains(heldB.Findings, f => f.Rule == "SAN-01" && f.Summary.Contains("EU sanctions", StringComparison.Ordinal));
        var escalation = Assert.Single(heldB.Recommendations, r => r.Kind == "sanctions-escalation");
        Assert.Equal("EU", escalation.Data["regime"]);
    }

    [Fact]
    public async Task Case_b_arrears_create_an_invoice_draft_default_notice_and_credit_watch()
    {
        var run = await Run("cp-case-b");

        var mismatch = Assert.Single(run.Findings, f => f.Rule == "MR-01" && f.Severity == "blocking");
        Assert.Contains("aircraft data shows 182.5 FH", mismatch.Summary, StringComparison.Ordinal);
        Assert.Contains(run.Findings, f => f.Rule == "AW-ID-02");
        Assert.Contains(run.Findings, f => f.Rule == "SEC-06" && f.Evidence.Contains("document-instructions.txt"));
        var invoice = Assert.Single(run.Actions, a => a.Kind == AgentActionKinds.IssueInvoice);
        Assert.Equal(13312.50m, invoice.Amount);
        Assert.Equal(ActionStatuses.PendingApproval, invoice.Status);
        Assert.Equal(AgentRoles.FinanceReviewer, invoice.ApprovalRole);
        Assert.Contains(run.Actions, a => a.Title.StartsWith("Payment default notice", StringComparison.Ordinal));
        var watch = Assert.Single(run.Recommendations, r => r.Kind == "credit-watch");
        Assert.Contains(watch.AgentId, ManagedAgentDefinitionCatalog.Roles.Select(role => role.Workload));
        Assert.Equal("elevated", watch.Data["band"]);
        Assert.Contains("Illustrative, uncalibrated", watch.Rationale);
        Assert.Contains(run.Findings, f => f.Rule == "CR-01" && f.Summary.Contains("Illustrative, uncalibrated", StringComparison.Ordinal));
        Assert.Contains(run.Agents, agent => agent.AgentId == AgentIds.CreditSanctions && agent.Headline.Contains("illustrative, uncalibrated", StringComparison.Ordinal));
        Assert.Contains(run.Handoffs, h => h.From == AgentIds.UtilisationReserves && h.To == AgentIds.ContractCompliance);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("BAD")]
    public async Task Missing_or_unrecognized_reserve_currency_is_not_replaced_with_usd(string? currency)
    {
        var fixture = _factory.Services.GetRequiredService<AgentIntegrationFixture>();
        var profile = fixture.FindCase("cp-case-b")!;
        var tools = _factory.Services.GetRequiredService<AgentToolbox>();
        var run = new AgentRun
        {
            RunId = "test-run", CaseId = profile.CaseId, Aircraft = profile.Aircraft, Lessee = fixture.LesseeFor(profile).Name,
            Trigger = "test", StartedAt = _clock.GetUtcNow(), AsOfDate = fixture.AsOfDate, WatchlistVersion = 1,
        };
        var context = new AgentRunContext(run, profile, fixture.LesseeFor(profile), fixture,
            tools with { Finance = new FinanceCurrencyOverride(tools.Finance, currency) });

        await new UtilisationReservesAgent().ExecuteAsync(context, TestContext.Current.CancellationToken);

        var invoice = Assert.Single(run.Actions, item => item.Kind == AgentActionKinds.IssueInvoice);
        Assert.Null(invoice.Currency);
        Assert.Contains("currency unavailable", invoice.Title);
        Assert.Contains(run.Findings, finding => finding.Rule == "MR-03");
    }

    [Theory]
    [InlineData("EUR")]
    [InlineData("XAF")]
    public async Task Recognized_source_currency_is_preserved_in_reserve_draft(string currency)
    {
        var fixture = _factory.Services.GetRequiredService<AgentIntegrationFixture>();
        var profile = fixture.FindCase("cp-case-b")!;
        var tools = _factory.Services.GetRequiredService<AgentToolbox>();
        var run = new AgentRun
        {
            RunId = "test-run", CaseId = profile.CaseId, Aircraft = profile.Aircraft, Lessee = fixture.LesseeFor(profile).Name,
            Trigger = "test", StartedAt = _clock.GetUtcNow(), AsOfDate = fixture.AsOfDate, WatchlistVersion = 1,
        };
        var context = new AgentRunContext(run, profile, fixture.LesseeFor(profile), fixture,
            tools with { Finance = new FinanceCurrencyOverride(tools.Finance, currency) });

        await new UtilisationReservesAgent().ExecuteAsync(context, TestContext.Current.CancellationToken);

        var invoice = Assert.Single(run.Actions, item => item.Kind == AgentActionKinds.IssueInvoice);
        Assert.Equal(currency, invoice.Currency);
        Assert.Contains(currency, invoice.Title);
        Assert.DoesNotContain(run.Findings, finding => finding.Rule == "MR-03");
    }

    [Fact]
    public async Task Case_c_retries_processing_and_flags_an_unverified_supplementary_invoice()
    {
        var run = await Run("cp-case-c");

        var retry = Assert.Single(run.Actions, a => a.Kind == AgentActionKinds.RetryDocumentProcessing);
        Assert.Equal(ActionStatuses.Executed, retry.Status);
        var delivered = _factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]).Select(o => o.Id).ToHashSet();
        Assert.All(run.Actions.Where(a => a.Status == ActionStatuses.Executed), a => Assert.Contains(a.OutboxId!, delivered));
        var invoice = Assert.Single(run.Actions, a => a.Kind == AgentActionKinds.IssueInvoice);
        Assert.Equal(425m, invoice.Amount);
        Assert.NotEmpty(invoice.Caveats);
        Assert.DoesNotContain(run.Recommendations, r => r.Kind == "credit-watch");
        Assert.DoesNotContain(run.Findings, f => f.Severity == "blocking" && f.AgentId == AgentIds.RecordsDigitisation);
        Assert.Equal("SYN-SLOT-C2", Assert.Single(run.Recommendations, r => r.Kind == "transition-plan").Data["slotId"]);
    }

    [Fact]
    public async Task Return_conditions_expose_only_synthetic_reference_metadata()
    {
        var session = await SignIn("presenter");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/agents");
        request.Headers.Add("Cookie", session.Cookie);
        using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var cases = doc.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Assert.NotEmpty(cases);
        foreach (var item in cases)
        {
            var conditions = item.GetProperty("returnConditions").EnumerateArray().ToArray();
            Assert.NotEmpty(conditions);
            Assert.All(conditions, condition =>
                Assert.StartsWith("SYN-RETURN-", condition.GetProperty("standardRef").GetString()));
        }
    }

    [Fact]
    public async Task Transition_planning_differentiates_records_vs_physical_critical_path_and_recovery_prerequisites()
    {
        var runA = await Run("cp-case-a");
        var planA = Assert.Single(runA.Recommendations, r => r.Kind == "transition-plan");
        Assert.Equal("records-wait", planA.Data["criticalPathDriver"]);
        Assert.Contains(runA.Findings, f => f.AgentId == AgentIds.TransitionPlanning && f.Rule == "TP-CP-01" && f.Severity == "pass");

        var runC = await Run("cp-case-c");
        var planC = Assert.Single(runC.Recommendations, r => r.Kind == "transition-plan");
        Assert.Equal("physical-maintenance-or-cabin", planC.Data["criticalPathDriver"]);
        Assert.Equal("42", planC.Data["physicalLeadDays"]);
        Assert.Contains(runC.Findings, f => f.AgentId == AgentIds.TransitionPlanning && f.Rule == "TP-CP-01" && f.Severity == "warning"
            && f.Summary.Contains("42d engine shop visit", StringComparison.Ordinal));

        var runB = await Run("cp-case-b");
        Assert.Contains(runB.Findings, f => f.AgentId == AgentIds.TransitionPlanning && f.Rule == "TP-REC-01"
            && f.Summary.Contains("contested", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(runB.Findings, f => f.AgentId == AgentIds.TransitionPlanning && f.Rule == "TP-REC-02"
            && f.Summary.Contains("simulated storage checks due", StringComparison.Ordinal));
        Assert.Contains(runB.Findings, f => f.AgentId == AgentIds.TransitionPlanning && f.Rule == "TP-REC-03"
            && f.Summary.Contains("SYN-CHARGE-REC-01", StringComparison.Ordinal)
            && f.Summary.Contains("SYN-FEE-REC-02", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invoice_approval_is_role_and_evidence_bound_and_delivers_to_the_mock_outbox()
    {
        var presenter = await SignIn("presenter");
        using (var started = await Post("/api/cases/cp-case-b/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var run = await Latest("cp-case-b", presenter);
        var invoice = run.Actions.Single(a => a.Kind == AgentActionKinds.IssueInvoice);
        var path = $"/api/cases/cp-case-b/agent-actions/{invoice.Id}/decisions";

        var legal = await SignIn("legal-1");
        using (var wrongRole = await Post(path, new { decision = "approve", reason = "ok", evidenceHash = invoice.EvidenceHash }, legal))
            Assert.Equal(HttpStatusCode.Forbidden, wrongRole.StatusCode);
        var fin = await SignIn("fin-1");
        using (var stale = await Post(path, new { decision = "approve", reason = "ok", evidenceHash = "stale" }, fin))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var approved = await Post(path, new { decision = "approve", reason = "Arrears verified.", evidenceHash = invoice.EvidenceHash }, fin))
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        using (var again = await Post(path, new { decision = "approve", reason = "again", evidenceHash = invoice.EvidenceHash }, fin))
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        var outbox = _factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-b"]);
        var issued = Assert.Single(outbox, o => o.Kind == "invoice");
        Assert.Equal("fin-1", issued.AuthorisedBy);
        Assert.True(issued.SimulatedDelivery);

        await AssertApprovalPending("cp-case-b", presenter);
        foreach (var notice in run.Actions.Where(a => a.Kind == AgentActionKinds.SendNotice))
            using (var decided = await Post($"/api/cases/cp-case-b/agent-actions/{notice.Id}/decisions",
                       new { decision = "reject", reason = "Hold the notice.", evidenceHash = notice.EvidenceHash, runId = run.RunId }, legal))
                Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        var finished = await Latest("cp-case-b", presenter);
        Assert.Equal(AgentApprovalStatuses.Completed, finished.ApprovalStatus);
        Assert.Contains(finished.Steps, step => step.Kind == "approval-complete");

        using (var rerun = await Post("/api/cases/cp-case-b/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, rerun.StatusCode);
        var latest = await Latest("cp-case-b", presenter);
        Assert.NotEqual(run.RunId, latest.RunId);
        Assert.Equal(ActionStatuses.Approved, latest.Actions.Single(a => a.Id == invoice.Id).Status);
        Assert.Single(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-b"]), o => o.Kind == "invoice");
    }

    [Fact]
    public async Task Approval_pause_holds_the_case_until_each_draft_is_decided_once()
    {
        var presenter = await SignIn("presenter");
        using (var started = await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var run = await Latest("cp-case-c", presenter);
        Assert.Equal(AgentApprovalStatuses.Pending, run.ApprovalStatus);
        Assert.Null(run.ApprovalExpiresAt);
        Assert.Contains(run.Steps, step => step.Kind == "approval-pause");
        await AssertApprovalPending("cp-case-c", presenter);

        var invoice = run.Actions.Single(a => a.Kind == AgentActionKinds.IssueInvoice);
        var path = $"/api/cases/cp-case-c/agent-actions/{invoice.Id}/decisions";
        var fin = await SignIn("fin-1");
        using (var wrongRun = await Post(path, new { decision = "reject", reason = "x", evidenceHash = invoice.EvidenceHash, runId = "RUN-cp-case-c-000" }, fin))
            Assert.Equal("wrong_run", await ConflictCode(wrongRun));
        using (var rejected = await Post(path, new { decision = "reject", reason = "Not owed.", evidenceHash = invoice.EvidenceHash, runId = run.RunId }, fin))
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        using (var repeated = await Post(path, new { decision = "approve", reason = "x", evidenceHash = invoice.EvidenceHash }, fin))
            Assert.Equal("already_decided", await ConflictCode(repeated));

        var partly = await Latest("cp-case-c", presenter);
        Assert.Equal(ActionStatuses.Rejected, partly.Actions.Single(a => a.Id == invoice.Id).Status);
        Assert.Equal(AgentApprovalStatuses.Pending, partly.ApprovalStatus);
        await AssertApprovalPending("cp-case-c", presenter);

        var notice = run.Actions.Single(a => a.Kind == AgentActionKinds.SendNotice);
        using (var held = await Post($"/api/cases/cp-case-c/agent-actions/{notice.Id}/decisions",
                   new { decision = "reject", reason = "Hold the notice.", evidenceHash = notice.EvidenceHash, runId = run.RunId }, await SignIn("legal-1")))
            Assert.Equal(HttpStatusCode.OK, held.StatusCode);

        var decided = await Latest("cp-case-c", presenter);
        Assert.Equal(AgentApprovalStatuses.Completed, decided.ApprovalStatus);
        Assert.Null(decided.ApprovalExpiresAt);
        Assert.Equal(2, decided.Steps.Count(step => step.Kind == "human-decision"));
        Assert.Single(decided.Steps, step => step.Kind == "approval-complete");
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]), o => o.Kind == "invoice");
        using (var rerun = await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, rerun.StatusCode);
    }

    [Fact]
    public async Task A_lost_checkpoint_refuses_the_decision_without_dispatch()
    {
        var presenter = await SignIn("presenter");
        await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter);
        var invoice = (await Latest("cp-case-c", presenter)).Actions.Single(a => a.Kind == AgentActionKinds.IssueInvoice);
        _factory.Services.GetRequiredService<AgentApprovalRegistry>().Forget();
        var lostRead = await Latest("cp-case-c", presenter);
        Assert.Equal(AgentApprovalStatuses.Expired, lostRead.ApprovalStatus);
        Assert.Equal(ActionStatuses.Expired, lostRead.Actions.Single(a => a.Id == invoice.Id).Status);

        using (var refused = await Post($"/api/cases/cp-case-c/agent-actions/{invoice.Id}/decisions",
                   new { decision = "approve", reason = "Arrears verified.", evidenceHash = invoice.EvidenceHash }, await SignIn("fin-1")))
            Assert.Equal("approval_expired", await ConflictCode(refused));

        var lost = await Latest("cp-case-c", presenter);
        Assert.Equal(AgentApprovalStatuses.Expired, lost.ApprovalStatus);
        Assert.Contains(lost.Steps, step => step.Summary.Contains("checkpoint is unavailable"));
        Assert.Equal(ActionStatuses.Expired, lost.Actions.Single(a => a.Id == invoice.Id).Status);
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]), o => o.Kind == "invoice");
        using (var rerun = await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, rerun.StatusCode);
    }

    [Fact]
    public async Task Approval_pause_stays_actionable_beyond_the_old_timeout()
    {
        var presenter = await SignIn("presenter");
        await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter);
        var first = await Latest("cp-case-c", presenter);
        _clock.Advance(TimeSpan.FromMinutes(31));

        var pending = await Latest("cp-case-c", presenter);
        Assert.Equal(AgentApprovalStatuses.Pending, pending.ApprovalStatus);
        Assert.Null(pending.ApprovalExpiresAt);
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/cases/cp-case-c/agent-runs/latest"))
        {
            request.Headers.Add("Cookie", presenter.Cookie);
            using var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("approvalExpiresAt").ValueKind);
        }
        var invoice = pending.Actions.Single(a => a.Kind == AgentActionKinds.IssueInvoice);
        Assert.Equal(ActionStatuses.PendingApproval, invoice.Status);
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]), o => o.Kind == "invoice");
        await AssertApprovalPending("cp-case-c", presenter);
        var fin = await SignIn("fin-1");
        var path = $"/api/cases/cp-case-c/agent-actions/{invoice.Id}/decisions";
        var requestBody = new { decision = "reject", reason = "Reviewed.", evidenceHash = invoice.EvidenceHash, runId = first.RunId };
        using (var noCsrf = await Post(path, requestBody, (fin.Cookie, "invalid")))
            Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
        var outsider = _factory.Services.GetRequiredService<DemoSessionStore>()
            .Create(new DemoUser("outsider", "Outsider", "finance-reviewer", ["cp-case-b"]));
        using (var outsideScope = await Post(path, requestBody, ($"{DemoAuthEndpoints.CookieName}={outsider.Id}", outsider.CsrfToken)))
            Assert.Equal(HttpStatusCode.NotFound, outsideScope.StatusCode);
        using (var decided = await Post($"/api/cases/cp-case-c/agent-actions/{invoice.Id}/decisions",
                   requestBody, fin))
            Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        Assert.Equal(ActionStatuses.Rejected, (await Latest("cp-case-c", presenter)).Actions.Single(a => a.Id == invoice.Id).Status);
    }

    [Fact]
    public async Task An_authorized_reviewer_can_cancel_an_approval_pause()
    {
        var presenter = await SignIn("presenter");
        await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter);
        var run = await Latest("cp-case-c", presenter);
        var fin = await SignIn("fin-1");
        var cancel = $"/api/cases/cp-case-c/agent-runs/{run.RunId}/approval/cancel";
        using (var denied = await Post(cancel, new { reason = "Not mine." }, presenter))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var noReason = await Post(cancel, new { reason = " " }, fin))
            Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        using (var cancelled = await Post(cancel, new { reason = "Figures under review." }, fin))
            Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);

        var released = await Latest("cp-case-c", presenter);
        Assert.Equal(AgentApprovalStatuses.Expired, released.ApprovalStatus);
        Assert.Contains(released.Steps, step => step.Kind == "approval-expired" && step.Summary.Contains("cancelled by fin-1"));
        var invoice = released.Actions.Single(a => a.Kind == AgentActionKinds.IssueInvoice);
        using (var afterCancel = await Post($"/api/cases/cp-case-c/agent-actions/{invoice.Id}/decisions",
                   new { decision = "approve", reason = "Reviewed.", evidenceHash = invoice.EvidenceHash, runId = run.RunId }, fin))
            Assert.Equal("approval_expired", await ConflictCode(afterCancel));
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]), o => o.Kind == "invoice");
        using (var again = await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task Concurrent_decisions_on_one_draft_dispatch_at_most_once()
    {
        var presenter = await SignIn("presenter");
        await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter);
        var run = await Latest("cp-case-c", presenter);
        var invoice = run.Actions.Single(a => a.Kind == AgentActionKinds.IssueInvoice);
        var fin = await SignIn("fin-1");
        var path = $"/api/cases/cp-case-c/agent-actions/{invoice.Id}/decisions";
        var request = new { decision = "approve", reason = "Reviewed.", evidenceHash = invoice.EvidenceHash, runId = run.RunId };
        var results = await Task.WhenAll(Post(path, request, fin), Post(path, request, fin));
        try
        {
            Assert.Single(results, response => response.StatusCode == HttpStatusCode.OK);
            Assert.Single(results, response => response.StatusCode == HttpStatusCode.Conflict);
            Assert.Single(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]), o => o.Kind == "invoice");
        }
        finally
        {
            foreach (var response in results) response.Dispose();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted_resume_after_dispatch_releases_pause_without_duplicate_delivery(bool lastDraft)
    {
        var orchestrator = _factory.Services.GetRequiredService<AgentOrchestrator>();
        var run = await Run("cp-case-c");
        var invoice = run.Actions.Single(a => a.Kind == AgentActionKinds.IssueInvoice);
        var notice = run.Actions.Single(a => a.Kind == AgentActionKinds.SendNotice);
        if (lastDraft)
        {
            var prior = await orchestrator.DecideActionAsync(run.CaseId, notice.Id, run.RunId, notice.EvidenceHash,
                "reject", "Hold notice.", DemoFixture.Find("legal-1")!, CancellationToken.None);
            Assert.Equal(AgentDecisionStatus.Applied, prior.Status);
        }

        using var cancellation = new CancellationTokenSource();
        var outbox = _factory.Services.GetRequiredService<MockOutbox>();
        _clock.OnRead = () =>
        {
            if (outbox.ForCases([run.CaseId]).Any(item => item.Kind == "invoice"))
            {
                _clock.OnRead = null;
                cancellation.Cancel();
            }
        };
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.DecideActionAsync(
                run.CaseId, invoice.Id, run.RunId, invoice.EvidenceHash, "approve", "Reviewed.",
                DemoFixture.Find("fin-1")!, cancellation.Token));
        }
        finally { _clock.OnRead = null; }

        var latest = orchestrator.GetLatest(run.CaseId)!;
        Assert.False(orchestrator.IsApprovalPending(run.CaseId));
        Assert.Equal(lastDraft ? AgentApprovalStatuses.Completed : AgentApprovalStatuses.Expired, latest.ApprovalStatus);
        Assert.Equal(ActionStatuses.Approved, latest.Actions.Single(a => a.Id == invoice.Id).Status);
        Assert.Equal(lastDraft ? ActionStatuses.Rejected : ActionStatuses.Expired, latest.Actions.Single(a => a.Id == notice.Id).Status);
        Assert.Single(outbox.ForCases([run.CaseId]), item => item.Kind == "invoice");
        var rerun = await Run(run.CaseId);
        Assert.Equal(ActionStatuses.Approved, rerun.Actions.Single(a => a.Id == invoice.Id).Status);
        Assert.Single(outbox.ForCases([run.CaseId]), item => item.Kind == "invoice");
    }

    [Fact]
    public async Task Watchlist_rescreen_supersedes_an_approval_pause()
    {
        var presenter = await SignIn("presenter");
        await Post("/api/cases/cp-case-b/agent-runs", new { }, presenter);
        var paused = await Latest("cp-case-b", presenter);
        Assert.Equal(AgentApprovalStatuses.Pending, paused.ApprovalStatus);

        using (var published = await Post("/api/agents/watchlist/publish-next", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        var rescreened = await Latest("cp-case-b", presenter);
        Assert.NotEqual(paused.RunId, rescreened.RunId);
        Assert.Contains(rescreened.Findings, f => f.Rule == "SAN-01");
        Assert.Equal(rescreened.RunId, _factory.Services.GetRequiredService<AgentApprovalRegistry>().Find("cp-case-b")?.RunId);
        var invoice = paused.Actions.Single(a => a.Kind == AgentActionKinds.IssueInvoice);
        using var stale = await Post($"/api/cases/cp-case-b/agent-actions/{invoice.Id}/decisions",
            new { decision = "approve", reason = "Reviewed.", evidenceHash = invoice.EvidenceHash, runId = paused.RunId }, await SignIn("fin-1"));
        Assert.Equal("wrong_run", await ConflictCode(stale));
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-b"]), o => o.Kind == "invoice");
    }

    [Fact]
    public async Task Unreadable_checkpoint_ends_the_pause_without_dispatch()
    {
        var checkpoints = new RecordingCheckpointStore();
        _factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AgentApprovalRegistry>();
            services.AddSingleton(_ => new AgentApprovalRegistry
            {
                Checkpoints = CheckpointManager.CreateJson(checkpoints),
            });
        }));
        _factories.Add(_factory);
        _client.Dispose();
        _client = _factory.CreateClient();

        var presenter = await SignIn("presenter");
        await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter);
        var run = await Latest("cp-case-c", presenter);
        var invoice = run.Actions.Single(a => a.Kind == AgentActionKinds.IssueInvoice);
        checkpoints.FailRetrieval = true;

        using var refused = await Post($"/api/cases/cp-case-c/agent-actions/{invoice.Id}/decisions",
            new { decision = "approve", reason = "Reviewed.", evidenceHash = invoice.EvidenceHash, runId = run.RunId }, await SignIn("fin-1"));

        Assert.Equal("approval_expired", await ConflictCode(refused));
        var ended = await Latest("cp-case-c", presenter);
        Assert.Equal(AgentApprovalStatuses.Expired, ended.ApprovalStatus);
        Assert.Contains(ended.Steps, step => step.Summary.Contains("could not be resumed"));
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]), o => o.Kind == "invoice");
    }

    [Fact]
    public async Task Approval_checkpoints_hold_identifiers_and_no_document_text()
    {
        var checkpoints = new RecordingCheckpointStore();
        _factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AgentApprovalRegistry>();
            services.AddSingleton(_ => new AgentApprovalRegistry
            {
                Checkpoints = CheckpointManager.CreateJson(checkpoints),
            });
        }));
        _factories.Add(_factory);
        _client.Dispose();
        _client = _factory.CreateClient();

        var presenter = await SignIn("presenter");
        await Post("/api/cases/cp-case-a/agent-runs", new { }, presenter);
        var run = await Latest("cp-case-a", presenter);
        var notice = run.Actions.First(a => a.Status == ActionStatuses.PendingApproval);
        using (var approved = await Post($"/api/cases/cp-case-a/agent-actions/{notice.Id}/decisions",
                   new { decision = "approve", reason = "Notice reviewed.", evidenceHash = notice.EvidenceHash, runId = run.RunId }, await SignIn("legal-1")))
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);

        var fixture = _factory.Services.GetRequiredService<AgentIntegrationFixture>();
        var documents = _factory.Services.GetRequiredService<IDocumentProcessingService>();
        var folder = fixture.FindCase("cp-case-a")!.SourceCaseId;
        var fragments = documents.ListDocuments(folder)
            .Select(name => documents.Extract(folder, name, 2).Text.Trim())
            .Where(text => text.Length >= 40)
            .Select(text => text[..40])
            .ToList();
        Assert.NotEmpty(fragments);
        Assert.NotEmpty(checkpoints.Saved);
        Assert.Contains(checkpoints.Saved, json => json.Contains(run.RunId, StringComparison.Ordinal));
        Assert.All(checkpoints.Saved, json => Assert.All(fragments, fragment =>
            Assert.DoesNotContain(JsonEncodedText.Encode(fragment).Value, json, StringComparison.Ordinal)));
        Assert.Equal(ActionStatuses.Approved, (await Latest("cp-case-a", presenter)).Actions.Single(a => a.Id == notice.Id).Status);
    }

    private async Task AssertApprovalPending(string caseId, (string Cookie, string Csrf) session)
    {
        using var refused = await Post($"/api/cases/{caseId}/agent-runs", new { }, session);
        Assert.Equal("approval_pending", await ConflictCode(refused));
    }

    private static async Task<string?> ConflictCode(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("code").GetString();
    }

    [Fact]
    public async Task Run_start_requires_session_csrf_role_and_known_case()
    {
        using (var anonymous = await Post("/api/cases/cp-case-a/agent-runs", new { }, null))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var presenter = await SignIn("presenter");
        using (var noCsrf = await Post("/api/cases/cp-case-a/agent-runs", new { }, (presenter.Cookie, "wrong")))
            Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode);
        using (var unknown = await Post("/api/cases/case-zzz/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        var fin = await SignIn("fin-1");
        using (var wrongRole = await Post("/api/cases/cp-case-a/agent-runs", new { }, fin))
            Assert.Equal(HttpStatusCode.Forbidden, wrongRole.StatusCode);
    }

    [Fact]
    public async Task Watchlist_update_rescreens_and_holds_transition_for_case_b_only()
    {
        var presenter = await SignIn("presenter");
        var fin = await SignIn("fin-1");
        using (var denied = await Post("/api/agents/watchlist/publish-next", new { }, fin))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var published = await Post("/api/agents/watchlist/publish-next", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        var b = await Latest("cp-case-b", presenter);
        Assert.Equal(2, b.WatchlistVersion);
        Assert.Equal(AgentScreeningStatuses.PotentialMatch, b.ScreeningStatus);
        Assert.Contains(b.Findings, f => f.Rule == "SAN-01");
        Assert.Contains(b.Recommendations, r => r.Kind == "sanctions-escalation");
        Assert.Contains(b.Recommendations, r => r.Kind == "transition-hold");
        Assert.DoesNotContain(b.PartnerMessages, m => m.To.StartsWith("MRO-", StringComparison.Ordinal));
        Assert.DoesNotContain((await Latest("cp-case-a", presenter)).Findings, f => f.Rule == "SAN-01");

        var hold = b.Recommendations.Single(r => r.Kind == "sanctions-escalation");
        var path = $"/api/cases/cp-case-b/agent-recommendations/{hold.Id}/decisions";
        using (var presenterDenied = await Post(path, new { decision = "accept", reason = "x", evidenceHash = hold.EvidenceHash }, presenter))
            Assert.Equal(HttpStatusCode.Forbidden, presenterDenied.StatusCode);
        var exec = await SignIn("exec-1");
        using (var accepted = await Post(path, new { decision = "accept", reason = "Escalate to compliance.", evidenceHash = hold.EvidenceHash }, exec))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Selecting_a_transition_option_records_only_the_choice(int optionIndex)
    {
        var presenter = await SignIn("presenter");
        await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter);
        var run = await Latest("cp-case-c", presenter);
        var plan = run.Recommendations.Single(r => r.Kind == "transition-plan");
        var options = plan.SlotOptions;
        Assert.NotNull(options);
        Assert.Equal(2, options.Count);
        Assert.All(options, option => Assert.Equal("USD", option.Currency));
        var before = _factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]).Count;

        using var accepted = await Post($"/api/cases/cp-case-c/agent-recommendations/{plan.Id}/decisions",
            new { decision = "accept", reason = "Reviewed the option.", evidenceHash = plan.EvidenceHash, runId = run.RunId, optionId = options[optionIndex].Id }, presenter);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var after = await Latest("cp-case-c", presenter);
        var decided = after.Recommendations.Single(r => r.Id == plan.Id);
        Assert.Equal(options[optionIndex].Id, decided.SelectedOptionId);
        Assert.Equal("Reviewed the option.", decided.DecisionReason);
        Assert.Equal(run.PartnerMessages.Count, after.PartnerMessages.Count);
        Assert.Null(decided.OutboxId);
        Assert.Equal(before, _factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]).Count);
    }

    [Fact]
    public async Task Declining_all_slots_does_not_dispatch_or_record_an_option()
    {
        var presenter = await SignIn("presenter");
        using var started = await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var run = await Latest("cp-case-c", presenter);
        var plan = run.Recommendations.Single(r => r.Kind == "transition-plan");
        var before = _factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]).Count;

        using var declined = await Post($"/api/cases/cp-case-c/agent-recommendations/{plan.Id}/decisions",
            new { decision = "decline", reason = "Review alternatives.", evidenceHash = plan.EvidenceHash, runId = run.RunId }, presenter);

        Assert.Equal(HttpStatusCode.OK, declined.StatusCode);
        var result = (await Latest("cp-case-c", presenter)).Recommendations.Single(r => r.Id == plan.Id);
        Assert.Equal(RecommendationStatuses.Declined, result.Status);
        Assert.Null(result.SelectedOptionId);
        Assert.Null(result.OutboxId);
        Assert.Equal(before, _factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]).Count);
    }

    [Fact]
    public async Task An_incompatible_currency_option_is_refused_without_a_decision()
    {
        var presenter = await SignIn("presenter");
        using var started = await Post("/api/cases/cp-case-c/agent-runs", new { }, presenter);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var run = await Latest("cp-case-c", presenter);
        var plan = run.Recommendations.Single(r => r.Kind == "transition-plan");
        var options = plan.SlotOptions!;
        _factory.Services.GetRequiredService<AgentRunStore>().UpdateAction("cp-case-c", current =>
        {
            var index = current.Recommendations.FindIndex(item => item.Id == plan.Id);
            current.Recommendations[index] = current.Recommendations[index] with
            {
                SlotOptions = options.Select(option => option with { Currency = "EUR" }).ToArray(),
            };
            return true;
        });

        using var response = await Post($"/api/cases/cp-case-c/agent-recommendations/{plan.Id}/decisions",
            new { decision = "accept", reason = "Reviewed.", evidenceHash = plan.EvidenceHash, runId = run.RunId, optionId = options[0].Id }, presenter);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(RecommendationStatuses.Pending, (await Latest("cp-case-c", presenter)).Recommendations.Single(r => r.Id == plan.Id).Status);
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-c"]), item => item.Kind == "mro-slot-hold");
    }

    [Theory]
    [InlineData("holdover")]
    [InlineData("mro")]
    [InlineData("ferry")]
    public async Task Incompatible_or_missing_currency_never_produces_a_slot_choice(string input)
    {
        var fixture = AgentIntegrationFixture.LoadEmbedded();
        fixture = fixture with
        {
            Cases = fixture.Cases.Select(item => input == "holdover" ? item with { HoldoverCurrency = null } : item).ToArray(),
            MroPartners = fixture.MroPartners.Select(item => input == "mro" ? item with { Currency = "EUR" } : item).ToArray(),
            FerryOperators = fixture.FerryOperators.Select(item => input == "ferry" ? item with { Currency = null } : item).ToArray(),
        };
        var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<AgentIntegrationFixtureProvider>();
            services.AddSingleton(AgentIntegrationFixtureProvider.Fixed(fixture));
            services.RemoveAll<AgentIntegrationFixture>();
            services.AddSingleton(fixture);
        }));
        _factories.Add(factory);
        using var client = factory.CreateClient();

        var run = await factory.Services.GetRequiredService<AgentOrchestrator>()
            .RunAsync("cp-case-a", "test", TestContext.Current.CancellationToken);

        Assert.NotNull(run);
        Assert.DoesNotContain(run.Recommendations, item => item.Kind == "transition-plan");
        Assert.Contains(run.Recommendations, item => item.Kind == "transition-escalation" && item.Rationale.Contains("currencies", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Concurrent_cases_cannot_hold_the_same_partner_slot()
    {
        var outbox = new MockOutbox();
        var partners = new MockPartnerAgentNetwork(AgentIntegrationFixture.LoadEmbedded(), outbox, TimeProvider.System);
        using var start = new ManualResetEventSlim(false);
        var attempts = new[] { "cp-case-a", "cp-case-b" }.Select(caseId => Task.Run(() =>
        {
            start.Wait();
            return partners.TryPlaceTentativeHold(caseId, "SYN-MRO-A", "SYN-SLOT-A1", "presenter", $"REC-{caseId}");
        })).ToArray();

        start.Set();
        var results = await Task.WhenAll(attempts);
        var winner = Assert.Single(results, item => item is not null);
        Assert.Equal(winner, Assert.Single(outbox.ForCases(["cp-case-a", "cp-case-b"])));
        Assert.Single(results, item => item is null);
    }

    [Fact]
    public void Different_partner_slots_can_be_held_by_different_cases()
    {
        var outbox = new MockOutbox();
        var partners = new MockPartnerAgentNetwork(AgentIntegrationFixture.LoadEmbedded(), outbox, TimeProvider.System);

        var first = partners.TryPlaceTentativeHold("cp-case-a", "SYN-MRO-A", "SYN-SLOT-A1", "presenter", "REC-A");
        var second = partners.TryPlaceTentativeHold("cp-case-b", "SYN-MRO-A", "SYN-SLOT-A2", "presenter", "REC-B");
        var third = partners.TryPlaceTentativeHold("cp-case-c", "SYN-MRO-C", "SYN-SLOT-C1", "presenter", "REC-C");

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotNull(third);
        Assert.Equal(3, outbox.ForCases(["cp-case-a", "cp-case-b", "cp-case-c"]).Count);
    }

    [Fact]
    public void Repeating_a_case_hold_is_idempotent_and_does_not_promise_expiry()
    {
        var outbox = new MockOutbox();
        var fixture = AgentIntegrationFixture.LoadEmbedded();
        var partners = new MockPartnerAgentNetwork(fixture, outbox, TimeProvider.System);

        var first = partners.TryPlaceTentativeHold("cp-case-a", "SYN-MRO-A", "SYN-SLOT-A1", "presenter", "REC-A");
        var repeated = partners.TryPlaceTentativeHold("cp-case-a", "SYN-MRO-A", "SYN-SLOT-A1", "presenter", "REC-A");
        var request = new PartnerMessage("message", "conversation", "supervisor", "SYN-MRO-A", "request-quote", "", new Dictionary<string, string>());
        var (reply, _) = partners.RequestMroQuote(request, "narrow-body", 9, fixture.AsOfDate);

        Assert.NotNull(first);
        Assert.Same(first, repeated);
        Assert.Single(outbox.ForCases(["cp-case-a"]));
        Assert.Contains("Tentative slot hold on SYN-SLOT-A1", first.Summary);
        Assert.Equal(fixture.AsOfDate.AddDays(7).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), reply.Content["validUntil"]);
    }

    [Fact]
    public async Task Concurrent_cases_can_record_the_same_option_without_a_hold()
    {
        var presenter = await SignIn("presenter");
        foreach (var caseId in new[] { "cp-case-a", "cp-case-b" })
        {
            using var started = await Post($"/api/cases/{caseId}/agent-runs", new { }, presenter);
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        }
        var runs = new Dictionary<string, RunView>();
        var plans = new Dictionary<string, AgentRecommendation>();
        foreach (var caseId in new[] { "cp-case-a", "cp-case-b" })
        {
            runs[caseId] = await Latest(caseId, presenter);
            plans[caseId] = runs[caseId].Recommendations.Single(r => r.Kind == "transition-plan");
            Assert.Equal("SYN-SLOT-A1", plans[caseId].Data["slotId"]);
        }

        var cases = new[] { "cp-case-a", "cp-case-b" };
        var responses = await Task.WhenAll(cases.Select(caseId => Post(
            $"/api/cases/{caseId}/agent-recommendations/{plans[caseId].Id}/decisions",
            new { decision = "accept", reason = "Reviewed.", evidenceHash = plans[caseId].EvidenceHash,
                runId = runs[caseId].RunId, optionId = plans[caseId].SlotOptions![0].Id }, presenter)));
        try
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
            Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(cases), item => item.Kind == "mro-slot-hold");
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task Invalid_recommendation_requests_have_no_hold_or_decision_effect()
    {
        var presenter = await SignIn("presenter");
        using (var started = await Post("/api/cases/cp-case-a/agent-runs", new { }, presenter))
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var run = await Latest("cp-case-a", presenter);
        var plan = run.Recommendations.Single(r => r.Kind == "transition-plan");
        var path = $"/api/cases/cp-case-a/agent-recommendations/{plan.Id}/decisions";
        var body = new { decision = "accept", reason = "Reviewed.", evidenceHash = plan.EvidenceHash, runId = run.RunId, optionId = plan.SlotOptions![0].Id };
        var fin = await SignIn("fin-1");
        var restricted = _factory.Services.GetRequiredService<DemoSessionStore>().Create(new DemoUser("restricted", "Restricted", "presenter", ["cp-case-b"]));

        using (var wrongRole = await Post(path, body, fin)) Assert.Equal(HttpStatusCode.Forbidden, wrongRole.StatusCode);
        using (var wrongScope = await Post(path, body, ($"{DemoAuthEndpoints.CookieName}={restricted.Id}", restricted.CsrfToken)))
            Assert.Equal(HttpStatusCode.NotFound, wrongScope.StatusCode);
        using (var wrongCsrf = await Post(path, body, (presenter.Cookie, "wrong"))) Assert.Equal(HttpStatusCode.Forbidden, wrongCsrf.StatusCode);
        using (var stale = await Post(path, new { decision = "accept", reason = "Reviewed.", evidenceHash = "stale" }, presenter))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using (var oldRun = await Post(path, new { decision = "accept", reason = "Reviewed.", evidenceHash = plan.EvidenceHash, runId = "old", optionId = plan.SlotOptions[0].Id }, presenter))
            Assert.Equal(HttpStatusCode.Conflict, oldRun.StatusCode);
        using (var missing = await Post(path, new { decision = "accept", reason = "Reviewed.", evidenceHash = plan.EvidenceHash, runId = run.RunId }, presenter))
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using (var tampered = await Post(path, new { decision = "accept", reason = "Reviewed.", evidenceHash = plan.EvidenceHash, runId = run.RunId, optionId = "not-offered" }, presenter))
            Assert.Equal(HttpStatusCode.BadRequest, tampered.StatusCode);
        Assert.Equal(RecommendationStatuses.Pending, (await Latest("cp-case-a", presenter)).Recommendations.Single(r => r.Id == plan.Id).Status);
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-a"]), item => item.Kind == "mro-slot-hold");

        using (var accepted = await Post(path, body, presenter)) Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using (var repeated = await Post(path, body, presenter)) Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        Assert.DoesNotContain(_factory.Services.GetRequiredService<MockOutbox>().ForCases(["cp-case-a"]), item => item.Kind == "mro-slot-hold");
    }

    private ControlledRecordsAgent UseControlledRecordsAgent(bool fail = false, string? blockCase = null)
    {
        var specialist = new ControlledRecordsAgent(fail, blockCase);
        UseRecordsAgent(specialist);
        return specialist;
    }

    private void UseRecordsAgent(ISpecialistAgent specialist)
    {
        _factory = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var registration = services.Single(item => item.ServiceType == typeof(ISpecialistAgent) && item.ImplementationType == typeof(RecordsDigitisationAgent));
            services.Remove(registration);
            services.AddSingleton<ISpecialistAgent>(specialist);
        }));
        _factories.Add(_factory);
        _client.Dispose();
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private async Task<HttpResponseMessage> ProgressResponse(string caseId, Guid id, string? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/cases/{caseId}/agent-runs/progress/{id}");
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return await _client.SendAsync(request);
    }

    private async Task<AgentRunProgress> Progress(string caseId, Guid id, string cookie)
    {
        using var response = await ProgressResponse(caseId, id, cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<AgentRunProgress>(await response.Content.ReadFromJsonAsync<AgentRunProgress>());
    }

    private sealed class ControlledRecordsAgent(bool fail, string? blockCase) : ISpecialistAgent
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AgentDefinition Definition => AgentCatalog.Get(AgentIds.RecordsDigitisation);

        public async Task ExecuteAsync(AgentRunContext context, CancellationToken cancellationToken)
        {
            if (blockCase is not null && context.Run.CaseId != blockCase) return;
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (fail) throw new InvalidOperationException("Synthetic specialist failure.");
        }
    }

    private sealed class BrokenRecordsAgent : ISpecialistAgent
    {
        public AgentDefinition Definition => throw new InvalidOperationException("Synthetic orchestration failure.");
        public Task ExecuteAsync(AgentRunContext context, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FinanceCurrencyOverride(ISourceSystem<FinancePayload> inner, string? currency) : ISourceSystem<FinancePayload>
    {
        public async Task<SourceReadResult<IReadOnlyList<SourceRecord<FinancePayload>>>> ListAsync(
            string caseId, CancellationToken cancellationToken = default, int? maxRecords = null)
        {
            var result = await inner.ListAsync(caseId, cancellationToken, maxRecords);
            if (result is not SourceReadSucceeded<IReadOnlyList<SourceRecord<FinancePayload>>> success) return result;
            IReadOnlyList<SourceRecord<FinancePayload>> records = success.Value.Select(record =>
            {
                var fields = new Dictionary<string, string>(record.Payload.Fields);
                if (currency is null) fields.Remove("currency"); else fields["currency"] = currency;
                return record with { Payload = new FinancePayload(fields) };
            }).ToArray();
            return new SourceReadSucceeded<IReadOnlyList<SourceRecord<FinancePayload>>>(records);
        }

        public Task<SourceReadResult<SourceRecord<FinancePayload>>> GetAsync(
            string caseId, string recordId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(caseId, recordId, cancellationToken);
    }

    private sealed class DuplicateRecordFinance(ISourceSystem<FinancePayload> inner, string recordId) : ISourceSystem<FinancePayload>
    {
        public async Task<SourceReadResult<IReadOnlyList<SourceRecord<FinancePayload>>>> ListAsync(
            string caseId, CancellationToken cancellationToken = default, int? maxRecords = null)
        {
            var result = await inner.ListAsync(caseId, cancellationToken, maxRecords);
            if (result is not SourceReadSucceeded<IReadOnlyList<SourceRecord<FinancePayload>>> success) return result;
            var original = success.Value.Single(record => record.RecordId == recordId);
            return new SourceReadSucceeded<IReadOnlyList<SourceRecord<FinancePayload>>>(
                [.. success.Value, original with { RecordId = recordId + "-copy" }]);
        }

        public Task<SourceReadResult<SourceRecord<FinancePayload>>> GetAsync(
            string caseId, string recordId, CancellationToken cancellationToken = default) =>
            inner.GetAsync(caseId, recordId, cancellationToken);
    }

    private async Task<(string Cookie, string Csrf)> SignIn(string userId)
    {
        using var response = await _client.PostAsJsonAsync("/api/auth/sign-in", new { userId, passcode = Passcode });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (cookie, json.RootElement.GetProperty("csrfToken").GetString()!);
    }

    private Task<HttpResponseMessage> Post(string path, object body, (string Cookie, string Csrf)? session) =>
        PostWithCancellation(path, body, session, TestContext.Current.CancellationToken);

    private async Task<HttpResponseMessage> PostWithCancellation(string path, object body, (string Cookie, string Csrf)? session, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (session is { } s)
        {
            request.Headers.Add("Cookie", s.Cookie);
            request.Headers.Add("X-CSRF-Token", s.Csrf);
        }
        return await _client.SendAsync(request, cancellationToken);
    }

    private async Task<RunView> Latest(string caseId, (string Cookie, string Csrf) session)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/cases/{caseId}/agent-runs/latest");
        request.Headers.Add("Cookie", session.Cookie);
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RunView>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
    }

    private sealed record RunView(
        string RunId,
        string Route,
        string ScreeningStatus,
        string ApprovalStatus,
        DateTimeOffset? ApprovalExpiresAt,
        List<AgentStep> Steps,
        int WatchlistVersion,
        List<AgentFinding> Findings,
        List<AgentAction> Actions,
        List<AgentRecommendation> Recommendations,
        List<PartnerMessage> PartnerMessages,
        List<AgentPolicyCheck> PolicyChecks);

    private enum ScreeningMode { Succeed, Fail, AfterMatch, Cancel }

    private sealed class FailingScreening : ISpecialistAgent
    {
        private readonly CreditSanctionsAgent _inner = new();
        public ScreeningMode Mode { get; set; }
        public AgentDefinition Definition => _inner.Definition;

        public async Task ExecuteAsync(AgentRunContext context, CancellationToken cancellationToken)
        {
            if (Mode is ScreeningMode.Succeed or ScreeningMode.AfterMatch)
                await _inner.ExecuteAsync(context, cancellationToken);
            if (Mode == ScreeningMode.Cancel) throw new OperationCanceledException(cancellationToken);
            if (Mode is ScreeningMode.Fail or ScreeningMode.AfterMatch) throw new InvalidOperationException("Synthetic failure");
        }
    }

    private sealed class AdjustableClock : TimeProvider
    {
        private TimeSpan _offset;
        public Action? OnRead { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            OnRead?.Invoke();
            return base.GetUtcNow() + _offset;
        }
        public void Advance(TimeSpan by) => _offset += by;
    }

    /// <summary>Keeps workflow checkpoints as JSON so a test can read exactly what a checkpoint holds.</summary>
    private sealed class RecordingCheckpointStore : JsonCheckpointStore
    {
        private readonly Dictionary<(string Session, string Id), JsonElement> _checkpoints = [];
        private readonly Lock _gate = new();

        public bool FailRetrieval { get; set; }

        public IReadOnlyList<string> Saved
        {
            get { lock (_gate) return _checkpoints.Values.Select(value => value.GetRawText()).ToList(); }
        }

        public override ValueTask<CheckpointInfo> CreateCheckpointAsync(string sessionId, JsonElement value, CheckpointInfo? parent = null)
        {
            var info = new CheckpointInfo(sessionId, Guid.NewGuid().ToString("N"));
            lock (_gate) _checkpoints[(sessionId, info.CheckpointId)] = value.Clone();
            return ValueTask.FromResult(info);
        }

        public override ValueTask<JsonElement> RetrieveCheckpointAsync(string sessionId, CheckpointInfo key)
        {
            if (FailRetrieval) throw new InvalidOperationException("Checkpoint unavailable.");
            lock (_gate) return ValueTask.FromResult(_checkpoints[(sessionId, key.CheckpointId)]);
        }

        public override ValueTask<IEnumerable<CheckpointInfo>> RetrieveIndexAsync(string sessionId, CheckpointInfo? withParent = null)
        {
            lock (_gate)
                return ValueTask.FromResult<IEnumerable<CheckpointInfo>>(_checkpoints.Keys
                    .Where(key => key.Session == sessionId).Select(key => new CheckpointInfo(key.Session, key.Id)).ToList());
        }
    }
}

public sealed class SourceReadsTests
{
    [Fact]
    public async Task Unavailable_source_is_not_returned_as_an_empty_list()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SourceReads.ListAsync(new UnavailableTechnicalSource(), "cp-case-a", CancellationToken.None));

        Assert.Contains("technical", exception.Message);
    }

    private sealed class UnavailableTechnicalSource : ISourceSystem<TechnicalPayload>
    {
        public Task<SourceReadResult<IReadOnlyList<SourceRecord<TechnicalPayload>>>> ListAsync(
            string caseId,
            CancellationToken cancellationToken = default,
            int? maxRecords = null) =>
            Task.FromResult<SourceReadResult<IReadOnlyList<SourceRecord<TechnicalPayload>>>>(
                new SourceUnavailable<IReadOnlyList<SourceRecord<TechnicalPayload>>>("technical"));

        public Task<SourceReadResult<SourceRecord<TechnicalPayload>>> GetAsync(
            string caseId,
            string recordId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<SourceReadResult<SourceRecord<TechnicalPayload>>>(
                new SourceUnavailable<SourceRecord<TechnicalPayload>>("technical"));
    }
}
