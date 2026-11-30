using System.Text.Json;
using AirlineDemo.Api.Dashboard;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.SourceSystems;

namespace AirlineDemo.Api.Evidence;

/// <summary>How a records investigation ended, as shown on the case journey.</summary>
public sealed record InvestigationHandover(string Outcome, string Reason, IReadOnlyList<InvestigationClaim> Claims);

/// <summary>
/// Puts a submitted records package on the case journey. Intake pins the accepted documents as a new case evidence
/// basis and opens a technical-review work item without requiring a specialist run. Event ids derive from the package
/// id, so a repeated submission adds nothing.
/// </summary>
public static class IntakeJourneyHandover
{
    public const string IntakeActor = "intake";
    private const int MaxAttempts = 3;

    public static void RecordIntake(ICaseStateStore store, CaseScope scope, EvidencePackageRecord record)
    {
        var accepted = Accepted(record);
        if (accepted.Count == 0) return;
        var eventId = $"{record.PackageId}-received";
        Commit(store, scope, eventId, state =>
        {
            var version = state.Basis.Count + 1;
            var basisContent = IntakeBasisContent(state, record.PackageId);
            var basis = CaseStateStore.CreateBasisVersion(version, basisContent,
                state.Basis.Count == 0 ? string.Empty : state.Basis[^1].BasisDigest);
            var rejected = record.Documents.Count - accepted.Count;
            var summary = $"Records package received: {accepted.Count} document{(accepted.Count == 1 ? "" : "s")} parsed and pinned as evidence basis version {version}" +
                          (rejected > 0 ? $"; {rejected} refused by intake." : ".");
            return new CaseCommit(basis, null, IntakeActor, "journey", summary,
                JourneyEvent: Event(eventId, record, scope.CaseId, "package-received", version, IntakeActor, summary,
                    CapabilityLabels.RulesBased, accepted.Select(d => (d.FileName, d.Version!.Value, 1))));
        });
        var itemId = $"review-{scope.CaseId}";
        for (var attempt = 1; ; attempt++)
        {
            var state = store.Read(scope);
            if ((state.WorkItems ?? []).Any(item => item.ItemId == itemId)) return;
            try
            {
                store.CreateWorkItem(scope, state.Revision,
                    new WorkItemDraft(itemId, AssessmentExecutionService.ReviewCapability, "open", AssessmentExecutionService.ReviewOwner),
                    IntakeActor);
                return;
            }
            catch (RevisionConflictException) when (attempt < MaxAttempts)
            {
            }
        }
    }

    private static List<EvidenceDocumentResult> Accepted(EvidencePackageRecord record) =>
        record.Documents.Where(d => d.Status == "accepted" && d.Version is not null).ToList();

    private static string IntakeBasisContent(CaseState state, string packageId)
    {
        var completion = state.Audit.FirstOrDefault(item => item.Action == ArrivalJourneyService.CompletionAction);
        if (completion is null) return $"Records package {packageId}";

        ArrivalCompletionAuditDetail? detail;
        try
        {
            detail = JsonSerializer.Deserialize<ArrivalCompletionAuditDetail>(completion.Detail,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The completed arrival snapshot could not be read.", exception);
        }

        if (detail?.Receipt is not { State: "ready" } receipt || receipt.CaseId != state.CaseId)
            throw new InvalidDataException("The completed arrival snapshot is invalid.");
        var frozenBasis = state.Basis.SingleOrDefault(item => item.Version == detail.BasisVersion);
        if (frozenBasis is null || frozenBasis.BasisDigest != detail.BasisDigest)
            throw new InvalidDataException("The completed arrival basis no longer matches its receipt.");
        var pins = EvidenceIntake.ReadSourceBasisPins(frozenBasis.Content);
        if (pins.Count == 0 || SourceModes.Sources.Any(source => !pins.Any(pin => pin.SourceId == source)))
            throw new InvalidDataException("The completed arrival basis does not contain every source pin.");
        return EvidenceIntake.CreateSourceBasis(pins).Content;
    }

    private static void Commit(ICaseStateStore store, CaseScope scope, string eventId, Func<CaseState, CaseCommit> build)
    {
        for (var attempt = 1; ; attempt++)
        {
            var state = store.Read(scope);
            if ((state.JourneyEvents ?? []).Any(e => e.EventId == eventId)) return;
            try
            {
                store.Commit(scope, state.Revision, build(state));
                return;
            }
            catch (RevisionConflictException) when (attempt < MaxAttempts)
            {
            }
        }
    }

    private static CaseJourneyEventDraft Event(string eventId, EvidencePackageRecord record, string caseId, string eventType,
        int basisVersion, string actor, string summary, string label, IEnumerable<(string DocumentId, int Version, int Page)> witnesses)
    {
        var basisId = $"basis-v{basisVersion}";
        return new CaseJourneyEventDraft(eventId, record.PackageId, caseId, eventType, basisId, basisVersion, actor, summary, label,
            witnesses.Select((w, position) => new CaseJourneyWitness($"{eventId}-w{position + 1}", w.DocumentId, w.Version, w.Page,
                basisId, basisVersion)).ToArray());
    }

}
