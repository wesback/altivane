using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using AirlineDemo.Api.Foundry;
using AirlineDemo.Api.SourceSystems;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Agents.AI.Workflows.Checkpointing;

namespace AirlineDemo.Api.Agents;

/// <summary>
/// Asks for AI advice on one fleet run. <see cref="Workloads"/> holds only the roles whose sources the caller may
/// read. <see cref="EnsureCurrent"/> must throw <see cref="ManagedWorkflowException"/> when the caller's session or
/// the expected case revision is no longer current. <see cref="ReadSourcesAsync"/> reads the named sources under
/// the same guards and returns the reads with the case revision after any read audit.
/// </summary>
public sealed record AgentAdvisoryRequest(
    string UserId,
    IReadOnlyList<string> Workloads,
    long Revision,
    Action<long> EnsureCurrent,
    Func<IReadOnlyList<string>, long, CancellationToken,
        Task<(Dictionary<string, GovernedSourceReadResult> Reads, long Revision)>> ReadSourcesAsync)
{
    /// <summary>
    /// A managed workflow run the caller already admitted for exactly <see cref="Workloads"/>. When set, the
    /// advisor uses it instead of admitting its own run, so the caller keeps its own admission responses.
    /// </summary>
    public ManagedRoleAdmission? Admission { get; init; }

    /// <summary>Receives each validated role result, in workflow order, with the packet it was validated against.</summary>
    public Action<AgentAdvisoryResult>? Validated { get; init; }

    /// <summary>Receives the managed run's final halt state and case revision.</summary>
    public AgentAdvisoryOutcome? Outcome { get; init; }

    /// <summary>Optional role sources the caller is also authorized to read.</summary>
    public IReadOnlyList<string> OptionalSources { get; init; } = [];

    internal AgentToolbox? ToolsOverride { get; init; }
    internal AgentIntegrationFixture? FixtureOverride { get; init; }
    internal VerifiedSyntheticFixturePacket? SyntheticFixture { get; init; }
    internal ManagedWorkflowTokenLedger? TokenLedger { get; init; }
    internal IManagedSupervisorClient? SupervisorClient { get; init; }
}

/// <summary>One validated role result and the governed reads its packet was built from.</summary>
public sealed record AgentAdvisoryResult(
    string Workload,
    string AgentVersion,
    JsonObject Input,
    JsonObject Output,
    IReadOnlyDictionary<string, GovernedSourceReadResult> Reads);

/// <summary>
/// How the managed run ended. <see cref="HaltCode"/> is set when a deadline, revision change or failure stopped
/// AI advice early; <see cref="Revision"/> is the case revision the advice was read at.
/// </summary>
public sealed class AgentAdvisoryOutcome
{
    public string? HaltCode { get; internal set; }
    public bool TimedOut { get; internal set; }
    /// <summary>The halt came from the model project rather than from the workflow's own guards.</summary>
    public bool Upstream { get; internal set; }
    public long Revision { get; internal set; }
}

/// <summary>Asks a human to decide the named L3 drafts of one fleet run. It carries identifiers only, never evidence text.</summary>
internal sealed record AgentApprovalAsk(string RunId, IReadOnlyList<string> ActionIds);

/// <summary>One human decision on one paused draft, sent after the decision endpoint's checks pass.</summary>
internal sealed record AgentApprovalDecision(string RunId, string ActionId, string Decision, string UserId, string Role, string Reason);

/// <summary>A fleet workflow paused at the approval port: its latest checkpoint and the open request.</summary>
internal sealed record AgentWorkflowPause(CheckpointInfo Checkpoint, ExternalRequest Request);

internal static class AgentFleetStepPlanner
{
    public static IReadOnlyList<string> EligibleNextSteps(IReadOnlySet<string> completed)
    {
        var independentSteps = AgentOrchestrator.Order.Take(2)
            .Where(step => !completed.Contains(step)).ToArray();
        if (independentSteps.Length > 0) return independentSteps;

        return new[] { AgentIds.CreditSanctions, AgentIds.ContractCompliance }
            .Where(step => !completed.Contains(step)).ToArray();
    }
}

/// <summary>
/// Runs the five specialists as an Agent Framework graph. Model proposals can order only currently eligible
/// independent steps; deterministic edges retain every dependency, sanctions hold and approval boundary.
/// </summary>
internal static class AgentFleetGraph
{
    public const string WorkflowName = "airline-fleet-return-readiness";
    public const string HoldExecutorId = "transition-hold";
    public const string ScreeningUnavailableRoute = "screening-unavailable-hold";
    public const string ApprovalPortId = "human-approval";
    public const string DecisionExecutorId = "approval-decision";

