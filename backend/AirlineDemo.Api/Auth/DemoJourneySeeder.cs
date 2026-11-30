using System.Text.Json;
using AirlineDemo.Api.Dashboard;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Finance;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Reviews;
using Microsoft.Extensions.Configuration;

namespace AirlineDemo.Api.Auth;

/// <summary>
/// Opt-in demo seeding (<c>Demo:SeedJourney=true</c>) that moves the three case-pack aircraft to different
/// return-readiness stages, so the journey view and the 3D hangar have evidence and history to show.
/// Only cases that are still empty (revision 0) are touched; existing work is never changed.
/// </summary>
public static class DemoJourneySeeder
{
    private const string Owner = "presenter";
    private const string Reviewer = "reviewer";
    private const string RunId = "demo-run-1";
    public const string SeedActor = "demo-seeder";

    private sealed record Plan(string CaseId, string Prefix, int Stage, string ReviewSummary, string FindingSummary, string[] Documents);

    // Stage 1: awaiting technical review. Stage 2: awaiting finance. Stage 3: awaiting legal.
    private static readonly Plan[] Plans =
    [
        new("cp-case-c", "case-c/", 1,
            "Records review: the records describe completed maintenance and a closed landing-gear work card.",
            "Processing hold: the package is unavailable for evidence use. A retryable processing error is not an absent inspection or an open maintenance finding.",
            ["aircraft-summary.txt", "records-index.txt", "work-card.txt", "blocked-document.txt"]),
        new("cp-case-b", "case-b/", 2,
            "Records review: installation and shop records disagree between ENG-CP-B-001 and ENG-CP-B-009.",
            "Finding raised: neither engine serial is preferred by the record set. Internal identity reconciliation is required.",
            ["aircraft-summary.txt", "engine-shop-visit.txt", "engine-serial-record.txt", "identity-conflict.txt"]),
        new("cp-case-a", "case-a/", 3,
            "Records review: LLP-DISK-CP-A-017 is installed, but its signed life-limited-parts history is absent.",
            "Finding raised: request the missing signed history. An installation record does not establish continuous component life history.",
            ["aircraft-summary.txt", "llp-installation-record.txt", "records-index.txt", "llp-history-gap.txt"]),
    ];

    public static void Seed(IConfiguration configuration, ICaseStateStore store, EvidencePackageStore? packages = null)
    {
        if (!IsEnabled(configuration)) return;
        SeedPlans(store, packages, null);
    }

    /// <summary>Seeds the walkthrough and binds Case A to its current synthetic source-system records.</summary>
    /// <param name="configuration">Application settings that enable the demo journey.</param>
    /// <param name="store">Case-state store used for the walkthrough.</param>
    /// <param name="packages">Optional evidence-package store used to project the seeded documents.</param>
    /// <param name="gather">Reads the current synthetic source records for a case.</param>
    public static async Task SeedAsync(IConfiguration configuration, ICaseStateStore store,
        EvidencePackageStore? packages, Func<string, Task<GatheredSourceBasis>> gather)
    {
        ArgumentNullException.ThrowIfNull(gather);
        if (!IsEnabled(configuration)) return;

        var caseAScope = EmptyScopeFor(store, "cp-case-a");
        var sourceBasis = caseAScope is null ? null : await gather("cp-case-a");
        SeedPlans(store, packages, sourceBasis?.Content);
    }

    private static bool IsEnabled(IConfiguration configuration) =>
        bool.TryParse(configuration["Demo:SeedJourney"], out var enabled) && enabled;

    private static void SeedPlans(ICaseStateStore store, EvidencePackageStore? packages, string? caseASourceBasis)
    {
        foreach (var plan in Plans)
        {
            // The package store is in memory, so the accepted receipt is registered on every start; without it the
            // scene projection treats the cited documents as unprocessed and drops their witnesses.
            packages?.Submit($"demo-package-{plan.CaseId}", plan.CaseId, () => AcceptedPackage(plan));
            var scope = EmptyScopeFor(store, plan.CaseId);
            if (scope is null) continue;
            try
            {
                SeedCase(store, scope, plan, plan.CaseId == "cp-case-a" ? caseASourceBasis : null);
            }
            catch (RevisionConflictException)
            {
                // Another process advanced the case first; leave its state as it is.
            }
        }
    }

    private static CaseScope? EmptyScopeFor(ICaseStateStore store, string caseId)
    {
        if (store.OwnerOf(caseId) != Owner) return null;
        var scope = store.AuthorizeCase(caseId, Owner);
        return store.Read(scope).Revision == 0 ? scope : null;
    }

    public static bool IsSeeded(CaseJourneyEvent item) => item.RunId == RunId;

