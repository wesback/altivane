using System.Collections.Concurrent;

namespace AirlineDemo.Api.Agents;

public static class ActionStatuses
{
    public const string Executed = "executed";
    public const string PendingApproval = "pending-approval";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string NotRequired = "not-required";
    /// <summary>The approval pause ended without a decision; the draft can no longer be decided.</summary>
    public const string Expired = "expired";
}

/// <summary>Whether a fleet run is paused for human approval of its L3 drafts.</summary>
public static class AgentApprovalStatuses
{
    public const string NotRequired = "not-required";
    public const string Pending = "pending";
    public const string Completed = "completed";
    public const string Expired = "expired";
}

public static class RecommendationStatuses
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Declined = "declined";
}

/// <summary>Outcome of the synthetic credit and sanctions specialist's screening.</summary>
public static class AgentScreeningStatuses
{
    public const string Pending = "pending";
    public const string Clear = "clear";
    public const string PotentialMatch = "potential-match";
    public const string Unavailable = "unavailable";
}

public sealed record AgentStep(int Sequence, string AgentId, string Kind, string Summary);

public sealed record AgentHandoff(int Sequence, string From, string To, string Topic, string Summary);

public sealed record AgentFinding(string Id, string AgentId, string Severity, string Rule, string Summary, IReadOnlyList<string> Evidence);

public sealed record AgentPolicyCheck(
    int Sequence,
    string AgentId,
    string Autonomy,
    string ActionKind,
    string ActionTitle,
    string Outcome,
    string? ApprovalRole,
    string Reason);

public sealed record AgentAction(
    string Id,
    string CaseId,
    string AgentId,
    string Kind,
    string Title,
    string Body,
    decimal? Amount,
    string? Currency,
    string PolicyOutcome,
    string? ApprovalRole,
    string EvidenceHash,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<string> Caveats,
    string Status,
    string? DecidedBy = null,
    string? DecisionReason = null,
    DateTimeOffset? DecidedAt = null,
    string? OutboxId = null,
    string? Autonomy = null,
    string? PolicyReason = null);

public sealed record TransitionSlotOption(
    string Id, string SlotId, string PartnerId, string PartnerName, DateOnly Start, decimal EstimatedCost, string Currency,
    decimal DailyRate, decimal FerryCost, decimal HoldoverCostPerDay, int ScopeDays, int HoldoverDays, bool Recommended);

public sealed record AgentRecommendation(
    string Id,
    string CaseId,
    string AgentId,
    string Kind,
    string Title,
    string Rationale,
    string Severity,
    IReadOnlyList<string> Options,
    IReadOnlyList<string> Evidence,
    IReadOnlyDictionary<string, string> Data,
    IReadOnlyList<string> Deciders,
    string EvidenceHash,
    string Status,
    string? DecidedBy = null,
    string? DecisionReason = null,
    DateTimeOffset? DecidedAt = null,
    string? OutboxId = null,
    IReadOnlyList<TransitionSlotOption>? SlotOptions = null,
    string? SelectedOptionId = null,
    string? Autonomy = null);

public sealed record AgentSummary(string AgentId, string Name, string Autonomy, string Status, string Headline);

public sealed record AgentSupervisorCall(
    int Sequence,
    string Status,
    string? ProposedStep,
    string? SelectedStep,
    string? ErrorCode,
    int? InputTokenEstimate,
    long? OutputTokens,
    string? Deployment,
    string? Model,
    string? ModelVersion,
    string? ModelConfiguration,
    string? CallIdentity);