    private sealed record FleetSignal(
        string? NextStep,
        bool NeedsSelection,
        bool TransitionReady,
        bool HoldTransition);

    /// <summary>
    /// Runs the graph to the end or to the approval pause. <paramref name="approvals"/> is called once the transition
    /// step finishes and returns the drafts that still need a human decision, or <c>null</c> when none do.
    /// </summary>
    public static async Task<AgentWorkflowPause?> RunAsync(
        AgentRunContext context,
        IReadOnlyDictionary<string, ISpecialistAgent> specialists,
        AgentFleetAdvisor advisor,
        Func<AgentApprovalAsk?> approvals,
        CheckpointManager checkpoints,
        ILogger logger,
        Action<string, string>? reportProgress,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        var finished = false;
        var completed = new HashSet<string>(StringComparer.Ordinal);

        async Task<FleetSignal> ExecuteAsync(string agentId, string? route)
        {
            if (failure is not null) return new(null, false, false, false);
            try
            {
                reportProgress?.Invoke(agentId, "running");
                CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
                if (route is not null)
                {
                    context.Run.Route = route == HoldExecutorId && context.Run.ScreeningStatus != AgentScreeningStatuses.PotentialMatch
                        ? ScreeningUnavailableRoute : route;
                    context.Step(AgentIds.Supervisor, "route", context.Run.Route switch
                    {
                        ScreeningUnavailableRoute => "Graph route: transition hold (screening unavailable).",
                        HoldExecutorId => "Graph route: transition hold (open sanctions alert).",
                        _ => "Graph route: transition planning.",
                    });
                }
                var agent = specialists[agentId];
                context.Handoff(AgentIds.Supervisor, agentId, "task", $"Run {agent.Definition.Owns.ToLowerInvariant()}.");
                var rulesFailed = false;
                try
                {
                    await agent.ExecuteAsync(context, cancellationToken);
                    if (agentId == AgentIds.CreditSanctions)
                        context.Run.ScreeningStatus = context.Board.SanctionsAlert
                            ? AgentScreeningStatuses.PotentialMatch : AgentScreeningStatuses.Clear;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Agent {AgentId} failed for {CaseId}", agentId, context.Profile.CaseId);
                    if (agentId == AgentIds.CreditSanctions)
                    {
                        context.Run.ScreeningStatus = AgentScreeningStatuses.Unavailable;
                        context.Run.Agents.RemoveAll(summary => summary.AgentId == agentId);
                        for (var i = 0; i < context.Run.Handoffs.Count; i++)
                        {
                            var handoff = context.Run.Handoffs[i];
                            if (handoff.From == agentId && handoff.Topic == "counterparty-status")
                                context.Run.Handoffs[i] = handoff with { Summary = "Screening incomplete; any recorded potential matches remain open." };
                        }
                    }
                    context.Step(agentId, "error", "The agent failed; partial outputs may exist and the supervisor continued.");
                    context.Summarise(agent.Definition, "failed", "Agent failed; see trace.");
                    rulesFailed = true;
                    reportProgress?.Invoke(agentId, "failed");
                }
                await advisor.AdviseAsync(agentId, context.Run, context.Board, rulesFailed, cancellationToken);
                reportProgress?.Invoke(agentId, rulesFailed ? "failed" : "completed");
                completed.Add(agentId);

                var eligible = AgentFleetStepPlanner.EligibleNextSteps(completed);
                if (eligible.Count > 1) return new(null, true, false, false);
                if (eligible.Count == 1) return new(eligible[0], false, false, false);
                if (agentId is AgentIds.CreditSanctions or AgentIds.ContractCompliance)
                    return new(null, false, true, context.Run.ScreeningStatus != AgentScreeningStatuses.Clear);

                if (route is not null) finished = true;
                return new(null, false, false, false);
            }
            catch (Exception ex)
            {
                reportProgress?.Invoke(agentId, ex is OperationCanceledException ? "cancelled" : "failed");
                failure = ex;
                return new(null, false, false, false);
            }
        }

        var selection = new Func<FleetSignal, IWorkflowContext, CancellationToken, ValueTask<FleetSignal>>(
            async (_, _, _) =>
            {
                try
                {
                    var eligible = AgentFleetStepPlanner.EligibleNextSteps(completed);
                    var selected = await advisor.SelectNextStepAsync(eligible, cancellationToken);
                    RecordSupervisorSelection(context, selected);
                    return new(selected, false, false, false);
                }
                catch (Exception ex)
                {
                    failure = ex;
                    return new(null, false, false, false);
                }
            }).BindAsExecutor("supervisor-selection");

        var workflow = Build(
            agentId => new Func<FleetSignal, IWorkflowContext, CancellationToken, ValueTask<FleetSignal>>(async (_, _, _) =>
                await ExecuteAsync(agentId, null)).BindAsExecutor(agentId),
            executorId => new Func<FleetSignal, IWorkflowContext, CancellationToken, ValueTask<AgentApprovalAsk?>>(async (_, _, _) =>
            {
                await ExecuteAsync(AgentIds.TransitionPlanning, executorId);
                return failure is null ? approvals() : null;
            }).BindAsExecutor(executorId),
            NotResumed<AgentApprovalDecision, AgentApprovalAsk?>(DecisionExecutorId),
            selection);

        AgentWorkflowPause? pause = null;
        await using (var execution = await InProcessExecution.RunAsync(
                         workflow, new FleetSignal(null, false, false, false), checkpoints,
                         cancellationToken: cancellationToken))
        {
            if (failure is null && execution.OutgoingEvents.FirstOrDefault(e => e is ExecutorFailedEvent or WorkflowErrorEvent)
                    is { } error)
                failure = new InvalidOperationException($"The fleet workflow reported {error.GetType().Name}.");
            if (failure is null && await execution.GetStatusAsync(cancellationToken) == RunStatus.PendingRequests)
                pause = new(
                    execution.LastCheckpoint ?? throw new InvalidOperationException("The approval pause has no checkpoint."),
                    execution.OutgoingEvents.OfType<RequestInfoEvent>().Last().Request);
        }

        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        cancellationToken.ThrowIfCancellationRequested();
        if (!finished) throw new InvalidOperationException("The fleet workflow did not reach a transition executor.");
        return pause;
    }

