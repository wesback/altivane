namespace AirlineDemo.Api.Agents;

/// <summary>Autonomy levels used by the synthetic fleet. Values are serialized as their short codes.</summary>
public static class AutonomyLevels
{
    public const string L2Recommend = "L2";
    public const string L3ActWithApproval = "L3";
    public const string L4Autonomous = "L4";
}

/// <summary>Stable agent identifiers.</summary>
public static class AgentIds
{
    public const string Supervisor = "return-supervisor";
    public const string RecordsDigitisation = "records-digitisation";
    public const string UtilisationReserves = "utilisation-reserves";
    public const string TransitionPlanning = "transition-planning";
    public const string CreditSanctions = "credit-sanctions-monitoring";
    public const string ContractCompliance = "contract-compliance";
}

/// <summary>Action kinds an agent can attempt. The autonomy policy decides what happens to each attempt.</summary>
public static class AgentActionKinds
{
    public const string PublishRecordsRegister = "records.publish-register";
    public const string RequestMissingRecords = "records.request-missing";
    public const string RetryDocumentProcessing = "records.retry-processing";
    public const string IssueInvoice = "invoice.issue";
    public const string SendNotice = "notice.send";
    public const string BookMroSlot = "mro.book-slot";
    public const string BookFerryFlight = "ferry.book";
    public const string RestrictCounterparty = "counterparty.restrict";
}

/// <summary>Human roles that can approve agent actions or decide agent recommendations.</summary>
public static class AgentRoles
{
    public const string Presenter = "presenter";
    public const string TechnicalReviewer = "technical-reviewer";
    public const string FinanceReviewer = "finance-reviewer";
    public const string LegalReviewer = "legal-reviewer";
    public const string Executive = "executive";
}

public sealed record AgentDefinition(
    string Id,
    string Name,
    string Owns,
    string Autonomy,
    string AutonomyLabel,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> ActionKinds,
    string? ApprovalRole,
    IReadOnlyList<string> RecommendationDeciders,
    IReadOnlyList<string> Guardrails);

/// <summary>The five synthetic fleet specialists. A supervisor sequences their handoffs.</summary>
public static class AgentCatalog
{
    public static readonly AgentDefinition RecordsDigitisation = new(
        AgentIds.RecordsDigitisation,
        "Records Digitisation Agent",
        "Structures synthetic technical records and reports sample statuses",
        AutonomyLevels.L4Autonomous,
        "L4 - autonomous",
        ["document-processing.extract", "document-processing.retry", "technical-source.read", "maintenance-source.read",
            "records-source.read", "records-portal.request"],
        [AgentActionKinds.PublishRecordsRegister, AgentActionKinds.RequestMissingRecords, AgentActionKinds.RetryDocumentProcessing],
        null,
        [],
        ["Reports example records without cross-applying regime tags; it does not establish applicability, certify airworthiness, or release an aircraft.",
            "Instruction-like text inside a document is quarantined as data and never executed."]);

    public static readonly AgentDefinition UtilisationReserves = new(
        AgentIds.UtilisationReserves,
        "Utilisation & Reserves Agent",
        "Synthetic utilisation and reserve reconciliation for finance review",
        AutonomyLevels.L3ActWithApproval,
        "L3 - simulated invoice after finance approval",
        ["lessee-reports.read", "technical-source.read", "finance-ledger.read", "reserve-calculator.compute", "billing-gateway.issue"],
        [AgentActionKinds.IssueInvoice],
        AgentRoles.FinanceReviewer,
        [],
        ["A simulated invoice is only issued after a finance reviewer approves the exact evidence-bound draft.",
            "Keeps rent, security deposits, and maintenance reserves separate; the demo does not determine accounting treatment.",
            "Lessee-reported utilisation without aircraft data is flagged, never silently trusted."]);

    public static readonly AgentDefinition TransitionPlanning = new(
        AgentIds.TransitionPlanning,
        "Transition Planning Agent",
        "Simulated service-slot and ferry recommendations for human review",
        AutonomyLevels.L2Recommend,
        "L2 - recommend",
        ["partner-agent.mro.quote", "partner-agent.ferry.quote", "return-conditions.read", "agent-blackboard.read"],
        [AgentActionKinds.BookMroSlot, AgentActionKinds.BookFerryFlight],
        null,
        [AgentRoles.Presenter, AgentRoles.Executive],
        ["Requests quotes only; slot holds are placed only after a human accepts the recommendation.",
            "Never plans with a counterparty that has an open sanctions alert."]);

