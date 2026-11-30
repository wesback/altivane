using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Evaluation;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Reviews;
using AirlineDemo.Api.SourceSystems;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace AirlineDemo.Api.Foundry;

public static class ManagedSpecialistEndpoints
{
    private const string WorkflowName = "managed-specialist-workflow";
    private static readonly JsonDocumentOptions RequestJsonOptions = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 8,
    };

    private sealed record SpecialistResult(
        string Workload,
        string AgentVersion,
        string EvidenceDisposition,
        JsonArray Evidence,
        JsonObject Output);

    private sealed record WorkflowExecutionResult(
        IReadOnlyList<SpecialistResult> Results,
        long CaseRevision);

    public static IEndpointRouteBuilder MapManagedSpecialistEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v{version:int}/cases/{caseId}/specialists/roles", GetRoleAvailability);
        app.MapPost("/api/v{version:int}/cases/{caseId}/specialists/runs", Start);
        app.MapGet("/api/v{version:int}/cases/{caseId}/specialists/runs/{runId:guid}", GetStatus);
        app.MapPost("/api/v{version:int}/cases/{caseId}/synthetic-journey/admissions", AdmitSyntheticJourney);
        app.MapPost("/api/v{version:int}/cases/{caseId}/synthetic-journey/runs", Start);
        return app;
    }

    private static async Task<IResult> AdmitSyntheticJourney(
        int version,
        string caseId,
        HttpContext http,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        AgentOrchestrator orchestrator,
        VerifiedSyntheticFixturePacket fixturePacket,
        ILogger<ManagedWorkflowRunSnapshot> logger)
    {
        if (version != 1 || http.Request.Query.Count != 0)
            return Error(StatusCodes.Status400BadRequest, "invalid_request");
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session))
            return DemoAuthEndpoints.AntiForgeryFailed();
        if (session.User.Role != "presenter")
            return Error(StatusCodes.Status403Forbidden, "forbidden");
        if (!string.Equals(caseId, VerifiedSyntheticJourney.AllowedCaseId, StringComparison.Ordinal))
            return Results.NotFound();

        var scope = TechnicalReviewPolicy.ScopeFor(cases, session.User.CaseScopes, caseId);
        if (scope is null) return Results.NotFound();
        if (orchestrator.IsApprovalPending(caseId))
            return Error(StatusCodes.Status409Conflict, "approval_pending");

        var firstByte = new byte[1];
        if (await http.Request.Body.ReadAsync(firstByte, http.RequestAborted) != 0)
            return Error(StatusCodes.Status400BadRequest, "invalid_request");

        var initialRevision = cases.Read(scope).Revision;
        var identity = fixturePacket.Identity;

        if (DemoAuthEndpoints.CurrentSession(http, sessions)?.Id != session.Id)
            return Error(StatusCodes.Status409Conflict, "workflow_session_changed");
        if (cases.Read(scope).Revision != initialRevision)
            return Error(StatusCodes.Status409Conflict, "workflow_case_changed");

        logger.LogInformation(
            "Synthetic journey admission: status=admitted role=presenter case={CaseId} fixture={FixtureId} revision={Revision}",
            caseId, identity!.JourneyId, initialRevision);

        return Results.Ok(new
        {
            contractVersion = 1,
            caseId,
            status = "admitted",
            fixture = new
            {
                identity = identity.JourneyId,
                fixtureVersion = identity.FixtureVersion,
                packDigest = identity.PackDigest,
            },
            roles = identity.Roles,
            humanDecisionRequired = true,
        });
    }

    private static IResult GetRoleAvailability(
        int version,
        string caseId,
        HttpContext http,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        IManagedProjectClient client)
    {
        if (version != 1 || http.Request.Query.Count != 0)
            return Error(StatusCodes.Status400BadRequest, "invalid_request");

        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (TechnicalReviewPolicy.ScopeFor(cases, session.User.CaseScopes, caseId) is null)
            return Results.NotFound();

        var roles = ManagedAgentDefinitionCatalog.Roles.Select(role =>
        {
            if (!ManagedWorkflowEvidenceProjector.SourcesFor(role.Workload)
                    .All(source => SourceReadEndpoints.Allowed(session.User.Role, source)))
                return new { workload = role.Workload, status = "unauthorized" };

            try
            {
                _ = client.Agent(role.Workload);
                return new { workload = role.Workload, status = "available" };
            }
            catch (ManagedProjectException exception) when (exception.Code == "managed_agent_unconfigured")
            {
                return new { workload = role.Workload, status = "unconfigured" };
            }
        }).ToArray();

        return Results.Ok(new { contractVersion = 1, caseId, roles });
    }

    private static async Task<IResult> Start(
        int version,
        string caseId,
        HttpContext http,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        IManagedWorkflowRunStore runs,
        ManagedRoleInvoker invoker,
        IManagedSupervisorClient supervisor,
        AgentOrchestrator orchestrator,
        GovernedSourceReader reader,
        SourceReadBudget readBudget,
        AgentToolbox toolbox,
        VerifiedSyntheticFixturePacket fixturePacket,
        SourceModeStore modes,
        ArrivalJourneyService arrival,
        TimeProvider time,
        ILogger<ManagedWorkflowRunSnapshot> logger,
        IHostEnvironment environment)
    {
        if (version != 1 || http.Request.Query.Count != 0)
            return Error(StatusCodes.Status400BadRequest, "invalid_request");
        if (!http.Request.HasJsonContentType())
            return Error(StatusCodes.Status415UnsupportedMediaType, "json_required");

        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session))
            return DemoAuthEndpoints.AntiForgeryFailed();

        var scope = TechnicalReviewPolicy.ScopeFor(cases, session.User.CaseScopes, caseId);
        if (scope is null) return Results.NotFound();

        string[] requestedWorkloads;
        try
        {
            requestedWorkloads = await ReadWorkloadsAsync(http.Request, http.RequestAborted);
        }
        catch (JsonException)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request");
        }
        if (!ManagedWorkflowLimits.RoleCountWithinLimits(requestedWorkloads.Length)
            || requestedWorkloads.Distinct(StringComparer.Ordinal).Count() != requestedWorkloads.Length)
            return Error(StatusCodes.Status400BadRequest, "invalid_roles");

        var definitions = ManagedAgentDefinitionCatalog.Roles;
        var selected = definitions.Where(role => requestedWorkloads.Contains(role.Workload, StringComparer.Ordinal)).ToArray();
        if (selected.Length != requestedWorkloads.Length)
            return Error(StatusCodes.Status400BadRequest, "invalid_roles");
        var verifiedSynthetic = session.User.Role == "presenter";
        if (verifiedSynthetic)
        {
            if (caseId != VerifiedSyntheticJourney.AllowedCaseId)
                return Results.NotFound();
            if (!requestedWorkloads.Order(StringComparer.Ordinal)
                    .SequenceEqual(fixturePacket.Identity.Roles.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                return Error(StatusCodes.Status403Forbidden, "forbidden");
        }
        else
        {
            foreach (var role in selected)
            foreach (var source in ManagedWorkflowEvidenceProjector.SourcesFor(role.Workload))
            {
                if (!SourceReadEndpoints.Allowed(session.User.Role, source))
                    return Error(StatusCodes.Status403Forbidden, "forbidden");
            }
        }

        if (orchestrator.IsApprovalPending(caseId))
            return Error(StatusCodes.Status409Conflict, "approval_pending");

        var initialState = cases.Read(scope);
        var admissionContext = new ManagedRoleRequestContext(session.User.Id, caseId,
            () => EnsureContext(http, sessions, cases, scope, session, caseId, initialState.Revision));
        var start = await invoker.AdmitAsync(admissionContext, selected, http.RequestAborted);
        if (start.Admission is null)
            return Error(StatusCodes.Status503ServiceUnavailable, start.ErrorCode ?? "workflow_unavailable");
        if (start.Admission != ManagedWorkflowAdmission.Started || start.Run is null)
            return start.Admission switch
            {
                ManagedWorkflowAdmission.ActiveWorkflow => Error(StatusCodes.Status409Conflict, "workflow_active"),
                ManagedWorkflowAdmission.RateLimited15Minutes => Error(StatusCodes.Status429TooManyRequests, "workflow_rate_limited"),
                ManagedWorkflowAdmission.RateLimited24Hours => Error(StatusCodes.Status429TooManyRequests, "workflow_rate_limited"),
                _ => Error(StatusCodes.Status503ServiceUnavailable, "workflow_unavailable"),
            };

        var run = start.Run;
        try
        {
            EnsureContext(http, sessions, cases, scope, session, caseId, initialState.Revision);
            WorkflowExecutionResult execution;
            if (orchestrator.CaseIds.Contains(caseId, StringComparer.Ordinal))
            {
                var outcome = new AgentAdvisoryOutcome();
                var verifiedReader = verifiedSynthetic
                    ? new VerifiedSyntheticSourceReader(fixturePacket, readBudget, time)
                    : null;
                var verifiedTools = verifiedSynthetic ? CreateVerifiedToolbox(fixturePacket, toolbox) : null;
                execution = await ExecuteFleetAsync(start, selected, http, session, sessions, cases, scope,
                    initialState.Revision, orchestrator, supervisor, reader, modes, arrival, time, logger, environment, outcome,
                    verifiedReader, verifiedTools, verifiedSynthetic ? fixturePacket : null);
                if (outcome.TimedOut)
                    return Error(StatusCodes.Status504GatewayTimeout, "workflow_deadline_exceeded");
                if (outcome.HaltCode is { } halt)
                    return Error(halt is "workflow_session_changed" or "workflow_case_changed"
                            ? StatusCodes.Status409Conflict
                            : outcome.Upstream ? StatusCodes.Status502BadGateway
                            : StatusCodes.Status503ServiceUnavailable,
                        halt);
            }
            else
            {
                execution = await ExecuteAsync(
                    run, selected, start.Targets, http, session, sessions, cases, scope, initialState.Revision,
                    invoker, reader, modes, arrival, time, logger, environment);
                var finalStatus = execution.Results.Count == selected.Length ? "completed"
                    : execution.Results.Count == 0 ? "failed"
                    : "partial";
                var finalError = finalStatus == "failed" ? "workflow_failed" : null;
                if (!await runs.CompleteAsync(run.RunId, session.User.Id, caseId, finalStatus,
                        finalError, time.GetUtcNow(), http.RequestAborted))
                    throw new InvalidOperationException("Managed workflow completion state could not be recorded.");
            }
            var results = execution.Results;
            EnsureContext(http, sessions, cases, scope, session, caseId, execution.CaseRevision);
            var snapshot = await runs.ReadAsync(run.RunId, session.User.Id, caseId, http.RequestAborted)
                ?? throw new InvalidOperationException("Managed workflow completion state could not be read.");
            EnsureContext(http, sessions, cases, scope, session, caseId, execution.CaseRevision);
            return Results.Ok(new
            {
                contractVersion = 1,
                caseId,
                runId = snapshot.RunId,
                status = snapshot.Status,
                roles = PublicRoleStatuses(snapshot.Roles),
                results,
            });
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            await CompleteFailedAsync(runs, run, session.User.Id, caseId, "timed_out",
                "workflow_deadline_exceeded", time);
            return Error(StatusCodes.Status504GatewayTimeout, "workflow_deadline_exceeded");
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            await CompleteFailedAsync(runs, run, session.User.Id, caseId, "failed",
                "workflow_request_cancelled", time);
            throw;
        }
        catch (AgentApprovalPendingException)
        {
            await CompleteFailedAsync(runs, run, session.User.Id, caseId, "failed", "approval_pending", time);
            return Error(StatusCodes.Status409Conflict, "approval_pending");
        }
        catch (ManagedWorkflowException exception)
        {
            await CompleteFailedAsync(runs, run, session.User.Id, caseId, "failed", exception.Code, time);
            return Error(exception.Code is "workflow_session_changed" or "workflow_case_changed"
                    ? StatusCodes.Status409Conflict
                    : StatusCodes.Status503ServiceUnavailable,
                exception.Code);
        }
        catch (ManagedProjectException exception)
        {
            await CompleteFailedAsync(runs, run, session.User.Id, caseId, "failed", exception.Code, time);
            return Error(StatusCodes.Status502BadGateway, exception.Code);
        }
        finally
        {
            var latest = await runs.ReadAsync(run.RunId, session.User.Id, caseId, CancellationToken.None);
            if (latest?.Status == "running")
                await CompleteFailedAsync(runs, run, session.User.Id, caseId, "failed", "workflow_failed", time);
        }
    }

    /// <summary>
    /// Runs a fleet case through the shared agent workflow with the run this endpoint already admitted, so the
    /// specialists log and the Agents screen record the same advisory run. The fleet completes the managed run.
    /// </summary>
    private static async Task<WorkflowExecutionResult> ExecuteFleetAsync(
        ManagedRoleAdmission admission,
        IReadOnlyList<ManagedAgentRoleDefinition> selected,
        HttpContext http,
        DemoSession session,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        CaseScope scope,
        long expectedRevision,
        AgentOrchestrator orchestrator,
        IManagedSupervisorClient supervisor,
        GovernedSourceReader reader,
        SourceModeStore modes,
        ArrivalJourneyService arrival,
        TimeProvider time,
        ILogger logger,
        IHostEnvironment environment,
        AgentAdvisoryOutcome outcome,
        VerifiedSyntheticSourceReader? verifiedReader = null,
        AgentToolbox? verifiedTools = null,
        VerifiedSyntheticFixturePacket? fixturePacket = null)
    {
        var results = new List<SpecialistResult>();
        var request = new AgentAdvisoryRequest(
            session.User.Id,
            selected.Select(role => role.Workload).ToArray(),
            expectedRevision,
            revision => EnsureContext(http, sessions, cases, scope, session, scope.CaseId, revision),
            (sources, revision, token) => verifiedReader is null
                ? ReadGovernedSourcesAsync(sources, http, session, sessions, cases, scope, revision, reader,
                    modes, arrival, time, logger, environment, token)
                : ReadVerifiedSyntheticSourcesAsync(sources, http, session, sessions, cases, scope, revision,
                    verifiedReader, modes, arrival, time, logger, environment, token))
        {
            Admission = admission,
            ToolsOverride = verifiedTools,
            FixtureOverride = fixturePacket?.ReadAgentFixture(),
            SyntheticFixture = fixturePacket,
            SupervisorClient = fixturePacket is null ? null : supervisor,
            Validated = result =>
            {
                var evidence = (JsonArray)result.Input["evidence"]!;
                results.Add(new SpecialistResult(result.Workload, result.AgentVersion,
                    EvidenceDisposition(result.Workload, evidence, result.Reads),
                    EvidenceReferences(evidence), result.Output));
            },
            Outcome = outcome,
        };
        _ = await orchestrator.RunAsync(scope.CaseId, $"specialists run by {session.User.Id}", request,
                http.RequestAborted)
            ?? throw new InvalidOperationException("The fleet case could not be run.");
        return new WorkflowExecutionResult(results, outcome.Revision);
    }

    private static AgentToolbox CreateVerifiedToolbox(
        VerifiedSyntheticFixturePacket packet,
        AgentToolbox existing) =>
        new(
            new TechnicalSource(),
            new FinanceSource(),
            new MaintenanceSource(),
            new ContractsSource(),
            new VerifiedSyntheticDocumentProcessor(packet),
            existing.RecordsPortal,
            existing.Watchlist,
            existing.Partners,
            existing.Outbox,
            existing.Time);

    private static async Task<WorkflowExecutionResult> ExecuteAsync(
        ManagedWorkflowRunSnapshot run,
        IReadOnlyList<ManagedAgentRoleDefinition> selected,
        IReadOnlyDictionary<string, ManagedAgentTarget> targets,
        HttpContext http,
        DemoSession session,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        CaseScope scope,
        long expectedRevision,
        ManagedRoleInvoker invoker,
        GovernedSourceReader reader,
        SourceModeStore modes,
        ArrivalJourneyService arrival,
        TimeProvider time,
        ILogger logger,
        IHostEnvironment environment)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        deadline.CancelAfter(ManagedWorkflowLimits.MaxElapsed);
        var cancellationToken = deadline.Token;
        (var reads, expectedRevision) = await ReadGovernedSourcesAsync(
            selected.SelectMany(role => ManagedWorkflowEvidenceProjector.SourcesFor(role.Workload)
                .Concat(ManagedWorkflowEvidenceProjector.OptionalSourcesFor(role.Workload)
                    .Where(source => SourceReadEndpoints.Allowed(session.User.Role, source)))),
            http, session, sessions, cases, scope, expectedRevision, reader, modes, arrival, time, logger, environment,
            cancellationToken);

        var revision = expectedRevision;
        var context = new ManagedRoleRequestContext(session.User.Id, scope.CaseId,
            () => EnsureContext(http, sessions, cases, scope, session, scope.CaseId, revision));
        var prepared = new List<ManagedPreparedRole>();
        var callSequence = 0;
        foreach (var role in selected)
        {
            callSequence++;
            var preparation = await invoker.PrepareAsync(run, context, role, targets[role.Workload],
                () => ManagedWorkflowEvidenceProjector.CreateInput(role.Workload, scope.CaseId, reads),
                callSequence, cancellationToken);
            if (preparation.Prepared is not null) prepared.Add(preparation.Prepared);
        }

        if (!await invoker.CheckAggregateInputAsync(run, context, prepared, cancellationToken))
            return new([], expectedRevision);

        var results = new List<SpecialistResult>();
        var outputCounts = new List<long>();
        var agents = prepared.Select(role => (AIAgent)new ManagedStatelessAIAgent(role.Definition.Workload,
            async token =>
            {
                var result = await invoker.InvokeAsync(role, run, context, outputCounts, cancellationToken, token);
                if (result.Output is null) return "{}";
                var evidence = (JsonArray)role.Input["evidence"]!;
                results.Add(new SpecialistResult(role.Definition.Workload, result.AgentVersion,
                    EvidenceDisposition(role.Definition.Workload, evidence, reads),
                    EvidenceReferences(evidence), result.Output));
                return result.Output.ToJsonString();
            })).ToArray();
        if (agents.Length > 0)
        {
            var workflow = AgentWorkflowBuilder.BuildSequential(WorkflowName, false, agents);
            await using var execution = await InProcessExecution.RunAsync(workflow,
                new ChatMessage(ChatRole.User, "Execute the prepared specialist roles."),
                cancellationToken: cancellationToken);
        }

        return new WorkflowExecutionResult(results, expectedRevision);
    }

    /// <summary>
    /// Reads each distinct source once for a managed workflow, revalidating the caller's session and case revision
    /// around every read and recording the read audit for arrival-enrolled cases. Returns the reads and the case
    /// revision after any audit writes.
    /// </summary>
    internal static Task<(Dictionary<string, GovernedSourceReadResult> Reads, long Revision)> ReadGovernedSourcesAsync(
        IEnumerable<string> sourceIds,
        HttpContext http,
        DemoSession session,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        CaseScope scope,
        long expectedRevision,
        GovernedSourceReader reader,
        SourceModeStore modes,
        ArrivalJourneyService arrival,
        TimeProvider time,
        ILogger logger,
        IHostEnvironment environment,
        CancellationToken cancellationToken)
        => ReadSourcesAsync(sourceIds, http, session, sessions, cases, scope, expectedRevision,
            (sessionId, caseId, sourceId, mode, requestedAt, token) =>
                reader.ReadAsync(sessionId, caseId, sourceId, null, mode, requestedAt, token),
            modes, arrival, time, logger, environment, cancellationToken);

    internal static Task<(Dictionary<string, GovernedSourceReadResult> Reads, long Revision)> ReadVerifiedSyntheticSourcesAsync(
        IEnumerable<string> sourceIds,
        HttpContext http,
        DemoSession session,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        CaseScope scope,
        long expectedRevision,
        VerifiedSyntheticSourceReader reader,
        SourceModeStore modes,
        ArrivalJourneyService arrival,
        TimeProvider time,
        ILogger logger,
        IHostEnvironment environment,
        CancellationToken cancellationToken)
    {
        if (session.User.Role != "presenter" || scope.CaseId != VerifiedSyntheticJourney.AllowedCaseId)
            throw new ManagedWorkflowException("fixture_access_denied");
        return ReadSourcesAsync(sourceIds, http, session, sessions, cases, scope, expectedRevision,
            reader.ReadAsync, modes, arrival, time, logger, environment, cancellationToken);
    }

    private static async Task<(Dictionary<string, GovernedSourceReadResult> Reads, long Revision)> ReadSourcesAsync(
        IEnumerable<string> sourceIds,
        HttpContext http,
        DemoSession session,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        CaseScope scope,
        long expectedRevision,
        Func<string, string, string, string, DateTimeOffset, CancellationToken, Task<GovernedSourceReadResult>> read,
        SourceModeStore modes,
        ArrivalJourneyService arrival,
        TimeProvider time,
        ILogger logger,
        IHostEnvironment environment,
        CancellationToken cancellationToken)
    {
        var reads = new Dictionary<string, GovernedSourceReadResult>(StringComparer.Ordinal);
        foreach (var sourceId in sourceIds.Distinct(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureContext(http, sessions, cases, scope, session, scope.CaseId, expectedRevision);
            var caseState = cases.Read(scope);
            var startedAt = Stopwatch.GetTimestamp();
            var outcome = await read(session.Id, scope.CaseId, sourceId,
                modes.ModesFor(caseState)[sourceId], time.GetUtcNow(), cancellationToken);
            EnsureContext(http, sessions, cases, scope, session, scope.CaseId, expectedRevision);
            SourceReadEndpoints.LogOutcome(outcome, logger, environment, scope.CaseId, startedAt);
            if (arrival.IsEnrolled(caseState))
            {
                var auditFailure = SourceReadEndpoints.RecordReadAudit(scope, session, outcome, arrival,
                    logger, environment, scope.CaseId, startedAt);
                if (auditFailure is not null) throw new ManagedWorkflowException("audit_write_failed");
                var auditedRevision = cases.Read(scope).Revision;
                if (auditedRevision != expectedRevision + 1)
                    throw new ManagedWorkflowException("workflow_case_changed");
                expectedRevision = auditedRevision;
            }
            EnsureContext(http, sessions, cases, scope, session, scope.CaseId, expectedRevision);
            reads.Add(sourceId, outcome);
        }
        return (reads, expectedRevision);
    }

    private static async Task<IResult> GetStatus(
        int version,
        string caseId,
        Guid runId,
        HttpContext http,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        IManagedWorkflowRunStore runs,
        CancellationToken cancellationToken)
    {
        if (version != 1 || http.Request.Query.Count != 0 || runId == Guid.Empty)
            return Error(StatusCodes.Status400BadRequest, "invalid_request");
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        var scope = TechnicalReviewPolicy.ScopeFor(cases, session.User.CaseScopes, caseId);
        if (scope is null) return Results.NotFound();
        var snapshot = await runs.ReadAsync(runId, session.User.Id, caseId, cancellationToken);
        return snapshot is null
            ? Results.NotFound()
            : Results.Ok(new { contractVersion = 1, caseId, runId, status = snapshot.Status,
                snapshot.StartedAt, snapshot.UpdatedAt, snapshot.CompletedAt, snapshot.ErrorCode,
                roles = PublicRoleStatuses(snapshot.Roles) });
    }

    private static object PublicRoleStatuses(IReadOnlyList<ManagedWorkflowRoleStatus> roles) =>
        roles.Select(role => new
        {
            workload = role.Workload,
            status = role.Status,
            agentVersion = role.AgentVersion,
            inputTokenEstimate = role.InputTokenEstimate,
            outputTokens = role.OutputTokens,
            errorCode = role.ErrorCode,
        }).ToArray();

    private static string EvidenceDisposition(
        string workload,
        JsonArray evidence,
        IReadOnlyDictionary<string, GovernedSourceReadResult> reads)
    {
        var sourceRecordCount = ManagedWorkflowEvidenceProjector.SourcesFor(workload)
            .Concat(ManagedWorkflowEvidenceProjector.OptionalSourcesFor(workload).Where(reads.ContainsKey))
            .Sum(sourceId => reads[sourceId].Count);
        var sourceEvidenceCount = evidence.OfType<JsonObject>()
            .Count(item => (string?)item["sourceId"] != ManagedWorkflowEvidenceProjector.DocumentSourceId);
        return sourceEvidenceCount switch
        {
            0 when sourceRecordCount == 0 => "empty",
            0 => "filtered",
            _ when sourceEvidenceCount < sourceRecordCount => "partially-filtered",
            _ => "available",
        };
    }

    private static JsonArray EvidenceReferences(JsonArray evidence)
    {
        var references = new JsonArray();
        foreach (var item in evidence.OfType<JsonObject>())
        {
            references.Add(new JsonObject
            {
                ["evidenceId"] = item["evidenceId"]?.DeepClone(),
                ["sourceId"] = item["sourceId"]?.DeepClone(),
                ["recordId"] = item["recordId"]?.DeepClone(),
                ["recordVersion"] = item["recordVersion"]?.DeepClone(),
            });
        }
        return references;
    }

    private static async Task<string[]> ReadWorkloadsAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var document = await JsonDocument.ParseAsync(request.Body, RequestJsonOptions, cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException();
        var properties = document.RootElement.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "roles"
            || properties[0].Value.ValueKind != JsonValueKind.Array
            || !ManagedWorkflowLimits.RoleCountWithinLimits(properties[0].Value.GetArrayLength()))
            throw new JsonException();
        var roles = new List<string>();
        foreach (var item in properties[0].Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                throw new JsonException();
            roles.Add(item.GetString()!);
        }
        return roles.ToArray();
    }

    internal static void EnsureContext(
        HttpContext http,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        CaseScope scope,
        DemoSession session,
        string caseId,
        long expectedRevision)
    {
        var current = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (current is null || current.Id != session.Id || current.User.Id != session.User.Id
            || current.User.Role != session.User.Role)
            throw new ManagedWorkflowException("workflow_session_changed");
        var currentScope = TechnicalReviewPolicy.ScopeFor(cases, current.User.CaseScopes, caseId);
        if (currentScope is null || cases.Read(currentScope).Revision != expectedRevision)
            throw new ManagedWorkflowException("workflow_case_changed");
    }

    private static async Task CompleteFailedAsync(
        IManagedWorkflowRunStore runs,
        ManagedWorkflowRunSnapshot run,
        string userId,
        string caseId,
        string status,
        string errorCode,
        TimeProvider time)
    {
        if (!await runs.CompleteAsync(run.RunId, userId, caseId, status, errorCode,
                time.GetUtcNow(), CancellationToken.None))
        {
            var current = await runs.ReadAsync(run.RunId, userId, caseId, CancellationToken.None);
            if (current?.Status == "running")
                throw new InvalidOperationException("Managed workflow failure state could not be recorded.");
        }
    }

    private static IResult Error(int status, string code) =>
        Results.Json(new { contractVersion = 1, error = new { code } }, statusCode: status);
}