    internal static void RecordSupervisorSelection(AgentRunContext context, string selectedStep)
    {
        if (context.Run.SupervisorCalls.LastOrDefault() is not { } call) return;
        context.Step(AgentIds.Supervisor, "next-step-selection", call.Status == "validated"
            ? $"Model supervisor selected {selectedStep} from the server-verified eligible steps."
            : $"Rules-only continuation selected {selectedStep}; the model proposal was not used ({call.ErrorCode ?? "unavailable"}).");
    }

    /// <summary>
    /// Resumes a paused workflow from its checkpoint with one decision. <paramref name="decide"/> runs as the decision
    /// executor and returns the drafts still awaiting a decision, or <c>null</c> when none remain. Returns the next
    /// pause, or <c>null</c> when the workflow finished.
    /// </summary>
    public static async Task<AgentWorkflowPause?> ResumeAsync(
        AgentWorkflowPause pause,
        AgentApprovalDecision decision,
        Func<AgentApprovalDecision, AgentApprovalAsk?> decide,
        CheckpointManager checkpoints,
        CancellationToken cancellationToken)
    {
        Exception? failure = null;
        var workflow = Build(
            NotResumed<FleetSignal, FleetSignal>,
            NotResumed<FleetSignal, AgentApprovalAsk?>,
            new Func<AgentApprovalDecision, IWorkflowContext, CancellationToken, ValueTask<AgentApprovalAsk?>>((value, _, _) =>
            {
                try
                {
                    return ValueTask.FromResult(decide(value));
                }
                catch (Exception ex)
                {
                    failure = ex;
                    return ValueTask.FromResult<AgentApprovalAsk?>(null);
                }
            }).BindAsExecutor(DecisionExecutorId),
            NotResumed<FleetSignal, FleetSignal>("supervisor-selection"));

        await using var execution = await InProcessExecution.ResumeAsync(workflow, pause.Checkpoint, checkpoints, cancellationToken);
        await execution.ResumeAsync([pause.Request.CreateResponse(decision)], cancellationToken);
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        cancellationToken.ThrowIfCancellationRequested();
        if (execution.OutgoingEvents.FirstOrDefault(e => e is ExecutorFailedEvent or WorkflowErrorEvent) is { } error)
            throw new InvalidOperationException($"The approval resume reported {error.GetType().Name}.");
        if (await execution.GetStatusAsync(cancellationToken) != RunStatus.PendingRequests) return null;
        var next = execution.OutgoingEvents.OfType<RequestInfoEvent>()
            .LastOrDefault(e => e.Request.RequestId != pause.Request.RequestId)?.Request
            ?? throw new InvalidOperationException("The approval resume did not raise the next request.");
        return new(execution.LastCheckpoint ?? throw new InvalidOperationException("The approval pause has no checkpoint."), next);
    }