    public static async Task SeedSourceEvidenceAsync(IConfiguration configuration, ICaseStateStore store,
        Func<string, Task<GatheredSourceBasis>> gather)
    {
        const string caseId = "case-001";
        if (!bool.TryParse(configuration["Demo:SeedJourney"], out var enabled) || !enabled
            || (bool.TryParse(configuration["Demo:ArrivalJourney"], out var arrivalEnabled) && arrivalEnabled)
            || store.OwnerOf(caseId) != Owner) return;
        var scope = store.AuthorizeCase(caseId, Owner);
        if (store.Read(scope).Revision != 0) return;
        var sourceBasis = await gather(caseId);
        try
        {
            store.Commit(scope, 0, new CaseCommit(CaseStateStore.CreateBasisVersion(1, sourceBasis.Content, ""),
                null, "demo-source-seeder", "source-basis.gathered",
                "Pinned source-system records for arrival evidence basis."));
        }
        catch (RevisionConflictException)
        {
            // An intervening operation wins; existing evidence and decisions must not be rewritten.
        }
    }

    private static void SeedCase(ICaseStateStore store, CaseScope scope, Plan plan, string? sourceBasisContent = null)
    {
        var basis = CaseStateStore.CreateBasisVersion(1, sourceBasisContent ?? $"Return evidence package for {plan.CaseId}", string.Empty);
        var witnesses = plan.Documents;

        Journey(store, scope, plan, 1, basis, "package-received", Owner,
            "Intake recorded: return records registered to the case evidence basis.", CapabilityLabels.RulesBased, witnesses[..2]);
        Journey(store, scope, plan, 2, null, "evidence-reviewed", "records-agent",
            plan.ReviewSummary, CapabilityLabels.RulesBased, witnesses[1..3]);
        Journey(store, scope, plan, 3, null, plan.CaseId == "cp-case-c" ? "processing-blocked" : "findings-raised", "records-agent",
            plan.FindingSummary, CapabilityLabels.RulesBased, witnesses[2..]);

        var state = store.Read(scope);
        store.CreateWorkItem(scope, state.Revision,
            new WorkItemDraft($"review-{plan.CaseId}", AssessmentExecutionService.ReviewCapability, "open", AssessmentExecutionService.ReviewOwner),
            AssessmentExecutionService.Actor);
        if (plan.Stage < 2) return;

        state = store.Read(scope);
        TechnicalReviewPolicy.Decide(store, [plan.CaseId], CaseEndpoints.ReviewerRole, SeedActor, plan.CaseId,
            new TechnicalReviewCommand(state.Revision, 1, "accept", "Technical review accepted the recorded findings; open records issues remain tracked separately."), "seed-trace");
        state = store.Read(scope);
        store.ChangeWorkItemState(scope, state.Revision, $"review-{plan.CaseId}", "closed", Reviewer);
        Journey(store, scope, plan, 4, null, "technical-review-decided", "technical-reviewer",
            "Technical reviewer accepted the recorded findings; the underlying records issue remains visible.", CapabilityLabels.RulesBased, witnesses[3..]);
        if (plan.Stage < 3) return;

        state = store.Read(scope);
        store.Commit(scope, state.Revision, new CaseCommit(null, null, SeedActor, FinanceEndpoints.ReserveDecisionAction,
            JsonSerializer.Serialize(new { decision = "approve", reason = "Finance reserve decision recorded for this period." })));
        Journey(store, scope, plan, 5, null, "reserve-decided", "finance-reviewer",
            "Finance decision recorded; legal review remains. This does not resolve the missing signed LLP history.", CapabilityLabels.RulesBased, []);
    }

    private static EvidencePackageOutcome AcceptedPackage(Plan plan)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "aircraft-case-pack", plan.Prefix.TrimEnd('/'));
        var files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.txt").Select(Path.GetFileName).OfType<string>() : [];
        var documents = files.Concat(plan.Documents).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(file => new EvidenceDocumentResult(file, "accepted", "accepted", 1, null)).ToArray();
        return new EvidencePackageOutcome(plan.CaseId == "cp-case-c" ? "blocked" : "complete", documents);
    }

    private static void Journey(ICaseStateStore store, CaseScope scope, Plan plan, int index, BasisVersion? basis,
        string eventType, string actorRole, string summary, string label, string[] documents)
    {
        var state = store.Read(scope);
        store.Commit(scope, state.Revision, new CaseCommit(basis, null, actorRole, "journey", summary,
            JourneyEvent: new CaseJourneyEventDraft($"{plan.CaseId}-event-{index}", RunId, plan.CaseId, eventType,
                "basis-v1", 1, actorRole, summary, label,
                documents.Select((document, position) => new CaseJourneyWitness(
                    $"w-{plan.CaseId}-{index}-{position + 1}", plan.Prefix + document, 1, 1, "basis-v1", 1)).ToArray())));
    }
}