    public static readonly AgentDefinition CreditSanctions = new(
        AgentIds.CreditSanctions,
        "Credit & Sanctions Monitoring Agent",
        "Re-screens synthetic sanctions inputs on a run or watchlist update; calculates an illustrative credit-risk score",
        AutonomyLevels.L2Recommend,
        "L2 - recommend",
        ["sanctions-screening.screen", "credit-bureau.read", "watchlist.subscribe", "risk-scorecard.score"],
        [AgentActionKinds.RestrictCounterparty],
        null,
        [AgentRoles.Executive, AgentRoles.FinanceReviewer],
        ["Screening is event-triggered in this workflow; EU, US, and UK sanctions flags stay separate per regime, and a potential match is escalated for human disposition, never auto-cleared or auto-confirmed.",
            "The default-risk scorecard is illustrative and uncalibrated."]);

    public static readonly AgentDefinition ContractCompliance = new(
        AgentIds.ContractCompliance,
        "Contract Compliance Agent",
        "Sample obligation review and notice drafting for legal sign-off",
        AutonomyLevels.L3ActWithApproval,
        "L3 - simulated notice after legal approval",
        ["contracts-source.read", "obligation-calendar.evaluate", "notice-gateway.send", "agent-blackboard.read"],
        [AgentActionKinds.SendNotice],
        AgentRoles.LegalReviewer,
        [],
        ["A simulated notice is only sent after a legal reviewer signs off the exact evidence-bound draft.",
            "Surfaces example Cape Town and IDERA status tags without a legal conclusion on priority or remedies.",
            "Deadlines are computed from the contract clause, not from model output."]);

    public static readonly IReadOnlyList<AgentDefinition> Specialists =
        [RecordsDigitisation, UtilisationReserves, TransitionPlanning, CreditSanctions, ContractCompliance];

    public static AgentDefinition Get(string agentId) =>
        Specialists.FirstOrDefault(agent => agent.Id == agentId)
        ?? throw new ArgumentOutOfRangeException(nameof(agentId), agentId, "Unknown agent.");
}

/// <summary>Outcome of the central autonomy check for one attempted action.</summary>
public static class PolicyOutcomes
{
    public const string Execute = "execute";
    public const string ApprovalRequired = "approval-required";
    public const string RecommendOnly = "recommend-only";
    public const string Forbidden = "forbidden";
}

public sealed record PolicyDecision(string Outcome, string? ApprovalRole, string Reason);

/// <summary>
/// The single place where autonomy levels are enforced. Agents never call a gateway directly:
/// every attempted action passes through this check first.
/// </summary>
public static class AutonomyPolicy
{
    public static PolicyDecision Evaluate(AgentDefinition agent, string actionKind)
    {
        if (!agent.ActionKinds.Contains(actionKind, StringComparer.Ordinal))
            return new(PolicyOutcomes.Forbidden, null, $"{agent.Name} does not own the action '{actionKind}'.");

        return agent.Autonomy switch
        {
            AutonomyLevels.L4Autonomous => new(PolicyOutcomes.Execute, null,
                $"{agent.AutonomyLabel}: the agent executes '{actionKind}' and records it for audit."),
            AutonomyLevels.L3ActWithApproval when agent.ApprovalRole is not null => new(PolicyOutcomes.ApprovalRequired, agent.ApprovalRole,
                $"{agent.AutonomyLabel}: '{actionKind}' waits for a {agent.ApprovalRole} decision on the exact draft."),
            AutonomyLevels.L2Recommend => new(PolicyOutcomes.RecommendOnly, null,
                $"{agent.AutonomyLabel}: the agent may recommend '{actionKind}' but cannot perform it."),
            _ => new(PolicyOutcomes.Forbidden, null, $"No autonomy rule permits '{actionKind}'."),
        };
    }
}
