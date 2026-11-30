using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Obligations;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Reviews;
using AirlineDemo.Api.SourceSystems;

namespace AirlineDemo.Api.Finance;

/// <summary>Deterministic inputs for one case: finance reports, plus the obligation and its notice drafts.</summary>
public sealed record FinanceInputs(
    UsageReport? Usage,
    RateReport? Rates,
    Obligation? Obligation,
    IReadOnlyList<NoticeDraft> NoticeDrafts);

internal sealed record CurrentReserve(object Draft, ReserveDraftStatus Status, string Fingerprint);

public sealed class FinanceInputStore
{
    private readonly ConcurrentDictionary<string, FinanceInputs> _overrides = new(StringComparer.Ordinal);
    private readonly Func<string, FinanceInputs?>? _resolver;

    public FinanceInputStore(Func<string, FinanceInputs?>? resolver = null) => _resolver = resolver;

    public void Set(string caseId, FinanceInputs inputs) => _overrides[caseId] = inputs;

    public FinanceInputs? Find(string caseId) =>
        _overrides.TryGetValue(caseId, out var inputs) ? inputs : _resolver?.Invoke(caseId);
}

/// <summary>Deterministic finance inputs resolved dynamically against <see cref="AppClock"/>.</summary>
public static class FinanceDemoData
{
    private static readonly HashSet<string> StandardCaseIds = new(StringComparer.Ordinal) { "case-001", "case-002", "case-003" };

    public static FinanceInputStore CreateStore(AppClock? clock = null)
    {
        var activeClock = clock ?? new AppClock(TimeProvider.System);
        return new FinanceInputStore(caseId => BuildForCase(caseId, activeClock));
    }

    private static FinanceInputs? BuildForCase(string caseId, AppClock clock)
    {
        if (!StandardCaseIds.Contains(caseId) && !JourneyCaseIds.Contains(caseId, StringComparer.Ordinal))
            return null;

        var today = clock.Today;
        var period = clock.PreviousMonthPeriod();
        var windowStart = today.AddDays(-4);
        var windowEnd = today;
        var deadline = new DateTimeOffset(today.AddDays(6).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var obligation = new Obligation(
            "OBL-1",
            2,
            windowStart,
            windowEnd,
            deadline,
            [new LinkedRequirement("REQ-1", RequirementEvidence.Satisfied, 2)],
            new TechnicalReview("reviewer-1", true, 2));
        var inputs = new FinanceInputs(
            new UsageReport($"USE-{period}", period, [new UsageEntry("FH-A", 100m), new UsageEntry("CYC-B", 4m)]),
            new RateReport($"RATE-{period}", period, [
                new RateEntry("FH-A", period, 0.10m) { Currency = "USD", Unit = "flight hour" },
                new RateEntry("CYC-B", period, 12.345m) { Currency = "USD", Unit = "cycle" },
            ]),
            obligation,
            []);

        if (StandardCaseIds.Contains(caseId)) return inputs;
        return caseId == "cp-case-a"
            ? inputs with { Obligation = obligation with
                { Requirements = [new LinkedRequirement("REQ-1", RequirementEvidence.Missing, null)], Review = null } }
            : inputs with { NoticeDrafts = [JourneyNoticeDraft(caseId, clock)] };
    }

    public static readonly string[] JourneyCaseIds = ["cp-case-a", "cp-case-b", "cp-case-c"];

    public static NoticeDraft JourneyNoticeDraft(string caseId, AppClock? clock = null)
    {
        var today = (clock ?? new AppClock(TimeProvider.System)).Today;
        return new($"OBL-1-{caseId}-draft-1", "OBL-1", 1, ["REQ-1"],
            new DateTimeOffset(today.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            NoticeDraftStatus.Current,
            $"Return condition notice draft for {caseId}: records package reviewed on basis v1, queued for redelivery sign-off.");
    }
}

public static class FinanceEndpoints
{
    public static string CurrentReservePeriod(AppClock? clock = null) =>
        (clock ?? new AppClock(TimeProvider.System)).PreviousMonthPeriod();
    public const string FinanceReviewerRole = "finance-reviewer";
    public const string LegalReviewerRole = "legal-reviewer";
    public const string ReserveDecisionAction = "reserve.decided";
    public const string LegalDecisionAction = "obligation.legal-decided";
    public const int MaxReasonLength = 2000;
    private const string ReasonError = "A reason of 1 to 2000 characters is required.";

    public static IEndpointRouteBuilder MapFinanceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/cases/{caseId}/reserve", GetReserve);
        app.MapGet("/api/cases/{caseId}/obligations", GetObligations);
        app.MapPost("/api/cases/{caseId}/reserve/decisions", RecordReserveDecision);
        app.MapPost("/api/cases/{caseId}/obligations/{id}/decisions", RecordLegalDecision);
        return app;
    }

    private static IResult GetReserve(string caseId, HttpContext http, DemoSessionStore sessions,
        FinanceInputStore inputs, ICaseStateStore store, SourceModeStore sourceModes, AppClock clock)
    {
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!session.User.CaseScopes.Contains(caseId)) return Results.NotFound();

        var scope = TechnicalReviewPolicy.ScopeFor(store, session.User.CaseScopes, caseId);
        var state = scope is null ? null : store.Read(scope);
        return Results.Ok(EvaluateCurrentReserve(caseId, inputs.Find(caseId), state, sourceModes, clock).Draft);
    }

