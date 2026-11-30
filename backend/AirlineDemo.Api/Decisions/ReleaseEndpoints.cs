using System.Text.Json;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Finance;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Reviews;
using AirlineDemo.Api.SourceSystems;

namespace AirlineDemo.Api.Decisions;

public sealed record ReleaseCommand(long ExpectedRevision, string? Note);

public sealed record CurrentReleaseDecisions(bool Technical, bool Finance, bool Legal);

public sealed record CurrentReleaseDecisionStates(string? Technical, string? Finance, string? Legal);

/// <summary>
/// The final, human release gate: the transition lead (the demo presenter) releases an aircraft to its next lessee once
/// the technical, finance and legal gates are passed. The release is simulated: it appends one audit event and never
/// contacts a lessee or an external system.
/// </summary>
public static class ReleaseEndpoints
{
    public const string ReleaseAction = "aircraft.released";
    public const string ReleaseRole = "presenter";
    public const int MaxNoteLength = 2000;

    public static IEndpointRouteBuilder MapReleaseEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/cases/{caseId}/release", Release);
        app.MapGet("/api/cases/{caseId}/release-readiness", Readiness);
        return app;
    }

    /// <summary>The gates that still block release; empty when the aircraft may be released.</summary>
    public static IReadOnlyList<string> Blockers(CaseState state, FinanceInputStore inputs, SourceModeStore sourceModes) =>
        Blockers(CurrentDecisionStates(state, inputs, sourceModes));

    private static IReadOnlyList<string> Blockers(CurrentReleaseDecisionStates current)
    {
        var blockers = new List<string>();
        if (current.Technical != "accept") blockers.Add("technical_review_not_accepted");
        if (current.Finance != "approve") blockers.Add("reserve_not_approved");
        if (current.Legal != "signed-off") blockers.Add("obligations_not_signed_off");
        return blockers;
    }

    /// <summary>Re-evaluates the latest decisions against the case state and current calculation inputs.</summary>
    public static CurrentReleaseDecisions CurrentDecisions(CaseState state, FinanceInputStore inputs, SourceModeStore sourceModes, AppClock? clock = null)
    {
        var current = CurrentDecisionStates(state, inputs, sourceModes, clock);
        return new(current.Technical == "accept", current.Finance == "approve", current.Legal == "signed-off");
    }

    /// <summary>Projects only human decisions still bound to their current evidence.</summary>
    public static CurrentReleaseDecisionStates CurrentDecisionStates(CaseState state, FinanceInputStore inputs, SourceModeStore sourceModes, AppClock? clock = null)
    {
        var basis = state.Basis.LastOrDefault();
        var financeInput = inputs.Find(state.CaseId);
        var technicalAudit = state.Audit.LastOrDefault(item => item.Action == TechnicalReviewPolicy.DecisionAction);
        var technical = basis is not null && technicalAudit is not null && technicalAudit.Actor != DemoJourneySeeder.SeedActor
            && TechnicalDecision(technicalAudit.Detail) is { } decision && decision.Decision is "accept" or "reject"
            && decision.BasisVersion == basis.Version && decision.BasisDigest == basis.BasisDigest
            && decision.Role == CaseEndpoints.ReviewerRole && !string.IsNullOrWhiteSpace(decision.TraceId)
                ? decision.Decision : null;

        var financeAudit = state.Audit.LastOrDefault(item => item.Action == FinanceEndpoints.ReserveDecisionAction);
        var finance = (string?)null;
        if (basis is not null && financeAudit is not null && financeAudit.Actor != DemoJourneySeeder.SeedActor
            && Field(financeAudit.Detail, "basisDigest") == basis.BasisDigest)
        {
            var decisionValue = Field(financeAudit.Detail, "decision");
            if (decisionValue == "return") finance = decisionValue;
            else if (decisionValue == "approve" && Field(financeAudit.Detail, "reviewBasisFingerprint") is { } financeFingerprint
                && FinanceEndpoints.EvaluateCurrentReserve(state.CaseId, financeInput, state, sourceModes, clock) is { } reserve
                && reserve.Status == ReserveDraftStatus.ReadyForReview && financeFingerprint == reserve.Fingerprint)
                finance = decisionValue;
        }

        var legalAudit = state.Audit.LastOrDefault(item => item.Action == FinanceEndpoints.LegalDecisionAction);
        var legal = basis is not null && financeInput?.Obligation is not null && legalAudit is not null
            && legalAudit.Actor != DemoJourneySeeder.SeedActor && Field(legalAudit.Detail, "decision") is "signed-off" or "rejected"
            && Field(legalAudit.Detail, "basisDigest") == basis.BasisDigest
            && Field(legalAudit.Detail, "reviewBasisFingerprint") is { } legalFingerprint
            && FinanceEndpoints.EvaluateCurrentObligation(state.CaseId, financeInput, state, sourceModes).ReviewBasisFingerprint == legalFingerprint
                ? Field(legalAudit.Detail, "decision") : null;
        return new(technical, finance, legal);
    }

    private static DecisionDetail? TechnicalDecision(string detail)
    {
        try { return JsonSerializer.Deserialize<DecisionDetail>(detail); }
        catch (JsonException) { return null; }
    }

    public static bool IsReleased(CaseState state) => state.Audit.Any(item => item.Action == ReleaseAction);

    private static IResult Readiness(string caseId, HttpContext http, DemoSessionStore sessions,
        ICaseStateStore store, FinanceInputStore inputs, SourceModeStore sourceModes, AppClock clock)
    {
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        var scope = TechnicalReviewPolicy.ScopeFor(store, session.User.CaseScopes, caseId);
        if (scope is null) return Results.NotFound();
        var state = store.Read(scope);
        var decisions = CurrentDecisionStates(state, inputs, sourceModes, clock);
        return Results.Ok(new { caseId, caseRevision = state.Revision, decisions, blockers = Blockers(decisions), released = IsReleased(state) });
    }

    private static IResult Release(string caseId, ReleaseCommand body, HttpContext http, DemoSessionStore sessions,
        ICaseStateStore store, FinanceInputStore inputs, SourceModeStore sourceModes, AppClock clock)
    {
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session)) return DemoAuthEndpoints.AntiForgeryFailed();
        if (session.User.Role != ReleaseRole) return Results.Json(new { error = "Role not permitted." }, statusCode: StatusCodes.Status403Forbidden);
        var scope = TechnicalReviewPolicy.ScopeFor(store, session.User.CaseScopes, caseId);
        if (scope is null) return Results.NotFound();
        var note = body.Note is null || body.Note.Length > MaxNoteLength || body.Note.Trim().Length == 0 ? null : body.Note.Trim();
        if (note is null) return Results.BadRequest(new { error = "A release note of 1 to 2000 characters is required." });

        var state = store.Read(scope);
        if (state.Revision != body.ExpectedRevision) return Stale();
        if (IsReleased(state)) return Results.Json(new { error = "Aircraft is already released." }, statusCode: StatusCodes.Status409Conflict);
        var blockers = Blockers(CurrentDecisionStates(state, inputs, sourceModes, clock));
        if (blockers.Count > 0)
            return Results.Json(new { error = "Release is blocked until every gate is passed.", blockers }, statusCode: StatusCodes.Status409Conflict);

        CommitResult committed;
        try
        {
            // Bound to the revision the gates were checked on, so no decision can change in between.
            committed = store.Commit(scope, state.Revision, new CaseCommit(null, null, session.User.Id, ReleaseAction,
                JsonSerializer.Serialize(new { decision = "released", note })));
        }
        catch (RevisionConflictException)
        {
            return Stale();
        }

        return Results.Ok(new
        {
            caseId,
            decision = "released",
            note,
            revision = committed.State.Revision,
            auditSequence = committed.State.Audit[^1].Sequence,
        });
    }

    private static string? Field(string detail, string name)
    {
        try
        {
            using var json = JsonDocument.Parse(detail);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var property in json.RootElement.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                    return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult Stale() => Results.Json(new { error = "Case revision is stale." }, statusCode: StatusCodes.Status409Conflict);
}