    private static Workflow Build(
        Func<string, ExecutorBinding> step,
        Func<string, ExecutorBinding> terminal,
        ExecutorBinding decision,
        ExecutorBinding selection)
    {
        var records = step(AgentIds.RecordsDigitisation);
        var utilisation = step(AgentIds.UtilisationReserves);
        var credit = step(AgentIds.CreditSanctions);
        var contract = step(AgentIds.ContractCompliance);
        var planning = terminal(AgentIds.TransitionPlanning);
        var hold = terminal(HoldExecutorId);
        var approval = RequestPort.Create<AgentApprovalAsk, AgentApprovalDecision>(ApprovalPortId);

        return new WorkflowBuilder(selection)
            .WithName(WorkflowName)
            .AddEdge<FleetSignal>(selection, records, signal => signal is { NextStep: AgentIds.RecordsDigitisation })
            .AddEdge<FleetSignal>(selection, utilisation, signal => signal is { NextStep: AgentIds.UtilisationReserves })
            .AddEdge<FleetSignal>(records, utilisation, signal => signal is { NextStep: AgentIds.UtilisationReserves })
            .AddEdge<FleetSignal>(records, selection, signal => signal is { NeedsSelection: true })
            .AddEdge<FleetSignal>(utilisation, records, signal => signal is { NextStep: AgentIds.RecordsDigitisation })
            .AddEdge<FleetSignal>(utilisation, selection, signal => signal is { NeedsSelection: true })
            .AddEdge<FleetSignal>(selection, credit, signal => signal is { NextStep: AgentIds.CreditSanctions })
            .AddEdge<FleetSignal>(selection, contract, signal => signal is { NextStep: AgentIds.ContractCompliance })
            .AddEdge<FleetSignal>(credit, contract, signal => signal is { NextStep: AgentIds.ContractCompliance })
            .AddEdge<FleetSignal>(contract, credit, signal => signal is { NextStep: AgentIds.CreditSanctions })
            .AddEdge<FleetSignal>(credit, hold, signal => signal is { TransitionReady: true, HoldTransition: true })
            .AddEdge<FleetSignal>(credit, planning, signal => signal is { TransitionReady: true, HoldTransition: false })
            .AddEdge<FleetSignal>(contract, hold, signal => signal is { TransitionReady: true, HoldTransition: true })
            .AddEdge<FleetSignal>(contract, planning, signal => signal is { TransitionReady: true, HoldTransition: false })
            .AddEdge(hold, approval)
            .AddEdge(planning, approval)
            .AddEdge(approval, decision)
            .AddEdge(decision, approval)
            .Build();
    }

    /// <summary>A placeholder for an executor that must not run in this phase of the workflow.</summary>
    private static ExecutorBinding NotResumed<TIn, TOut>(string executorId) =>
        new Func<TIn, IWorkflowContext, CancellationToken, ValueTask<TOut>>((_, _, _) =>
            throw new InvalidOperationException($"Executor {executorId} does not run in this workflow phase."))
            .BindAsExecutor(executorId);
}

/// <summary>
/// Requests and records advisory AI output for one fleet run. Every role invocation goes through
/// <see cref="ManagedRoleInvoker"/>, so the managed workflow run store holds the per-run log. AI failures never
/// change rule results; they only set the advisory status.
/// </summary>
internal sealed class AgentFleetAdvisor
{
    private readonly AgentRun _run;
    private readonly ManagedRoleInvoker _invoker;
    private readonly IManagedWorkflowRunStore _runs;
    private readonly IManagedSupervisorClient? _supervisor;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly HashSet<string> _requested = new(StringComparer.Ordinal);
    private readonly HashSet<string> _admitted = new(StringComparer.Ordinal);
    private readonly List<(string Role, JsonObject Output)> _validated = [];
    private ManagedWorkflowTokenLedger _tokenLedger = new();
    private ManagedWorkflowRunSnapshot? _snapshot;
    private IReadOnlyDictionary<string, ManagedAgentTarget> _targets = new Dictionary<string, ManagedAgentTarget>();
    private Dictionary<string, GovernedSourceReadResult> _reads = new(StringComparer.Ordinal);
    private ManagedRoleRequestContext? _context;
    private AgentAdvisoryRequest? _request;
    private CancellationTokenSource? _deadline;
    private long _revision;
    private int _sequence;
    private int _supervisorSequence;
    private (string Status, string Code, bool TimedOut)? _halt;
    private bool _completed;
    private bool _upstream;

    private AgentFleetAdvisor(AgentRun run, ManagedRoleInvoker invoker, IManagedWorkflowRunStore runs,
        IManagedSupervisorClient? supervisor, TimeProvider time, ILogger logger)
    {
        _run = run;
        _invoker = invoker;
        _runs = runs;
        _supervisor = supervisor;
        _time = time;
        _logger = logger;
    }

    private bool Active => _snapshot is not null;

