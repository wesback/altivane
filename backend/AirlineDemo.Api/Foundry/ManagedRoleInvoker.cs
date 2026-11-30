using System.Text.Json.Nodes;
using AirlineDemo.Api.Evaluation;

namespace AirlineDemo.Api.Foundry;

/// <summary>
/// Identifies the caller and case for one guarded role invocation. <see cref="EnsureCurrent"/> must throw
/// <see cref="ManagedWorkflowException"/> with <c>workflow_session_changed</c> or <c>workflow_case_changed</c>
/// when the caller's session, case scope, or expected case revision is no longer current.
/// </summary>
public sealed record ManagedRoleRequestContext(string UserId, string CaseId, Action EnsureCurrent);

public static class ManagedRoleInvocationStatus
{
    public const string Validated = "validated";
    public const string NotConfigured = "not-configured";
    public const string Unavailable = "unavailable";
    public const string LimitReached = "limit-reached";
    public const string Filtered = "filtered";
    public const string Rejected = "rejected";
    public const string Stale = "stale";

    public static string FromErrorCode(string code) => code switch
    {
        "managed_agent_unconfigured" => NotConfigured,
        "managed_content_filtered" => Filtered,
        "workflow_session_changed" or "workflow_case_changed" or "managed_agent_changed" => Stale,
        "role_input_token_limit" or "workflow_input_token_limit" or "workflow_output_token_limit"
            or "managed_response_token_limit" or "document_text_limit" or "source_record_limit"
            or "workflow_active" or "workflow_rate_limited" => LimitReached,
        "managed_response_invalid" or "managed_response_authority_violation" or "prior_finding_invalid"
            or "source_evidence_invalid" or "source_evidence_not_current" or "source_payload_invalid"
            or "managed_request_invalid" or "workflow_correlation_invalid" => Rejected,
        _ => Unavailable,
    };
}

public sealed record ManagedRoleAdmission(
    string Status,
    string? ErrorCode,
    ManagedWorkflowAdmission? Admission,
    ManagedWorkflowRunSnapshot? Run,
    IReadOnlyDictionary<string, ManagedAgentTarget> Targets);

public sealed record ManagedPreparedRole(
    ManagedAgentRoleDefinition Definition,
    ManagedAgentTarget Target,
    JsonObject Input,
    IReadOnlySet<string> EvidenceIds,
    ManagedAgentSubmission Submission,
    GatewayCorrelation Correlation,
    int InputTokens);

public sealed record ManagedRolePreparation(ManagedPreparedRole? Prepared, string? Status, string? ErrorCode);

public sealed record ManagedRoleInvocationResult(
    string Workload,
    string Status,
    string? ErrorCode,
    string AgentVersion,
    JsonObject? Output,
    long? OutputTokens);