public sealed class AgentRun
{
    public required string RunId { get; init; }
    public required string CaseId { get; init; }
    public required string Aircraft { get; init; }
    public required string Lessee { get; init; }
    public required string Trigger { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateOnly AsOfDate { get; init; }
    public required int WatchlistVersion { get; init; }
    public List<AgentSummary> Agents { get; } = [];
    public List<AgentStep> Steps { get; } = [];
    public List<AgentPolicyCheck> PolicyChecks { get; } = [];
    public List<AgentHandoff> Handoffs { get; } = [];
    public List<AgentFinding> Findings { get; } = [];
    public List<AgentAction> Actions { get; } = [];
    public List<AgentRecommendation> Recommendations { get; } = [];
    public List<PartnerMessage> PartnerMessages { get; } = [];
    public string Outcome { get; set; } = string.Empty;

    /// <summary>The graph route after Credit &amp; Sanctions, including the reason for a hold.</summary>
    public string Route { get; set; } = string.Empty;

    /// <summary>Whether synthetic screening completed, found a potential match, or was unavailable.</summary>
    public string ScreeningStatus { get; set; } = AgentScreeningStatuses.Pending;

    /// <summary>The run's AI advisory status. Advice never changes rule findings, actions or recommendations.</summary>
    public string AiStatus { get; set; } = AgentAdvisoryStatuses.NotRequested;

    /// <summary>The managed workflow run that logged this run's AI calls, when one was admitted.</summary>
    public Guid? AiRunId { get; set; }

    /// <summary>The verified synthetic journey that produced this run, when one was admitted.</summary>
    public string? VerifiedJourneyId { get; internal set; }

    /// <summary>The embedded fixture version used by a verified synthetic journey.</summary>
    public string? VerifiedFixtureVersion { get; internal set; }

    internal string? VerifiedFixturePackDigest { get; set; }

    /// <summary>The exact specialist roles requested by a verified synthetic journey.</summary>
    public IReadOnlyList<string> VerifiedFixtureRoles { get; internal set; } = Array.Empty<string>();

    public List<AgentAdvisory> Advisories { get; } = [];
    public List<AgentSupervisorCall> SupervisorCalls { get; } = [];

    /// <summary>Whether the workflow is paused for human approval; see <see cref="AgentApprovalStatuses"/>.</summary>
    public string ApprovalStatus { get; set; } = AgentApprovalStatuses.NotRequired;

    /// <summary>Retained for client compatibility; approval pauses have no automatic expiry.</summary>
    public DateTimeOffset? ApprovalExpiresAt { get; set; }
}

public static class AgentAdvisoryStatuses
{
    public const string NotRequested = "not-requested";
    public const string NotConfigured = "not-configured";
    public const string LimitReached = "limit-reached";
    public const string Completed = "completed";
    public const string Partial = "partial";
    public const string Unavailable = "unavailable";
    public const string Stale = "stale";
}

public static class AgentAgreement
{
    public const string Agrees = "agrees";
    public const string Differs = "differs";
    public const string NotCompared = "not-compared";
}

/// <summary>One validated AI claim and the evidence it cites.</summary>
public sealed record AgentAdvisoryClaim(string Statement, string Status, IReadOnlyList<string> EvidenceIds);

/// <summary>
/// AI advice for one role, kept separate from the rule result. <see cref="Status"/> uses the role invocation
/// statuses plus <c>not-requested</c>; <see cref="Agreement"/> compares validated advice with the rule status.
/// </summary>
public sealed record AgentAdvisory(
    string Role,
    string Status,
    IReadOnlyList<AgentAdvisoryClaim> Claims,
    IReadOnlyList<string> EvidenceIds,
    string Agreement,
    string? AgentVersion = null,
    string? ErrorCode = null);

/// <summary>
/// In-memory store of agent runs per case. Decisions carry forward to a new run only when the action
/// or recommendation has the same identity and the same evidence hash; changed evidence needs a new decision.
/// </summary>
public sealed class AgentRunStore
{
    private readonly ConcurrentDictionary<string, List<AgentRun>> _runs = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public AgentRun Save(AgentRun run)
    {
        lock (_gate)
        {
            ApplyPriorDecisionsLocked(run);
            var stored = Snapshot(run);
            _runs.GetOrAdd(run.CaseId, _ => []).Add(stored);
            return Snapshot(stored);
        }
    }

    /// <summary>Copies matching decisions from the case's latest saved run onto an unsaved run.</summary>
    public void ApplyPriorDecisions(AgentRun run)
    {
        lock (_gate) ApplyPriorDecisionsLocked(run);
    }

    private void ApplyPriorDecisionsLocked(AgentRun run)
    {
        if (!_runs.TryGetValue(run.CaseId, out var history) || history.LastOrDefault() is not { } previous) return;
        for (var i = 0; i < run.Actions.Count; i++)
        {
            var prior = previous.Actions.FirstOrDefault(a => a.Id == run.Actions[i].Id && a.EvidenceHash == run.Actions[i].EvidenceHash);
            if (prior is not null && prior.Status is ActionStatuses.Approved or ActionStatuses.Rejected)
                run.Actions[i] = run.Actions[i] with
                {
                    Status = prior.Status, DecidedBy = prior.DecidedBy, DecisionReason = prior.DecisionReason,
                    DecidedAt = prior.DecidedAt, OutboxId = prior.OutboxId,
                };
        }
        for (var i = 0; i < run.Recommendations.Count; i++)
        {
            var prior = previous.Recommendations.FirstOrDefault(r => r.Id == run.Recommendations[i].Id && r.EvidenceHash == run.Recommendations[i].EvidenceHash);
            if (prior is not null && prior.Status != RecommendationStatuses.Pending)
                run.Recommendations[i] = run.Recommendations[i] with
                {
                    Status = prior.Status, DecidedBy = prior.DecidedBy, DecisionReason = prior.DecisionReason,
                    DecidedAt = prior.DecidedAt, OutboxId = prior.OutboxId, SelectedOptionId = prior.SelectedOptionId,
                };
        }
    }