    internal static CurrentReserve EvaluateCurrentReserve(string caseId, FinanceInputs? input, CaseState? state,
        SourceModeStore sourceModes, AppClock? clock = null)
    {
        var period = input?.Usage?.Period ?? CurrentReservePeriod(clock);
        var basis = state?.Basis.LastOrDefault();
        if (state is not null && basis is not null && ReserveCalculator.IsSourceBasisContent(basis.Content))
        {
            var draft = ReserveCalculator.CalculateFromPinnedSources($"RSV-{caseId}", 1, period,
                caseId, basis.Content, sourceModes.ModesFor(state));
            var fingerprint = Fingerprint(new { caseId, basis.Version, basis.BasisDigest, draft });
            return new(draft with { ReviewBasisFingerprint = fingerprint }, draft.Status, fingerprint);
        }

        var fallback = ReserveCalculator.Calculate($"RSV-{caseId}", 1, period, input?.Usage, input?.Rates);
        var fallbackFingerprint = Fingerprint(new { caseId, basisVersion = basis?.Version, basisDigest = basis?.BasisDigest,
            usage = input?.Usage, rates = input?.Rates, draft = fallback });
        return new(fallback with { ReviewBasisFingerprint = fallbackFingerprint }, fallback.Status, fallbackFingerprint);
    }

    private static IResult GetObligations(string caseId, HttpContext http, DemoSessionStore sessions, FinanceInputStore inputs,
        ICaseStateStore store, SourceModeStore sourceModes)
    {
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!session.User.CaseScopes.Contains(caseId)) return Results.NotFound();

        var input = inputs.Find(caseId);
        if (input?.Obligation is null) return Results.NotFound();