    /// <summary>
    /// Admits one managed workflow run for the authorized roles and reads their sources. Sets the run's AI status
    /// to <c>not-requested</c>, <c>not-configured</c> or <c>limit-reached</c> when no call can be made.
    /// </summary>
    public static async Task<AgentFleetAdvisor> StartAsync(
        AgentRun run,
        AgentAdvisoryRequest? request,
        ManagedRoleInvoker invoker,
        IManagedWorkflowRunStore runs,
        TimeProvider time,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var advisor = new AgentFleetAdvisor(run, invoker, runs, request?.SupervisorClient, time, logger);
        run.AiStatus = AgentAdvisoryStatuses.NotRequested;
        if (request is null) return advisor;
        var roles = AgentOrchestrator.Order
            .Where(role => request.Workloads.Contains(role, StringComparer.Ordinal))
            .Select(role => ManagedAgentDefinitionCatalog.Roles.Single(definition => definition.Workload == role))
            .ToArray();
        if (roles.Length == 0) return advisor;

        foreach (var role in roles) advisor._requested.Add(role.Workload);
        advisor._request = request;
        if (request.SyntheticFixture is { } packet)
        {
            run.VerifiedJourneyId = packet.Identity.JourneyId;
            run.VerifiedFixtureVersion = packet.Identity.FixtureVersion;
            run.VerifiedFixturePackDigest = packet.Identity.PackDigest;
            run.VerifiedFixtureRoles = Array.AsReadOnly(roles.Select(role => role.Workload).ToArray());
        }
        advisor._tokenLedger = request.TokenLedger ?? new ManagedWorkflowTokenLedger();
        advisor._revision = request.Revision;
        if (request.Outcome is { } outcome) outcome.Revision = request.Revision;
        advisor._context = new ManagedRoleRequestContext(request.UserId, run.CaseId,
            () => request.EnsureCurrent(advisor._revision));
        ManagedRoleAdmission admission;
        try
        {
            admission = request.Admission
                ?? await invoker.AdmitAsync(advisor._context, roles, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Fleet AI admission failed for {CaseId}", run.CaseId);
            run.AiStatus = AgentAdvisoryStatuses.Unavailable;
            return advisor;
        }
        if (admission.Run is null)
        {
            run.AiStatus = admission.Status switch
            {
                ManagedRoleInvocationStatus.NotConfigured => AgentAdvisoryStatuses.NotConfigured,
                ManagedRoleInvocationStatus.LimitReached => AgentAdvisoryStatuses.LimitReached,
                _ => AgentAdvisoryStatuses.Unavailable,
            };
            return advisor;
        }

        advisor._snapshot = admission.Run;
        advisor._targets = admission.Targets;
        foreach (var role in roles) advisor._admitted.Add(role.Workload);
        run.AiRunId = admission.Run.RunId;
        advisor._deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        advisor._deadline.CancelAfter(ManagedWorkflowLimits.MaxElapsed);
        await advisor.GuardAsync(async token =>
        {
            var sources = roles.SelectMany(role => ManagedWorkflowEvidenceProjector.SourcesFor(role.Workload))
                .Concat(request.OptionalSources)
                .Distinct(StringComparer.Ordinal).ToArray();
            (advisor._reads, advisor._revision) = await request.ReadSourcesAsync(sources, advisor._revision, token);
        }, cancellationToken);
        return advisor;
    }

    public async Task<string> SelectNextStepAsync(
        IReadOnlyList<string> eligibleSteps,
        CancellationToken cancellationToken)
    {
        if (eligibleSteps.Count == 0
            || eligibleSteps.Distinct(StringComparer.Ordinal).Count() != eligibleSteps.Count
            || eligibleSteps.Any(step => !AgentOrchestrator.Order.Contains(step, StringComparer.Ordinal)))
            throw new InvalidOperationException("The fleet step planner produced an invalid eligible set.");

        var fallback = eligibleSteps[0];
        var strictSyntheticJourney = _request?.SyntheticFixture is not null;
        if (eligibleSteps.Count == 1
            || (!strictSyntheticJourney && (_supervisor is null || !Active)))
            return fallback;

        var sequence = ++_supervisorSequence;
        if (sequence > ManagedWorkflowLimits.MaxSupervisorCalls)
            return RecordRulesOnly(sequence, fallback, "supervisor_call_limit", null);
        if (_supervisor is null)
            return RecordRulesOnly(sequence, fallback, "supervisor_client_unavailable", null);
        if (!Active || _context is null || _deadline is null)
            return RecordRulesOnly(sequence, fallback, "supervisor_workflow_unavailable", null);
        if (_halt is { Status: AgentAdvisoryStatuses.Stale } stale)
        {
            if (strictSyntheticJourney) throw new ManagedWorkflowException(stale.Code);
            return RecordRulesOnly(sequence, fallback, stale.Code, null);
        }
        if (_halt is { } halted)
            return RecordRulesOnly(sequence, fallback, halted.Code, null);

        var result = await _supervisor.ProposeNextStepAsync(
            _run.RunId, _run.CaseId, sequence, eligibleSteps, _context, _tokenLedger, _deadline.Token);
        if (_deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _halt = (AgentAdvisoryStatuses.Unavailable, "workflow_deadline_exceeded", true);
            if (strictSyntheticJourney) throw new ManagedWorkflowException("workflow_deadline_exceeded");
            return RecordRulesOnly(sequence, fallback, "workflow_deadline_exceeded", null);
        }
        if (result.Status == "stale")
        {
            var code = result.ErrorCode ?? "workflow_case_changed";
            _halt = (AgentAdvisoryStatuses.Stale, code, false);
            if (strictSyntheticJourney) throw new ManagedWorkflowException(code);
            return RecordRulesOnly(sequence, fallback, code, result);
        }
        if (cancellationToken.IsCancellationRequested)
            cancellationToken.ThrowIfCancellationRequested();

        try
        {
            _context.EnsureCurrent();
        }
        catch (ManagedWorkflowException exception)
        {
            _halt = (AgentAdvisoryStatuses.Stale, exception.Code, false);
            if (strictSyntheticJourney) throw;
            return RecordRulesOnly(sequence, fallback, exception.Code, null);
        }

        if (result.Status == "validated"
            && result.ProposedStep is { } proposed
            && eligibleSteps.Contains(proposed, StringComparer.Ordinal))
        {
            _run.SupervisorCalls.Add(new AgentSupervisorCall(sequence, "validated", proposed, proposed, null,
                result.InputTokenEstimate, result.OutputTokens, result.Deployment, result.Model,
                result.ModelVersion, result.ModelConfiguration, result.CallIdentity));
            return proposed;
        }

        return RecordRulesOnly(sequence, fallback, result.ErrorCode ?? "supervisor_proposal_rejected", result);
    }

    /// <summary>Requests advice for one role after its rules ran, and records the role's advisory entry.</summary>
    public async Task AdviseAsync(string role, AgentRun run, AgentBlackboard board, bool rulesFailed,
        CancellationToken cancellationToken)
    {
        if (!_requested.Contains(role))
        {
            Add(role, AgentAdvisoryStatuses.NotRequested, null);
            return;
        }
        if (!Active)
        {
            Add(role, _run.AiStatus, null);
            return;
        }
        if (_halt is { } halted)
        {
            Add(role, halted.Status, halted.Code);
            return;
        }
        if (rulesFailed)
        {
            await GuardAsync(async token =>
            {
                if (!await _runs.UpdateRoleAsync(_snapshot!.RunId, _context!.UserId, _context.CaseId, role, "failed",
                        null, null, "role_rules_failed", _time.GetUtcNow(), token))
                    throw new InvalidOperationException("Managed workflow role state could not be updated.");
            }, cancellationToken);
            Add(role, AgentAdvisoryStatuses.NotRequested, "role_rules_failed");
            return;
        }

        ManagedRoleInvocationResult? result = null;
        string? refusedStatus = null;
        string? refusedCode = null;
        await GuardAsync(async token =>
        {
            var definition = ManagedAgentDefinitionCatalog.Roles.Single(item => item.Workload == role);
            var documents = role == AgentIds.RecordsDigitisation ? Documents(board) : [];
            var prior = PriorFindings(role);
            var preparation = await _invoker.PrepareAsync(_snapshot!, _context!, definition, _targets[role],
                () =>
                {
                    var input = ManagedWorkflowEvidenceProjector.CreateInput(role, run.CaseId, _reads, documents, prior);
                    if (_request?.SyntheticFixture is { } packet)
                        VerifiedSyntheticJourney.AttachProvenance(input, _reads, packet);
                    return input;
                },
                ++_sequence, token);
            if (preparation.Prepared is not { } prepared)
            {
                refusedStatus = preparation.Status ?? ManagedRoleInvocationStatus.Unavailable;
                refusedCode = preparation.ErrorCode;
                return;
            }
            if (!_tokenLedger.TryReserveCall(prepared.InputTokens, out var outputReservation, out var limitCode))
            {
                if (!await _runs.UpdateRoleAsync(_snapshot!.RunId, _context!.UserId, _context.CaseId, role, "failed",
                        prepared.InputTokens, null, limitCode, _time.GetUtcNow(), token))
                    throw new InvalidOperationException("Managed workflow role state could not be updated.");
                _context.EnsureCurrent();
                refusedStatus = ManagedRoleInvocationStatus.LimitReached;
                refusedCode = limitCode;
                return;
            }
            result = await _invoker.InvokeAsync(prepared, _snapshot!, _context!, _tokenLedger.OutputTokens, token,
                CancellationToken.None, outputReservation);
            if (result.Output is { } validatedOutput)
                _request?.Validated?.Invoke(new AgentAdvisoryResult(role, result.AgentVersion, prepared.Input,
                    validatedOutput, _reads));
        }, cancellationToken);

        if (_halt is { } stopped)
        {
            Add(role, stopped.Status, stopped.Code);
            return;
        }
        if (result is null)
        {
            Add(role, refusedStatus ?? ManagedRoleInvocationStatus.Unavailable, refusedCode);
            return;
        }
        if (result.Output is not { } output)
        {
            Add(role, result.Status, result.ErrorCode, result.AgentVersion);
            if (result.Status == ManagedRoleInvocationStatus.Stale) _halt = (AgentAdvisoryStatuses.Stale,
                result.ErrorCode ?? "workflow_case_changed", false);
            return;
        }

        _validated.Add((role, output));
        var claims = Claims(output);
        var ruleStatus = run.Agents.LastOrDefault(agent => agent.AgentId == role)?.Status;
        _run.Advisories.Add(new AgentAdvisory(role, ManagedRoleInvocationStatus.Validated, claims,
            claims.SelectMany(claim => claim.EvidenceIds).Distinct(StringComparer.Ordinal).ToArray(),
            Agreement(claims, ruleStatus), result.AgentVersion));
    }

    /// <summary>
    /// Records the managed workflow run's final outcome before the fleet run is reported as finished: <c>completed</c>
    /// when every admitted role validated, <c>failed</c> when none did, otherwise <c>partial</c>; a stale or
    /// timed-out run fails.
    /// </summary>
    public async Task FinishAsync()
    {
        if (!Active || _completed) return;
        _completed = true;
        if (_request?.Outcome is { } outcome)
        {
            outcome.HaltCode = _halt?.Code;
            outcome.TimedOut = _halt?.TimedOut ?? false;
            outcome.Upstream = _upstream;
            outcome.Revision = _revision;
        }
        try
        {
            string status;
            string? code;
            if (_halt is { } halted)
            {
                status = halted.TimedOut ? "timed_out" : "failed";
                code = halted.Code;
                _run.AiStatus = halted.Status == AgentAdvisoryStatuses.Stale
                    ? AgentAdvisoryStatuses.Stale
                    : AgentAdvisoryStatuses.Unavailable;
            }
            else
            {
                var allValidated = _admitted.All(role => _validated.Any(item => item.Role == role));
                status = allValidated ? "completed" : _validated.Count == 0 ? "failed" : "partial";
                code = status == "failed" ? "workflow_failed" : null;
                _run.AiStatus = allValidated
                    ? AgentAdvisoryStatuses.Completed
                    : _validated.Count == 0
                        ? AgentAdvisoryStatuses.Unavailable
                        : AgentAdvisoryStatuses.Partial;
                if (!allValidated) await FailUnfinishedRolesAsync("workflow_failed");
            }
            if (!await _runs.CompleteAsync(_snapshot!.RunId, _context!.UserId, _context.CaseId, status, code,
                    _time.GetUtcNow(), CancellationToken.None))
            {
                _logger.LogWarning("Fleet AI run {RunId} completion could not be recorded.", _snapshot.RunId);
                _run.AiStatus = AgentAdvisoryStatuses.Unavailable;
            }
        }
        finally
        {
            _deadline?.Dispose();
        }
    }

    /// <summary>Fails a still-running managed workflow run when the fleet run is abandoned.</summary>
    public async Task AbandonAsync(string errorCode)
    {
        if (!Active || _completed) return;
        _completed = true;
        try
        {
            var current = await _runs.ReadAsync(_snapshot!.RunId, _context!.UserId, _context.CaseId,
                CancellationToken.None);
            if (current?.Status == "running")
                await _runs.CompleteAsync(_snapshot.RunId, _context.UserId, _context.CaseId, "failed", errorCode,
                    _time.GetUtcNow(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Fleet AI run {RunId} could not be closed.", _snapshot!.RunId);
        }
        finally
        {
            _deadline?.Dispose();
        }
    }

    internal static string Agreement(IReadOnlyList<AgentAdvisoryClaim> claims, string? ruleStatus)
    {
        if (ruleStatus is null) return AgentAgreement.NotCompared;
        var aiStatus = claims.Any(claim => claim.Status == "supported") ? "supported"
            : claims.Any(claim => claim.Status == "uncertain") ? "uncertain"
            : "insufficient-evidence";
        var ruleEvidence = ruleStatus is "failed" or "blocked" ? "insufficient-evidence" : "supported";
        return aiStatus == ruleEvidence ? AgentAgreement.Agrees : AgentAgreement.Differs;
    }

    private async Task GuardAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        try
        {
            await action(_deadline!.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _halt ??= (AgentAdvisoryStatuses.Unavailable, "workflow_deadline_exceeded", true);
        }
        catch (ManagedWorkflowException ex)
        {
            _halt ??= (ManagedRoleInvocationStatus.FromErrorCode(ex.Code) == ManagedRoleInvocationStatus.Stale
                ? AgentAdvisoryStatuses.Stale
                : AgentAdvisoryStatuses.Unavailable, ex.Code, false);
        }
        catch (ManagedProjectException ex)
        {
            _upstream = _halt is null;
            _halt ??= (AgentAdvisoryStatuses.Unavailable, ex.Code, false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Fleet AI advice failed for {CaseId}", _run.CaseId);
            _halt ??= (AgentAdvisoryStatuses.Unavailable, "workflow_failed", false);
        }
    }

    private async Task FailUnfinishedRolesAsync(string errorCode)
    {
        var current = await _runs.ReadAsync(_snapshot!.RunId, _context!.UserId, _context.CaseId,
            CancellationToken.None);
        foreach (var role in current?.Roles.Where(role => role.Status is "queued" or "running") ?? [])
            await _runs.UpdateRoleAsync(_snapshot.RunId, _context.UserId, _context.CaseId, role.Workload, "failed",
                role.InputTokenEstimate, null, errorCode, _time.GetUtcNow(), CancellationToken.None);
    }

    private void Add(string role, string status, string? errorCode, string? agentVersion = null) =>
        _run.Advisories.Add(new AgentAdvisory(role, status, [], [], AgentAgreement.NotCompared, agentVersion, errorCode));

    private string RecordRulesOnly(
        int sequence,
        string selectedStep,
        string errorCode,
        ManagedSupervisorResult? result)
    {
        _run.SupervisorCalls.Add(new AgentSupervisorCall(sequence, "rules-only", result?.ProposedStep,
            selectedStep, errorCode, result?.InputTokenEstimate, result?.OutputTokens, result?.Deployment,
            result?.Model, result?.ModelVersion, result?.ModelConfiguration, result?.CallIdentity));
        return selectedStep;
    }

    private static IReadOnlyList<ManagedDocumentText> Documents(AgentBlackboard board)
    {
        var documents = new List<ManagedDocumentText>();
        var total = 0;
        foreach (var document in board.Documents)
        {
            if (document.Text.Length > ManagedWorkflowEvidenceProjector.MaxDocumentTextCharacters
                || document.Name.Length > 128 || documents.Any(item => item.DocumentId == document.Name))
                continue;
            if (total + document.Text.Length > ManagedWorkflowEvidenceProjector.MaxPacketDocumentTextCharacters) break;
            total += document.Text.Length;
            documents.Add(new ManagedDocumentText(document.Name, document.Text));
        }
        return documents;
    }

    private IReadOnlyList<ManagedPriorFinding> PriorFindings(string currentRole)
    {
        var findings = new List<ManagedPriorFinding>();
        foreach (var (role, output) in _validated)
        {
            if (!ManagedWorkflowEvidenceProjector.RunsBefore(role, currentRole)) continue;
            IReadOnlyList<ManagedPriorFinding> projected;
            try
            {
                projected = ManagedPriorFinding.FromValidatedOutput(role, output);
            }
            catch (ManagedWorkflowException)
            {
                continue;
            }
            findings.AddRange(projected.Where(finding =>
                finding.Status is "supported" or "uncertain" or "insufficient-evidence"
                && !string.IsNullOrWhiteSpace(finding.Statement) && finding.Statement.Length <= 1_000
                && finding.EvidenceIds.Count <= 8
                && (finding.Status != "supported" || finding.EvidenceIds.Count > 0)
                && finding.EvidenceIds.Distinct(StringComparer.Ordinal).Count() == finding.EvidenceIds.Count));
        }
        return findings.Take(ManagedWorkflowEvidenceProjector.MaxPriorFindings).ToArray();
    }

    private static IReadOnlyList<AgentAdvisoryClaim> Claims(JsonObject output) =>
        output["findings"] is JsonArray findings
            ? findings.OfType<JsonObject>().Select(finding => new AgentAdvisoryClaim(
                (string?)finding["statement"] ?? string.Empty,
                (string?)finding["status"] ?? "insufficient-evidence",
                finding["evidenceIds"] is JsonArray ids
                    ? ids.Select(id => (string?)id).OfType<string>().ToArray()
                    : [])).ToArray()
            : [];
}