/// <summary>
/// Invokes one Foundry managed specialist role with the shared guards: admission limits, context revalidation
/// around every await, agent identity checks, token limits, response validation, and run-store status updates.
/// Role failures are recorded on the run and returned as an advisory status; they never throw except for
/// cancellation, tokenizer unavailability, and run-store write failures.
/// </summary>
public sealed class ManagedRoleInvoker(
    IManagedWorkflowRunStore runs,
    IManagedProjectClient client,
    IManagedRequestTokenizer tokenizer,
    IConfiguration configuration,
    TimeProvider time)
{
    /// <summary>
    /// Resolves each role's configured agent, then admits one workflow run for the caller. Returns
    /// <c>not-configured</c> without touching the run store when any role is unconfigured, and
    /// <c>limit-reached</c> when admission is refused. No model call is made here.
    /// </summary>
    public async Task<ManagedRoleAdmission> AdmitAsync(
        ManagedRoleRequestContext context,
        IReadOnlyList<ManagedAgentRoleDefinition> roles,
        CancellationToken cancellationToken)
    {
        var targets = new Dictionary<string, ManagedAgentTarget>(StringComparer.Ordinal);
        try
        {
            foreach (var role in roles) targets.Add(role.Workload, client.Agent(role.Workload));
        }
        catch (ManagedProjectException exception)
        {
            return new(ManagedRoleInvocationStatus.FromErrorCode(exception.Code), exception.Code, null, null, targets);
        }

        var initialRoles = roles.Select(role =>
        {
            var target = targets[role.Workload];
            return new ManagedWorkflowRoleStatus(role.Workload, "queued", target.Name, target.Version,
                target.ConfigurationId, null, null, null);
        }).ToArray();
        var start = await runs.TryStartAsync(context.UserId, context.CaseId, initialRoles, time.GetUtcNow(),
            cancellationToken);
        if (start.Admission != ManagedWorkflowAdmission.Started || start.Run is null)
        {
            var status = start.Admission is ManagedWorkflowAdmission.ActiveWorkflow
                or ManagedWorkflowAdmission.RateLimited15Minutes or ManagedWorkflowAdmission.RateLimited24Hours
                ? ManagedRoleInvocationStatus.LimitReached
                : ManagedRoleInvocationStatus.Unavailable;
            return new(status, null, start.Admission, null, targets);
        }

        return new("started", null, start.Admission, start.Run, targets);
    }

    /// <summary>
    /// Builds the stateless submission for one role and checks its identity, correlation, and per-role input
    /// token limit. <paramref name="createInput"/> builds the role's evidence packet; a packet that fails its
    /// bounds or validation refuses only that role. A refused role is marked failed on the run and returned with its advisory status.
    /// </summary>
    public async Task<ManagedRolePreparation> PrepareAsync(
        ManagedWorkflowRunSnapshot run,
        ManagedRoleRequestContext context,
        ManagedAgentRoleDefinition role,
        ManagedAgentTarget expectedTarget,
        Func<JsonObject> createInput,
        int callSequence,
        CancellationToken cancellationToken)
    {
        try
        {
            var input = createInput();
            var inputMessage = new JsonArray(new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "input_text",
                    ["text"] = input.ToJsonString(),
                }),
            });
            var callIdentity = $"call-{run.RunId:N}-{callSequence}";
            var submission = client.PrepareStatelessResponse(role.Workload, inputMessage,
                ManagedWorkflowLimits.MaxOutputTokensPerRole, callIdentity);
            if (submission.Target != expectedTarget)
                throw new ManagedWorkflowException("managed_agent_changed");
            var tokenCount = tokenizer.CountTokens(configuration["ModelGateway:Model"] ?? "",
                submission.SerializedBody);
            var correlation = new GatewayCorrelation("managed-workflow", $"run-{run.RunId:N}",
                "managed-agents", context.CaseId, submission.Target.ConfigurationId, "schema-v2", callIdentity);
            try
            {
                ModelGatewayTokenomics.ValidateCorrelation(correlation);
            }
            catch (ArgumentException)
            {
                throw new ManagedWorkflowException("workflow_correlation_invalid");
            }
            if (tokenCount > ManagedWorkflowLimits.MaxInputTokensPerRole)
            {
                await UpdateRoleAsync(run, context, role.Workload, "failed", tokenCount, null,
                    "role_input_token_limit", cancellationToken);
                context.EnsureCurrent();
                return Refused("role_input_token_limit");
            }

            return new(new ManagedPreparedRole(role, submission.Target, input,
                ManagedWorkflowEvidenceProjector.EvidenceIds(input), submission, correlation, tokenCount), null, null);
        }
        catch (ManagedWorkflowException exception) when (exception.Code != "tokenizer_unavailable")
        {
            await UpdateRoleAsync(run, context, role.Workload, "failed", null, null, exception.Code, cancellationToken);
            context.EnsureCurrent();
            return Refused(exception.Code);
        }
        catch (ManagedProjectException exception)
        {
            await UpdateRoleAsync(run, context, role.Workload, "failed", null, null, exception.Code, cancellationToken);
            context.EnsureCurrent();
            return Refused(exception.Code);
        }
    }

    /// <summary>
    /// Applies the aggregate input token limit. When exceeded, every prepared role is marked failed and
    /// <see langword="false"/> is returned so no model call is made.
    /// </summary>
    public async Task<bool> CheckAggregateInputAsync(
        ManagedWorkflowRunSnapshot run,
        ManagedRoleRequestContext context,
        IReadOnlyList<ManagedPreparedRole> prepared,
        CancellationToken cancellationToken)
    {
        if (prepared.Count == 0
            || ManagedWorkflowLimits.InputTokenCountsWithinLimits(prepared.Select(role => role.InputTokens).ToArray()))
            return true;

        foreach (var role in prepared)
        {
            await UpdateRoleAsync(run, context, role.Definition.Workload, "failed", role.InputTokens, null,
                "workflow_input_token_limit", cancellationToken);
            context.EnsureCurrent();
        }
        return false;
    }

    /// <summary>
    /// Submits one prepared role, validates the response against its own evidence, and records the outcome.
    /// <paramref name="outputCounts"/> is the run's accepted output token ledger; a validated result is added to
    /// it. A late result for a run or case that is no longer current is discarded and reported as <c>stale</c>.
    /// </summary>
    public async Task<ManagedRoleInvocationResult> InvokeAsync(
        ManagedPreparedRole role,
        ManagedWorkflowRunSnapshot run,
        ManagedRoleRequestContext context,
        IList<long> outputCounts,
        CancellationToken workflowToken,
        CancellationToken agentToken,
        int? outputReservation = null)
    {
        using var token = CancellationTokenSource.CreateLinkedTokenSource(workflowToken, agentToken);
        JsonObject? response = null;
        try
        {
            context.EnsureCurrent();
            if (client.Agent(role.Definition.Workload) != role.Target)
                throw new ManagedWorkflowException("managed_agent_changed");
            if (!await runs.UpdateRoleAsync(run.RunId, context.UserId, context.CaseId,
                    role.Definition.Workload, "running", role.InputTokens, null, null,
                    time.GetUtcNow(), token.Token))
                throw new InvalidOperationException("Managed workflow role state could not be updated.");
            context.EnsureCurrent();

            token.Token.ThrowIfCancellationRequested();
            response = await client.SubmitStatelessResponseAsync(role.Submission, role.Correlation, token.Token);
            context.EnsureCurrent();
            var validated = ManagedWorkflowResponseValidator.Validate(response, role.Target,
                role.Definition.Workload, role.EvidenceIds);
            var outputCount = validated.OutputTokens ?? ManagedWorkflowLimits.MaxOutputTokensPerRole;
            var proposedOutputCounts = outputCounts.ToArray();
            if (outputReservation is { } reservedIndex)
            {
                if (reservedIndex < 0 || reservedIndex >= proposedOutputCounts.Length)
                    throw new InvalidOperationException("Managed workflow token reservation is invalid.");
                proposedOutputCounts[reservedIndex] = outputCount;
            }
            else
            {
                proposedOutputCounts = [.. proposedOutputCounts, outputCount];
            }
            if (!ManagedWorkflowLimits.WorkflowOutputTokenCountsWithinLimits(proposedOutputCounts))
                throw new ManagedWorkflowException("workflow_output_token_limit");

            if (!await runs.UpdateRoleAsync(run.RunId, context.UserId, context.CaseId,
                    role.Definition.Workload, "completed", role.InputTokens, validated.OutputTokens,
                    null, time.GetUtcNow(), token.Token))
                throw new InvalidOperationException("Managed workflow role completion state could not be recorded.");
            try
            {
                context.EnsureCurrent();
            }
            catch (ManagedWorkflowException)
            {
                await runs.UpdateRoleAsync(run.RunId, context.UserId, context.CaseId,
                    role.Definition.Workload, "failed", role.InputTokens, validated.OutputTokens,
                    "workflow_case_changed", time.GetUtcNow(), CancellationToken.None);
                throw;
            }

            if (outputReservation is { } outputIndex)
                outputCounts[outputIndex] = outputCount;
            else
                outputCounts.Add(outputCount);
            return new(role.Definition.Workload, ManagedRoleInvocationStatus.Validated, null, role.Target.Version,
                validated.Output, validated.OutputTokens);
        }
        catch (ManagedWorkflowException exception)
        {
            await UpdateRoleAsync(run, context, role.Definition.Workload, "failed", role.InputTokens, null,
                exception.Code, CancellationToken.None);
            var status = IsContentFiltered(response)
                ? ManagedRoleInvocationStatus.Filtered
                : ManagedRoleInvocationStatus.FromErrorCode(exception.Code);
            return new(role.Definition.Workload, status, exception.Code, role.Target.Version, null, null);
        }
        catch (ManagedProjectException exception)
        {
            if (workflowToken.IsCancellationRequested || agentToken.IsCancellationRequested)
                throw new OperationCanceledException(token.Token);
            await UpdateRoleAsync(run, context, role.Definition.Workload, "failed", role.InputTokens, null,
                exception.Code, CancellationToken.None);
            return new(role.Definition.Workload, ManagedRoleInvocationStatus.FromErrorCode(exception.Code),
                exception.Code, role.Target.Version, null, null);
        }
    }

    private static ManagedRolePreparation Refused(string code) =>
        new(null, ManagedRoleInvocationStatus.FromErrorCode(code), code);

    private static bool IsContentFiltered(JsonObject? response) =>
        (string?)response?["incomplete_details"]?["reason"] == "content_filter";

    private async Task UpdateRoleAsync(
        ManagedWorkflowRunSnapshot run,
        ManagedRoleRequestContext context,
        string workload,
        string status,
        int? inputTokens,
        long? outputTokens,
        string? errorCode,
        CancellationToken cancellationToken)
    {
        if (!await runs.UpdateRoleAsync(run.RunId, context.UserId, context.CaseId, workload, status,
                inputTokens, outputTokens, errorCode, time.GetUtcNow(), cancellationToken))
            throw new InvalidOperationException("Managed workflow role state could not be updated.");
    }
}
