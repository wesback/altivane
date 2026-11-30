using System.Globalization;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Foundry;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Reviews;
using AirlineDemo.Api.SourceSystems;

namespace AirlineDemo.Api.Agents;

/// <summary>
/// Return supervisor. It owns the run, sequences the five specialists over a shared blackboard as an Agent
/// Framework graph, and records every handoff. It does not decide anything a specialist owns. Optional AI advice is
/// recorded beside each specialist's rule result and never changes it. When a run has L3 drafts, the workflow pauses
/// for human approval and the case accepts no other user-started run until the drafts are decided or an approver
/// cancels it. A monitoring or watchlist re-screen supersedes the pause instead.
/// </summary>
public sealed class AgentOrchestrator(
    AgentIntegrationFixtureProvider fixtures,
    AgentToolbox tools,
    IEnumerable<ISpecialistAgent> specialists,
    AgentRunStore store,
    TimeProvider time,
    ILogger<AgentOrchestrator> logger,
    ManagedRoleInvoker invoker,
    IManagedWorkflowRunStore aiRuns,
    AgentApprovalRegistry approvals,
    MockBillingGateway billing,
    MockNoticeGateway notices,
    AgentRunProgressStore progress)
{
    internal static readonly IReadOnlyList<string> Order =
        [AgentIds.RecordsDigitisation, AgentIds.UtilisationReserves, AgentIds.CreditSanctions, AgentIds.ContractCompliance, AgentIds.TransitionPlanning];
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Keep pause publication and reconciliation atomic without blocking reads on the fleet workflow.
    private readonly Lock _approvalStateGate = new();

    public IReadOnlyList<string> CaseIds => fixtures.Current().Cases.Select(c => c.CaseId).ToList();

    /// <summary>Runs the fleet without AI advice. It is refused while the case is paused for approval.</summary>
    public Task<AgentRun?> RunAsync(string caseId, string trigger, CancellationToken cancellationToken) =>
        RunAsync(caseId, trigger, null, cancellationToken);

    /// <summary>
    /// Runs the fleet and, when <paramref name="advisory"/> names authorized roles, asks each of them for AI advice
    /// through one admitted managed workflow run. The managed run's outcome is recorded before the fleet run is saved.
    /// Throws <see cref="AgentApprovalPendingException"/> before any model call when the case is paused for approval.
    /// </summary>
    public Task<AgentRun?> RunAsync(string caseId, string trigger, AgentAdvisoryRequest? advisory,
        CancellationToken cancellationToken) =>
        RunCoreAsync(caseId, trigger, advisory, supersede: false, null, cancellationToken);

    internal Task<AgentRun?> RunAsync(string caseId, string trigger, AgentAdvisoryRequest? advisory,
        Guid? progressId, CancellationToken cancellationToken) =>
        RunCoreAsync(caseId, trigger, advisory, supersede: false, progressId, cancellationToken);

    /// <summary>
    /// Re-runs the whole portfolio, for example after a watchlist update or on the monitoring interval. A re-screen
    /// supersedes an approval pause, so a new sanctions alert is never held behind a stale draft.
    /// </summary>
    public async Task<IReadOnlyList<AgentRun>> RerunMonitoredAsync(string trigger, CancellationToken cancellationToken)
    {
        var runs = new List<AgentRun>();
        foreach (var caseId in CaseIds)
            if (await RunCoreAsync(caseId, trigger, null, supersede: true, null, cancellationToken) is { } run) runs.Add(run);
        return runs;
    }

    /// <summary>Whether the case is paused for human approval.</summary>
    public bool IsApprovalPending(string caseId)
    {
        lock (_approvalStateGate) return approvals.Find(caseId) is not null;
    }

    /// <summary>Reads the latest run, marking a lost approval checkpoint unavailable before returning it.</summary>
    public AgentRun? GetLatest(string caseId)
    {
        lock (_approvalStateGate)
        {
            var latest = store.Latest(caseId);
            if (latest?.ApprovalStatus == AgentApprovalStatuses.Pending && approvals.Find(caseId) is null)
            {
                store.UpdateAction(caseId, run =>
                {
                    for (var index = 0; index < run.Actions.Count; index++)
                        if (run.Actions[index].Status == ActionStatuses.PendingApproval)
                            run.Actions[index] = run.Actions[index] with { Status = ActionStatuses.Expired };
                    run.ApprovalStatus = AgentApprovalStatuses.Expired;
                    AddStep(run, AgentIds.Supervisor, "approval-expired",
                        "Approval checkpoint is unavailable. Undecided drafts cannot be resumed; re-run the case to draft them again.");
                    return 0;
                });
                return store.Latest(caseId);
            }
            return latest;
        }
    }

    private async Task<AgentRun?> RunCoreAsync(string caseId, string trigger, AgentAdvisoryRequest? advisory, bool supersede,
        Guid? progressId, CancellationToken cancellationToken)
    {
        var runFixture = advisory?.FixtureOverride ?? fixtures.Current();
        var profile = runFixture.FindCase(caseId);
        if (profile is null) return null;
        await _gate.WaitAsync(cancellationToken);
        AgentFleetAdvisor? advisor = null;
        try
        {
            if (progressId is { } startedId) progress.Start(startedId);
            if (approvals.Find(caseId) is { } held)
            {
                if (!supersede) throw new AgentApprovalPendingException(caseId);
                Expire(held, $"superseded by a re-screen ({trigger})");
            }

            // Trace and draft text must not vary with the host locale; async flow scopes this to the run.
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var lessee = runFixture.LesseeFor(profile);
            var run = new AgentRun
            {
                RunId = $"RUN-{caseId}-{store.RunCount(caseId) + 1:000}",
                CaseId = caseId,
                Aircraft = profile.Aircraft,
                Lessee = lessee.Name,
                Trigger = trigger,
                StartedAt = time.GetUtcNow(),
                AsOfDate = runFixture.AsOfDate,
                WatchlistVersion = tools.Watchlist.Current.Version,
            };
            var context = new AgentRunContext(run, profile, lessee, runFixture, advisory?.ToolsOverride ?? tools);

            advisor = await AgentFleetAdvisor.StartAsync(
                run, advisory, invoker, aiRuns, time, logger, cancellationToken);
            context.Step(AgentIds.Supervisor, "plan",
                $"Return readiness for {profile.Aircraft} ({lessee.Name}), returning {AgentText.Date(profile.ReturnDate)}. Trigger: {trigger}. The supervisor may order only server-verified independent steps; dependencies, sanctions holds and human approvals remain deterministic.");
            var byId = specialists.ToDictionary(s => s.Definition.Id, StringComparer.Ordinal);
            AgentApprovalAsk? ask = null;
            var paused = await AgentFleetGraph.RunAsync(context, byId, advisor, () => ask = PendingDrafts(run),
                approvals.Checkpoints, logger,
                progressId is { } activeId ? (agentId, status) => progress.UpdateRole(activeId, agentId, status) : null,
                cancellationToken);
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

            if (paused is not null && ask is not null)
            {
                run.ApprovalStatus = AgentApprovalStatuses.Pending;
                context.Step(AgentIds.Supervisor, "approval-pause",
                    $"Workflow paused for human approval of {AgentText.Count(ask.ActionIds.Count, "draft", "drafts")}. The case accepts no other user-started run until they are decided or an approver cancels the pause. A re-screen can supersede it; a restart loses the checkpoint.");
            }
            var pendingApprovals = run.Actions.Count(a => a.Status == ActionStatuses.PendingApproval);
            var executed = run.Actions.Count(a => a.Status == ActionStatuses.Executed);
            run.Outcome = $"{AgentText.Count(executed, "autonomous action", "autonomous actions")} executed, {AgentText.Count(pendingApprovals, "draft", "drafts")} awaiting human approval, {AgentText.Count(run.Recommendations.Count, "recommendation", "recommendations")} awaiting a decision.";
            context.Step(AgentIds.Supervisor, "summary", run.Outcome);
            await advisor.FinishAsync();
            lock (_approvalStateGate)
            {
                store.Save(run);
                if (paused is not null && ask is not null)
                    approvals.Set(new(caseId, run.RunId, paused, ask.ActionIds.ToHashSet(StringComparer.Ordinal)));
            }
            return run;
        }
        finally
        {
            if (advisor is not null) await advisor.AbandonAsync("workflow_failed");
            _gate.Release();
        }
    }

    /// <summary>Carries earlier decisions onto the new run and names the drafts that still need a human decision.</summary>
    private AgentApprovalAsk? PendingDrafts(AgentRun run)
    {
        store.ApplyPriorDecisions(run);
        var pending = run.Actions.Where(a => a.Status == ActionStatuses.PendingApproval).Select(a => a.Id).ToList();
        return pending.Count == 0 ? null : new AgentApprovalAsk(run.RunId, pending);
    }

    /// <summary>
    /// Applies one human decision to an L3 draft of the case's latest run by resuming its paused workflow from the
    /// current checkpoint. The decision is refused, with no dispatch, unless the draft is still pending, its evidence
    /// is unchanged and the pause that holds it is still current.
    /// </summary>
    public async Task<AgentDecisionResult> DecideActionAsync(string caseId, string actionId, string? runId, string? evidenceHash,
        string decision, string reason, DemoUser user, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (store.Latest(caseId) is not { } run) return new(AgentDecisionStatus.NotFound);
            if (run.Actions.FirstOrDefault(a => a.Id == actionId) is not { } action) return new(AgentDecisionStatus.NotFound);
            if (action.ApprovalRole is null)
                return new(AgentDecisionStatus.NotDecidable, "This action does not take a human decision.");
            if (user.Role != action.ApprovalRole)
                return new(AgentDecisionStatus.Forbidden, $"Only a {action.ApprovalRole} can decide this {action.Kind} draft.");
            if (runId is not null && !string.Equals(runId, run.RunId, StringComparison.Ordinal))
                return new(AgentDecisionStatus.WrongRun, "The draft belongs to an earlier run. Reload and review the latest run.");
            if (action.Status == ActionStatuses.Expired)
                return new(AgentDecisionStatus.ApprovalExpired, "The approval pause has ended; re-run the case to draft it again.");
            if (action.Status != ActionStatuses.PendingApproval)
                return new(AgentDecisionStatus.AlreadyDecided, "The draft has already been decided.");
            if (!string.Equals(evidenceHash, action.EvidenceHash, StringComparison.Ordinal))
                return new(AgentDecisionStatus.EvidenceChanged, "The draft changed since it was reviewed. Reload and review the current evidence.");
            if (approvals.Find(caseId) is not { } pause || pause.RunId != run.RunId || !pause.PendingActionIds.Contains(actionId))
                return new(AgentDecisionStatus.ApprovalExpired, "The approval pause is no longer available; re-run the case to draft it again.");
            return await ResumeAsync(pause, new(run.RunId, actionId, decision, user.Id, user.Role, reason), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Ends an approval pause early: the undecided drafts expire and the case is released for a new run.</summary>
    public async Task<AgentDecisionResult> CancelApprovalAsync(string caseId, string runId, string reason, DemoUser user,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (store.Latest(caseId) is not { } run || run.RunId != runId) return new(AgentDecisionStatus.NotFound);
            if (approvals.Find(caseId) is not { } pause || pause.RunId != runId)
                return new(AgentDecisionStatus.ApprovalExpired, "The run is not paused for approval.");
            var roles = run.Actions.Where(a => pause.PendingActionIds.Contains(a.Id) && a.ApprovalRole is not null)
                .Select(a => a.ApprovalRole!).Distinct(StringComparer.Ordinal).ToList();
            if (!roles.Contains(user.Role))
                return new(AgentDecisionStatus.Forbidden, $"Only {string.Join(" or ", roles)} can cancel this approval pause.");
            Expire(pause, $"cancelled by {user.Id} ({user.Role}): {reason}");
            return new(AgentDecisionStatus.Applied);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AgentDecisionResult> ResumeAsync(AgentApprovalPause pause, AgentApprovalDecision decision,
        CancellationToken cancellationToken)
    {
        AgentAction? applied = null;
        IReadOnlySet<string> remaining = pause.PendingActionIds;
        AgentWorkflowPause? next;
        try
        {
            next = await AgentFleetGraph.ResumeAsync(pause.Workflow, decision, value =>
            {
                lock (_approvalStateGate)
                {
                    (applied, remaining) = Apply(pause, value);
                    if (remaining.Count == 0) approvals.Remove(pause);
                }
                return remaining.Count == 0 ? null : new AgentApprovalAsk(value.RunId, remaining.ToList());
            }, approvals.Checkpoints, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("The approval resume for {CaseId} was interrupted.", pause.CaseId);
            if (applied is not null && remaining.Count == 0) CompleteApproval(pause);
            else Expire(pause, "the paused workflow was interrupted");
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The approval pause for {CaseId} could not be resumed.", pause.CaseId);
            Expire(pause, "the paused workflow could not be resumed");
            return applied is null
                ? new(AgentDecisionStatus.ApprovalExpired, "The approval pause is no longer available; re-run the case to draft it again.")
                : new(AgentDecisionStatus.Applied, Action: applied);
        }

        if (applied is null)
            return new(AgentDecisionStatus.ApprovalExpired, "The approval pause is no longer available; re-run the case to draft it again.");
        if (next is not null && remaining.Count > 0)
        {
            approvals.Set(pause with { Workflow = next, PendingActionIds = remaining });
            return new(AgentDecisionStatus.Applied, Action: applied);
        }

        CompleteApproval(pause);
        return new(AgentDecisionStatus.Applied, Action: applied);
    }

    private void CompleteApproval(AgentApprovalPause pause)
    {
        lock (_approvalStateGate)
        {
            if (!approvals.Remove(pause)) return;
            store.UpdateAction(pause.CaseId, run =>
            {
                if (run.RunId != pause.RunId) return 0;
                run.ApprovalStatus = AgentApprovalStatuses.Completed;
                run.ApprovalExpiresAt = null;
                AddStep(run, AgentIds.Supervisor, "approval-complete", "Every agent draft has a human decision; the approval pause ended. Case-gate decisions and aircraft release remain separate.");
                return 0;
            });
        }
    }

    /// <summary>The decision executor's work: dispatches an approved draft through its mock gateway and records the decision.</summary>
    private (AgentAction Action, IReadOnlySet<string> Remaining) Apply(AgentApprovalPause pause, AgentApprovalDecision decision) =>
        store.UpdateAction(pause.CaseId, run =>
        {
            if (run.RunId != decision.RunId) throw new InvalidOperationException("The paused run is no longer the latest run.");
            var index = run.Actions.FindIndex(a => a.Id == decision.ActionId);
            if (index < 0 || run.Actions[index].Status != ActionStatuses.PendingApproval)
                throw new InvalidOperationException("The paused draft is no longer pending.");
            var action = run.Actions[index];
            var approve = decision.Decision == "approve";
            OutboxItem? delivered = approve
                ? action.Kind switch
                {
                    AgentActionKinds.IssueInvoice => billing.Issue(action, decision.UserId),
                    AgentActionKinds.SendNotice => notices.Send(action, decision.UserId),
                    _ => null,
                }
                : null;
            action = action with
            {
                Status = approve ? ActionStatuses.Approved : ActionStatuses.Rejected,
                DecidedBy = decision.UserId, DecisionReason = decision.Reason, DecidedAt = time.GetUtcNow(), OutboxId = delivered?.Id,
            };
            run.Actions[index] = action;
            AddStep(run, action.AgentId, "human-decision",
                $"{decision.UserId} ({decision.Role}) {action.Status} {action.Kind} '{action.Title}'" + (delivered is null ? "." : $"; delivery receipt {delivered.Id}."));
            var remaining = pause.PendingActionIds
                .Where(id => run.Actions.Any(a => a.Id == id && a.Status == ActionStatuses.PendingApproval))
                .ToHashSet(StringComparer.Ordinal);
            if (remaining.Count == 0)
            {
                run.ApprovalStatus = AgentApprovalStatuses.Completed;
                run.ApprovalExpiresAt = null;
                AddStep(run, AgentIds.Supervisor, "approval-complete",
                    "Every agent draft has a human decision; the approval pause ended. Case-gate decisions and aircraft release remain separate.");
            }
            return (action, remaining);
        });

    private void Expire(AgentApprovalPause pause, string reason)
    {
        lock (_approvalStateGate)
        {
            if (!approvals.Remove(pause)) return;
            store.UpdateAction(pause.CaseId, run =>
            {
                if (run.RunId != pause.RunId) return 0;
                var expired = 0;
                for (var i = 0; i < run.Actions.Count; i++)
                {
                    if (!pause.PendingActionIds.Contains(run.Actions[i].Id) || run.Actions[i].Status != ActionStatuses.PendingApproval) continue;
                    run.Actions[i] = run.Actions[i] with { Status = ActionStatuses.Expired };
                    expired++;
                }
                run.ApprovalStatus = AgentApprovalStatuses.Expired;
                run.ApprovalExpiresAt = null;
                AddStep(run, AgentIds.Supervisor, "approval-expired",
                    $"Approval pause ended: {reason}. {AgentText.Count(expired, "undecided draft", "undecided drafts")} expired; re-run the case to draft them again.");
                return expired;
            });
        }
    }

    private static void AddStep(AgentRun run, string agentId, string kind, string text) =>
        run.Steps.Add(new(run.Steps.Count + 1, agentId, kind, text));
}

/// <summary>Optional continuous monitoring: re-screens monitored cases on an interval. Off when the interval is 0.</summary>
public sealed class AgentMonitoringService(AgentOrchestrator orchestrator, IConfiguration configuration, ILogger<AgentMonitoringService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = configuration.GetValue("Agents:Monitoring:IntervalSeconds", 0);
        if (seconds <= 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await orchestrator.RerunMonitoredAsync("scheduled monitoring", stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Scheduled agent monitoring failed.");
            }
        }
    }
}

public static class AgentServiceCollectionExtensions
{
    public static IServiceCollection AddAgents(this IServiceCollection services)
    {
        services.AddSingleton<AgentIntegrationFixtureProvider>();
        services.AddTransient(sp => sp.GetRequiredService<AgentIntegrationFixtureProvider>().Current());
        services.AddSingleton<MockOutbox>();
        services.AddSingleton<IDocumentProcessingService>(_ =>
            new FixtureDocumentProcessingService(Path.Combine(AppContext.BaseDirectory, "Fixtures", "aircraft-case-pack")));
        services.AddSingleton<MockRecordsPortal>();
        services.AddSingleton(sp => new SanctionsWatchlistFeed(sp.GetRequiredService<AgentIntegrationFixtureProvider>()));
        services.AddSingleton(sp => new MockPartnerAgentNetwork(
            sp.GetRequiredService<AgentIntegrationFixtureProvider>(),
            sp.GetRequiredService<MockOutbox>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<MockBillingGateway>();
        services.AddSingleton<MockNoticeGateway>();
        services.AddSingleton(sp => new AgentToolbox(
            sp.GetRequiredService<ISourceSystem<TechnicalPayload>>(),
            sp.GetRequiredService<ISourceSystem<FinancePayload>>(),
            sp.GetRequiredService<ISourceSystem<MaintenancePayload>>(),
            sp.GetRequiredService<ISourceSystem<ContractsPayload>>(),
            sp.GetRequiredService<IDocumentProcessingService>(),
            sp.GetRequiredService<MockRecordsPortal>(),
            sp.GetRequiredService<SanctionsWatchlistFeed>(),
            sp.GetRequiredService<MockPartnerAgentNetwork>(),
            sp.GetRequiredService<MockOutbox>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ISpecialistAgent, RecordsDigitisationAgent>();
        services.AddSingleton<ISpecialistAgent, UtilisationReservesAgent>();
        services.AddSingleton<ISpecialistAgent, CreditSanctionsAgent>();
        services.AddSingleton<ISpecialistAgent, ContractComplianceAgent>();
        services.AddSingleton<ISpecialistAgent, TransitionPlanningAgent>();
        services.AddSingleton<AgentRunStore>();
        services.AddSingleton<AgentRunProgressStore>();
        services.AddSingleton<AgentApprovalRegistry>();
        services.AddSingleton<AgentOrchestrator>();
        services.AddHostedService<AgentMonitoringService>();
        return services;
    }
}

/// <summary>A human decision. <c>RunId</c> is optional; when present it must name the case's latest run.</summary>
public sealed record AgentDecisionRequest(string? Decision, string? Reason, string? EvidenceHash, string? RunId = null, string? OptionId = null);

public sealed record AgentApprovalCancelRequest(string? Reason);

public static class AgentEndpoints
{
    public const int MaxReasonLength = 2000;

    public static IEndpointRouteBuilder MapAgentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/agents", GetFleet);
        app.MapPost("/api/cases/{caseId}/agent-runs", StartRun);
        app.MapGet("/api/cases/{caseId}/agent-runs/progress/{progressId:guid}", GetProgress);
        app.MapGet("/api/cases/{caseId}/agent-runs/latest", GetLatest);
        app.MapPost("/api/cases/{caseId}/agent-actions/{actionId}/decisions", DecideAction);
        app.MapPost("/api/cases/{caseId}/agent-runs/{runId}/approval/cancel", CancelApproval);
        app.MapPost("/api/cases/{caseId}/agent-recommendations/{recommendationId}/decisions", DecideRecommendation);
        app.MapGet("/api/agents/outbox", GetOutbox);
        app.MapPost("/api/agents/watchlist/publish-next", PublishWatchlist);
        return app;
    }

    private static IResult GetFleet(HttpContext http, DemoSessionStore sessions, AgentRunStore store, SanctionsWatchlistFeed watchlist,
        AgentIntegrationFixtureProvider fixtures)
    {
        if (DemoAuthEndpoints.CurrentSession(http, sessions) is not { } session) return DemoAuthEndpoints.Unauthenticated();
        var fixture = fixtures.Current();
        return Results.Ok(new
        {
            supervisor = new { id = AgentIds.Supervisor, name = "Return Supervisor", role = "Sequences specialists and records handoffs; owns no business decision." },
            agents = AgentCatalog.Specialists,
            watchlist = new { provider = watchlist.Provider, version = watchlist.Current.Version, publishedOn = watchlist.Current.PublishedOn,
                hasNext = watchlist.Current.Version < fixture.SanctionsWatchlist.Versions[^1].Version },
            cases = fixture.Cases.Where(c => session.User.CaseScopes.Contains(c.CaseId)).Select(c => new
            {
                c.CaseId, c.Aircraft, c.Category, lessee = fixture.LesseeFor(c).Name, c.ReturnDate,
                c.ReturnConditions, c.RecoveryContext,
                latestRun = store.Latest(c.CaseId) is { } run ? new
                {
                    run.RunId, run.StartedAt, run.Outcome, run.Trigger,
                    run.Route, run.ApprovalStatus,
                    pendingApprovals = run.Actions.Count(a => a.Status == ActionStatuses.PendingApproval),
                    pendingRecommendations = run.Recommendations.Count(r => r.Status == RecommendationStatuses.Pending),
                } : null,
            }),
            // Aircraft linked to a case the caller cannot see are omitted, not redacted.
            fleet = (fixture.Fleet ?? []).Where(a => a.CaseId is null || session.User.CaseScopes.Contains(a.CaseId)).Select(a => new
            {
                a.Registration, a.AirframeFamily, a.EngineFamily, a.LifecycleCategory, a.Story, a.Lessee, a.CaseId,
                workingCase = a.CaseId is not null, a.SourceCoverage,
            }),
        });
    }

    private static readonly HashSet<string> SyntheticCasePackCaseIds = new(StringComparer.Ordinal)
    {
        "cp-case-a",
        "cp-case-b",
        "cp-case-c",
    };

    private static async Task<IResult> StartRun(string caseId, HttpContext http, DemoSessionStore sessions, AgentOrchestrator orchestrator,
        ICaseStateStore cases, GovernedSourceReader reader, SourceModeStore modes, ArrivalJourneyService arrival, TimeProvider time,
        ILogger<AgentOrchestrator> logger, IHostEnvironment environment, AgentRunProgressStore progress,
        IManagedSupervisorClient supervisor, Guid? progressId, CancellationToken cancellationToken)
    {
        if (DemoAuthEndpoints.CurrentSession(http, sessions) is not { } session) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session)) return DemoAuthEndpoints.AntiForgeryFailed();
        if (!session.User.CaseScopes.Contains(caseId) || !orchestrator.CaseIds.Contains(caseId)) return Results.NotFound();
        if (session.User.Role is not (AgentRoles.Presenter or AgentRoles.TechnicalReviewer))
            return Forbidden("Only the transition lead or a technical reviewer can start an agent run.");
        var advisory = AdvisoryRequest(caseId, http, session, sessions, cases, reader, modes, arrival, time, logger, environment, supervisor);
        if (orchestrator.IsApprovalPending(caseId)) return ApprovalPending();
        var tracked = false;
        if (progressId is { } id)
        {
            try { tracked = progress.TryBegin(id, caseId); }
            catch (InvalidOperationException) { return Results.Conflict(new { error = "progress_id_in_use" }); }
        }
        try
        {
            var run = await orchestrator.RunAsync(caseId, $"manual run by {session.User.Id}", advisory, tracked ? progressId : null, cancellationToken);
            if (tracked && progressId is { } completedId) progress.End(completedId, run is null ? "failed" : "completed");
            return run is null ? Results.NotFound() : Results.Ok(run);
        }
        catch (AgentApprovalPendingException)
        {
            if (tracked && progressId is { } pendingId) progress.End(pendingId, "failed");
            return ApprovalPending();
        }
        catch (OperationCanceledException)
        {
            if (tracked && progressId is { } cancelledId) progress.End(cancelledId, "cancelled");
            throw;
        }
        catch
        {
            if (tracked && progressId is { } failedId) progress.End(failedId, "failed");
            throw;
        }
    }

    private static IResult GetProgress(string caseId, Guid progressId, HttpContext http, DemoSessionStore sessions,
        AgentRunProgressStore progress)
    {
        if (DemoAuthEndpoints.CurrentSession(http, sessions) is not { } session) return DemoAuthEndpoints.Unauthenticated();
        if (!session.User.CaseScopes.Contains(caseId)) return Results.NotFound();
        http.Response.Headers.CacheControl = "no-store";
        return progress.Get(progressId, caseId) is { } snapshot ? Results.Ok(snapshot) : Results.NotFound();
    }

    /// <summary>
    /// Builds the AI advice request for a manual run. Non-presenter callers only ask roles whose every source they may
    /// read; presenter runs on synthetic case-pack cases ask all five specialists via governed synthetic source reads
    /// and attach the stateless supervisor while direct /api/v1/sources RBAC remains unchanged.
    /// </summary>
    private static AgentAdvisoryRequest? AdvisoryRequest(string caseId, HttpContext http, DemoSession session, DemoSessionStore sessions,
        ICaseStateStore cases, GovernedSourceReader reader, SourceModeStore modes, ArrivalJourneyService arrival, TimeProvider time,
        ILogger logger, IHostEnvironment environment, IManagedSupervisorClient supervisor)
    {
        var presenterSyntheticCasePack = session.User.Role == AgentRoles.Presenter
            && SyntheticCasePackCaseIds.Contains(caseId);
        var workloads = presenterSyntheticCasePack
            ? AgentOrchestrator.Order.ToArray()
            : AgentOrchestrator.Order
                .Where(role => ManagedWorkflowEvidenceProjector.SourcesFor(role).All(source => SourceReadEndpoints.Allowed(session.User.Role, source)))
                .ToArray();
        if (workloads.Length == 0) return null;
        var scope = TechnicalReviewPolicy.ScopeFor(cases, session.User.CaseScopes, caseId);
        if (scope is null) return null;
        var optionalSources = workloads
            .SelectMany(ManagedWorkflowEvidenceProjector.OptionalSourcesFor)
            .Where(source => presenterSyntheticCasePack || SourceReadEndpoints.Allowed(session.User.Role, source))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return new AgentAdvisoryRequest(
            session.User.Id,
            workloads,
            cases.Read(scope).Revision,
            revision => ManagedSpecialistEndpoints.EnsureContext(http, sessions, cases, scope, session, caseId, revision),
            (sources, revision, token) => ManagedSpecialistEndpoints.ReadGovernedSourcesAsync(sources, http, session, sessions, cases, scope,
                revision, reader, modes, arrival, time, logger, environment, token))
        {
            OptionalSources = optionalSources,
            SupervisorClient = presenterSyntheticCasePack ? supervisor : null,
        };
    }

    private static IResult GetLatest(string caseId, HttpContext http, DemoSessionStore sessions,
        AgentOrchestrator orchestrator)
    {
        if (DemoAuthEndpoints.CurrentSession(http, sessions) is not { } session) return DemoAuthEndpoints.Unauthenticated();
        if (!session.User.CaseScopes.Contains(caseId)) return Results.NotFound();
        var run = orchestrator.GetLatest(caseId);
        if (DemoAuthEndpoints.CurrentSession(http, sessions) is not { } current || current.Id != session.Id)
            return DemoAuthEndpoints.Unauthenticated();
        if (!current.User.CaseScopes.Contains(caseId)) return Results.NotFound();
        return run is not null
            ? Results.Ok(run) : Results.NotFound(new { error = "No agent run for this case yet." });
    }

    private static async Task<IResult> DecideAction(string caseId, string actionId, AgentDecisionRequest request, HttpContext http,
        DemoSessionStore sessions, AgentRunStore store, AgentOrchestrator orchestrator, CancellationToken cancellationToken)
    {
        if (DemoAuthEndpoints.CurrentSession(http, sessions) is not { } session) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session)) return DemoAuthEndpoints.AntiForgeryFailed();
        if (!session.User.CaseScopes.Contains(caseId) || store.Latest(caseId) is null) return Results.NotFound();
        if (request.Decision is not ("approve" or "reject")) return Results.BadRequest(new { error = "Decision must be approve or reject." });
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > MaxReasonLength)
            return Results.BadRequest(new { error = "A reason of 1 to 2000 characters is required." });

        var result = await orchestrator.DecideActionAsync(caseId, actionId, request.RunId, request.EvidenceHash, request.Decision,
            request.Reason, session.User, cancellationToken);
        return DecisionResult(result, result.Action);
    }

    private static async Task<IResult> CancelApproval(string caseId, string runId, AgentApprovalCancelRequest request, HttpContext http,
        DemoSessionStore sessions, AgentOrchestrator orchestrator, CancellationToken cancellationToken)
    {
        if (DemoAuthEndpoints.CurrentSession(http, sessions) is not { } session) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session)) return DemoAuthEndpoints.AntiForgeryFailed();
        if (!session.User.CaseScopes.Contains(caseId)) return Results.NotFound();
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > MaxReasonLength)
            return Results.BadRequest(new { error = "A reason of 1 to 2000 characters is required." });
        var result = await orchestrator.CancelApprovalAsync(caseId, runId, request.Reason, session.User, cancellationToken);
        return DecisionResult(result, new { caseId, runId, approvalStatus = AgentApprovalStatuses.Expired });
    }

    private static IResult DecisionResult(AgentDecisionResult result, object? applied) => result.Status switch
    {
        AgentDecisionStatus.Applied => Results.Ok(applied),
        AgentDecisionStatus.NotFound => Results.NotFound(),
        AgentDecisionStatus.Forbidden => Forbidden(result.Message!),
        AgentDecisionStatus.NotDecidable => Conflict(result.Message!, "not_decidable"),
        AgentDecisionStatus.AlreadyDecided => Conflict(result.Message!, "already_decided"),
        AgentDecisionStatus.EvidenceChanged => Conflict(result.Message!, "evidence_changed"),
        AgentDecisionStatus.WrongRun => Conflict(result.Message!, "wrong_run"),
        _ => Conflict(result.Message!, "approval_expired"),
    };

    private static IResult Conflict(string message, string code) => Results.Conflict(new { error = message, code });

    private static IResult ApprovalPending() => Conflict(
        "The case is paused for human approval of its drafts. Decide them or cancel the pause before re-running.",
        "approval_pending");

    private static IResult DecideRecommendation(string caseId, string recommendationId, AgentDecisionRequest request, HttpContext http,
        DemoSessionStore sessions, AgentRunStore store, MockOutbox outbox, TimeProvider time)
    {
        if (DemoAuthEndpoints.CurrentSession(http, sessions) is not { } session) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session)) return DemoAuthEndpoints.AntiForgeryFailed();
        if (!session.User.CaseScopes.Contains(caseId) || store.Latest(caseId) is null) return Results.NotFound();
        if (request.Decision is not ("accept" or "decline")) return Results.BadRequest(new { error = "Decision must be accept or decline." });
        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > MaxReasonLength)
            return Results.BadRequest(new { error = "A reason of 1 to 2000 characters is required." });

        return store.UpdateAction(caseId, run =>
        {
            var index = run.Recommendations.FindIndex(r => r.Id == recommendationId);
            if (index < 0) return Results.NotFound();
            var recommendation = run.Recommendations[index];
            if (!recommendation.Deciders.Contains(session.User.Role))
                return Forbidden($"Only {string.Join(" or ", recommendation.Deciders)} can decide this recommendation.");
            if (recommendation.Status != RecommendationStatuses.Pending) return Results.Conflict(new { error = "The recommendation has already been decided." });
            if (!string.Equals(request.EvidenceHash, recommendation.EvidenceHash, StringComparison.Ordinal))
                return Results.Conflict(new { error = "The recommendation changed since it was reviewed. Reload and review the current evidence." });
            var isSlotChoice = recommendation.Kind == "transition-plan";
            if (isSlotChoice && !string.Equals(request.RunId, run.RunId, StringComparison.Ordinal))
                return Results.Conflict(new { error = "The slot choice belongs to an earlier run. Reload and review the current options." });
            if (isSlotChoice && request.Decision == "accept"
                && !(recommendation.SlotOptions?.Any(option => option.Id == request.OptionId && option.Currency == "USD") ?? false))
                return Results.BadRequest(new { error = "Select an available USD slot option from this recommendation." });
            if ((!isSlotChoice || request.Decision == "decline") && request.OptionId is not null)
                return Results.BadRequest(new { error = "An option is only accepted when selecting a transition slot." });

            var decidedAt = time.GetUtcNow();
            OutboxItem? delivered = null;
            if (request.Decision == "accept" && !isSlotChoice)
            {
                delivered = outbox.Add(new($"DSP-{recommendation.Id}", caseId, "case-management", recommendation.Kind,
                    $"Accepted: {recommendation.Title}", session.User.Id, $"Human acceptance of L2 recommendation {recommendation.Id}", decidedAt));
            }
            recommendation = recommendation with
            {
                Status = request.Decision == "accept" ? RecommendationStatuses.Accepted : RecommendationStatuses.Declined,
                DecidedBy = session.User.Id, DecisionReason = request.Reason, DecidedAt = decidedAt, OutboxId = delivered?.Id,
                SelectedOptionId = isSlotChoice && request.Decision == "accept" ? request.OptionId : null,
            };
            run.Recommendations[index] = recommendation;
            run.Steps.Add(new(run.Steps.Count + 1, recommendation.AgentId, "human-decision",
                $"{session.User.Id} ({session.User.Role}) {recommendation.Status} '{recommendation.Title}'"
                + (recommendation.SelectedOptionId is { } selected ? $"; selected option {selected}, no hold or partner message." : delivered is null ? "." : $"; dispatch {delivered.Id}.")));
            return Results.Ok(recommendation);
        });
    }

    private static IResult GetOutbox(HttpContext http, DemoSessionStore sessions, MockOutbox outbox)
    {
        if (DemoAuthEndpoints.CurrentSession(http, sessions) is not { } session) return DemoAuthEndpoints.Unauthenticated();
        return Results.Ok(new { items = outbox.ForCases(session.User.CaseScopes) });
    }

    private static async Task<IResult> PublishWatchlist(HttpContext http, DemoSessionStore sessions, SanctionsWatchlistFeed watchlist,
        AgentOrchestrator orchestrator, CancellationToken cancellationToken)
    {
        if (DemoAuthEndpoints.CurrentSession(http, sessions) is not { } session) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session)) return DemoAuthEndpoints.AntiForgeryFailed();
        if (session.User.Role != AgentRoles.Presenter) return Forbidden("Only the transition lead can publish a watchlist update.");
        if (!watchlist.PublishNext()) return Results.Conflict(new { error = "The latest watchlist version is already published." });
        var runs = await orchestrator.RerunMonitoredAsync($"watchlist update v{watchlist.Current.Version}", cancellationToken);
        return Results.Ok(new
        {
            version = watchlist.Current.Version,
            rescreened = runs.Select(r => new { r.CaseId, r.RunId, alerts = r.Findings.Count(f => f.Rule == "SAN-01"), r.ScreeningStatus }),
        });
    }

    private static IResult Forbidden(string message) => Results.Json(new { error = message }, statusCode: StatusCodes.Status403Forbidden);
}