        var scope = TechnicalReviewPolicy.ScopeFor(store, session.User.CaseScopes, caseId);
        var state = scope is null ? null : store.Read(scope);
        return Results.Ok(EvaluateCurrentObligation(caseId, input, state, sourceModes));
    }

    internal static ObligationEvaluation EvaluateCurrentObligation(
        string caseId, FinanceInputs input, CaseState? state, SourceModeStore sourceModes)
    {
        var obligation = input.Obligation ?? throw new ArgumentException("An obligation is required.", nameof(input));
        var basis = state?.Basis.LastOrDefault();
        var modes = state is null
            ? SourceModes.Sources.ToDictionary(source => source, _ => SourceModes.Available, StringComparer.Ordinal)
            : sourceModes.ModesFor(state);
        var evaluation = ObligationEvaluator.EvaluateFromPinnedContracts(obligation, caseId,
            basis?.Version ?? 0, basis?.Content, modes, input.NoticeDrafts);
        var draft = CurrentDraft(evaluation, basis, obligation.Id);
        if (basis is null || draft is null) return evaluation;

        var identity = new
        {
            caseId,
            basis.Version,
            basis.BasisDigest,
            obligation,
            evaluation.State,
            evaluation.Reasons,
            draft,
        };
        return evaluation with { ReviewBasisFingerprint = Fingerprint(identity) };
    }

    private static string Fingerprint(object identity) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity))).ToLowerInvariant();

    private static NoticeDraft? CurrentDraft(ObligationEvaluation evaluation, BasisVersion? basis, string obligationId) =>
        evaluation.State is ObligationState.Blocked or ObligationState.NeedsReview || basis is null
            ? null
            : evaluation.Drafts.SingleOrDefault(draft => draft.ObligationId == obligationId
                && draft.Status == NoticeDraftStatus.Current && draft.BasisVersion == basis.Version);

    // Decisions append one audit event and queue drafts for review; they never issue an invoice or send a notice externally.
    private static IResult RecordReserveDecision(string caseId, FinanceDecisionCommand body, HttpContext http, DemoSessionStore sessions,
        ICaseStateStore store, FinanceInputStore inputs, SourceModeStore sourceModes, AppClock clock)
    {
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session)) return DemoAuthEndpoints.AntiForgeryFailed();
        if (session.User.Role != FinanceReviewerRole) return RoleNotPermitted();
        var scope = TechnicalReviewPolicy.ScopeFor(store, session.User.CaseScopes, caseId);
        if (scope is null) return Results.NotFound();
        if (body.Decision is not ("approve" or "return")) return BadRequest("Decision must be approve or return.");
        var reason = NormalizeReason(body.Reason);
        if (reason is null) return BadRequest(ReasonError);

        var state = store.Read(scope);
        if (state.Revision != body.ExpectedRevision) return Stale();
        var current = body.Decision == "approve" ? EvaluateCurrentReserve(caseId, inputs.Find(caseId), state, sourceModes, clock) : null;
        if (current is not null && current.Status != ReserveDraftStatus.ReadyForReview)
            return Results.Json(new { error = "Reserve approval is blocked until the calculation is ready for review." },
                statusCode: StatusCodes.Status409Conflict);
        if (current is not null && !string.Equals(body.ExpectedReviewBasisFingerprint, current.Fingerprint, StringComparison.Ordinal))
            return Results.Json(new { error = "The reserve calculation or its inputs changed. Reload before approving." },
                statusCode: StatusCodes.Status409Conflict);

        var basis = state.Basis.LastOrDefault();
        var committed = TryCommit(store, scope, state.Revision, session.User.Id, ReserveDecisionAction,
            new { decision = body.Decision, reason, basisVersion = basis?.Version, basisDigest = basis?.BasisDigest,
                reviewBasisFingerprint = current?.Fingerprint });
        if (committed is null) return Stale();
        return Results.Ok(new
        {
            caseId,
            decision = body.Decision,
            reason,
            revision = committed.State.Revision,
            auditSequence = committed.State.Audit[^1].Sequence,
            simulated = true,
            invoiceIssued = false,
        });
    }

    private static IResult RecordLegalDecision(string caseId, string id, LegalDecisionCommand body, HttpContext http, DemoSessionStore sessions, ICaseStateStore store, FinanceInputStore inputs, SourceModeStore sourceModes, TimeProvider time)
    {
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session)) return DemoAuthEndpoints.AntiForgeryFailed();
        if (session.User.Role != LegalReviewerRole) return RoleNotPermitted();
        var scope = TechnicalReviewPolicy.ScopeFor(store, session.User.CaseScopes, caseId);
        if (scope is null) return Results.NotFound();
        if (body.Decision is not ("signed-off" or "rejected")) return BadRequest("Decision must be signed-off or rejected.");
        var reason = NormalizeReason(body.Reason);
        if (reason is null) return BadRequest(ReasonError);

        var state = store.Read(scope);
        if (state.Revision != body.ExpectedRevision) return Stale();
        var input = inputs.Find(caseId);
        if (input?.Obligation?.Id != id) return Results.NotFound();

        var evaluation = EvaluateCurrentObligation(caseId, input, state, sourceModes);
        var basis = state.Basis.LastOrDefault();
        var draft = CurrentDraft(evaluation, basis, id);
        if (draft is null || basis is null || evaluation.ReviewBasisFingerprint is null)
            return Results.Json(new { error = "Legal review is blocked until a current notice draft is available.", reasons = evaluation.Reasons },
                statusCode: StatusCodes.Status409Conflict);
        if (!string.Equals(body.ExpectedDraftId, draft.Id, StringComparison.Ordinal)
            || !string.Equals(body.ExpectedReviewBasisFingerprint, evaluation.ReviewBasisFingerprint, StringComparison.Ordinal))
            return Results.Json(new { error = "The notice draft or its review basis changed. Reload before deciding." },
                statusCode: StatusCodes.Status409Conflict);

        var record = ObligationEvaluator.RecordLegalDecision(draft, session.User.Id, body.Decision, reason, time.GetUtcNow()) with
        {
            BasisDigest = basis.BasisDigest,
            ReviewBasisFingerprint = evaluation.ReviewBasisFingerprint,
        };
        var committed = TryCommit(store, scope, state.Revision, session.User.Id, LegalDecisionAction, record);
        if (committed is null) return Stale();
        return Results.Ok(new
        {
            caseId,
            obligationId = id,
            noticeDraftId = draft.Id,
            decision = body.Decision,
            reason,
            revision = committed.State.Revision,
            auditSequence = committed.State.Audit[^1].Sequence,
            simulated = true,
            noticeSent = false,
        });
    }

    /// <summary>Returns null when the expected revision is stale; nothing is committed in that case.</summary>
    private static CommitResult? TryCommit(ICaseStateStore store, CaseScope scope, long expectedRevision, string actorId, string action, object detail)
    {
        try
        {
            return store.Commit(scope, expectedRevision, new CaseCommit(null, null, actorId, action, JsonSerializer.Serialize(detail)));
        }
        catch (RevisionConflictException)
        {
            return null;
        }
    }

    private static string? NormalizeReason(string? reason) =>
        reason is null || reason.Length > MaxReasonLength || reason.Trim().Length == 0 ? null : reason.Trim();

    private static IResult RoleNotPermitted() => Results.Json(new { error = "Role not permitted." }, statusCode: StatusCodes.Status403Forbidden);

    private static IResult BadRequest(string error) => Results.BadRequest(new { error });

    private static IResult Stale() => Results.Json(new { error = "Case revision is stale." }, statusCode: StatusCodes.Status409Conflict);
}

public sealed record FinanceDecisionCommand(long ExpectedRevision, string? Decision, string? Reason, string? ExpectedReviewBasisFingerprint);

public sealed record LegalDecisionCommand(
    long ExpectedRevision, string? Decision, string? Reason, string? ExpectedDraftId, string? ExpectedReviewBasisFingerprint);
