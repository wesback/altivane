using Microsoft.Agents.AI.Workflows;

namespace AirlineDemo.Api.Agents;

/// <summary>One fleet run paused for human approval and the drafts holding its case.</summary>
internal sealed record AgentApprovalPause(
    string CaseId,
    string RunId,
    AgentWorkflowPause Workflow,
    IReadOnlySet<string> PendingActionIds);

/// <summary>
/// Process-local registry of fleet runs paused for human approval, at most one per case. A paused case accepts no
/// other user-started run. The checkpoints are in memory, like <see cref="AgentRunStore"/>, so a restart or another
/// API instance has no pause to resume and the case must be re-run. Callers serialize changes through the
/// orchestrator's run gate.
/// </summary>
public sealed class AgentApprovalRegistry
{
    private readonly Dictionary<string, AgentApprovalPause> _pauses = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>Stores workflow checkpoints. Tests may replace it to inspect what a checkpoint holds.</summary>
    internal CheckpointManager Checkpoints { get; init; } = CheckpointManager.CreateInMemory();

    internal AgentApprovalPause? Find(string caseId)
    {
        lock (_gate) return _pauses.GetValueOrDefault(caseId);
    }

    internal void Set(AgentApprovalPause pause)
    {
        lock (_gate) _pauses[pause.CaseId] = pause;
    }

    internal bool Remove(AgentApprovalPause pause)
    {
        lock (_gate)
            return _pauses.TryGetValue(pause.CaseId, out var current) && ReferenceEquals(current, pause) && _pauses.Remove(pause.CaseId);
    }

    /// <summary>Drops every pause without recording an outcome, as a restart would.</summary>
    internal void Forget()
    {
        lock (_gate) _pauses.Clear();
    }
}

/// <summary>A user-started fleet run was refused because the case is paused for human approval.</summary>
public sealed class AgentApprovalPendingException(string caseId)
    : InvalidOperationException($"Case {caseId} is paused for human approval.")
{
    public string CaseId { get; } = caseId;
}

public enum AgentDecisionStatus
{
    Applied,
    NotFound,
    NotDecidable,
    Forbidden,
    AlreadyDecided,
    EvidenceChanged,
    WrongRun,
    ApprovalExpired,
}

/// <summary>The result of a human decision or cancellation on a paused fleet run.</summary>
public sealed record AgentDecisionResult(AgentDecisionStatus Status, string? Message = null, AgentAction? Action = null);