    public AgentRun? Latest(string caseId)
    {
        lock (_gate)
        {
            var run = _runs.TryGetValue(caseId, out var history) ? history.LastOrDefault() : null;
            return run is null ? null : Snapshot(run);
        }
    }

    public IReadOnlyList<string> CasesWithRuns()
    {
        lock (_gate) return _runs.Where(pair => pair.Value.Count > 0).Select(pair => pair.Key).ToList();
    }

    public int RunCount(string caseId)
    {
        lock (_gate) return _runs.TryGetValue(caseId, out var history) ? history.Count : 0;
    }

    /// <summary>Applies a mutation to one action of the latest run under the store lock.</summary>
    public T UpdateAction<T>(string caseId, Func<AgentRun, T> update)
    {
        lock (_gate)
        {
            var latest = _runs.TryGetValue(caseId, out var history) ? history.LastOrDefault() : null;
            if (latest is null) throw new KeyNotFoundException(caseId);
            return update(latest);
        }
    }

    private static AgentRun Snapshot(AgentRun run)
    {
        var snapshot = new AgentRun
        {
            RunId = run.RunId,
            CaseId = run.CaseId,
            Aircraft = run.Aircraft,
            Lessee = run.Lessee,
            Trigger = run.Trigger,
            StartedAt = run.StartedAt,
            AsOfDate = run.AsOfDate,
            WatchlistVersion = run.WatchlistVersion,
            Outcome = run.Outcome,
            Route = run.Route,
            ScreeningStatus = run.ScreeningStatus,
            AiStatus = run.AiStatus,
            AiRunId = run.AiRunId,
            VerifiedJourneyId = run.VerifiedJourneyId,
            VerifiedFixtureVersion = run.VerifiedFixtureVersion,
            VerifiedFixturePackDigest = run.VerifiedFixturePackDigest,
            VerifiedFixtureRoles = run.VerifiedFixtureRoles.ToArray(),
            ApprovalStatus = run.ApprovalStatus,
            ApprovalExpiresAt = run.ApprovalExpiresAt,
        };
        snapshot.Agents.AddRange(run.Agents);
        snapshot.Steps.AddRange(run.Steps);
        snapshot.PolicyChecks.AddRange(run.PolicyChecks);
        snapshot.Handoffs.AddRange(run.Handoffs);
        snapshot.Findings.AddRange(run.Findings.Select(finding =>
            finding with { Evidence = finding.Evidence.ToArray() }));
        snapshot.Actions.AddRange(run.Actions.Select(action =>
            action with { Evidence = action.Evidence.ToArray(), Caveats = action.Caveats.ToArray() }));
        snapshot.Recommendations.AddRange(run.Recommendations.Select(recommendation =>
            recommendation with
            {
                Options = recommendation.Options.ToArray(),
                Evidence = recommendation.Evidence.ToArray(),
                Data = new Dictionary<string, string>(recommendation.Data, StringComparer.Ordinal),
                Deciders = recommendation.Deciders.ToArray(),
                SlotOptions = recommendation.SlotOptions?.Select(option => option).ToArray(),
            }));
        snapshot.PartnerMessages.AddRange(run.PartnerMessages.Select(message =>
            message with { Content = new Dictionary<string, string>(message.Content, StringComparer.Ordinal) }));
        snapshot.Advisories.AddRange(run.Advisories.Select(advisory =>
            advisory with
            {
                Claims = advisory.Claims.Select(claim => claim with { EvidenceIds = claim.EvidenceIds.ToArray() }).ToArray(),
                EvidenceIds = advisory.EvidenceIds.ToArray(),
            }));
        snapshot.SupervisorCalls.AddRange(run.SupervisorCalls);
        return snapshot;
    }
}
