using System.Globalization;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Foundry;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Policy;
using AirlineDemo.Api.Reviews;
using AirlineDemo.Api.SourceSystems;

namespace AirlineDemo.Api.Requests;

public static class SyntheticRecordsResponseEndpoints
{
    private const string MissingRequirement = "Signed LLP history for LLP-DISK-SYN-001";
    private const string RequirementId = "SYN-AD-LEG-014";
    private const string EvidenceRegime = "EASA";
    private const string Component = "disk";
    private const string SerialNumber = "LLP-DISK-SYN-001";
    private const string BasisAction = "synthetic.records-basis.initialized";

    public static IEndpointRouteBuilder MapSyntheticRecordsResponseEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/cases/{caseId}/synthetic-journey/records-response", Trigger);
        return app;
    }

    private static async Task<IResult> Trigger(
        string caseId,
        HttpContext http,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        AgentRunStore runs,
        MockOutbox outbox,
        VerifiedSyntheticFixturePacket fixture,
        AssessmentStore assessments,
        AssessmentExecutionService execution,
        MockResponseService responses,
        ISourceSystem<TechnicalPayload> technical,
        ISourceSystem<MaintenancePayload> maintenance,
        ISourceSystem<FinancePayload> finance,
        ISourceSystem<RecordsPayload> records,
        ISourceSystem<ContractsPayload> contracts,
        CancellationToken cancellationToken)
    {
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session))
            return DemoAuthEndpoints.AntiForgeryFailed();
        if (session.User.Role != "presenter")
            return Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);
        if (http.Request.Query.Count != 0 || !await HasEmptyBody(http.Request, cancellationToken))
            return Results.BadRequest(new { error = "invalid_request" });
        if (caseId != VerifiedSyntheticJourney.AllowedCaseId)
            return Results.NotFound();

        var scope = TechnicalReviewPolicy.ScopeFor(cases, session.User.CaseScopes, caseId);
        if (scope is null) return Results.NotFound();
        if (!VerifiedSyntheticJourney.IsVerifiedPacket(fixture))
            return Results.Json(new { error = "fixture_unverified" }, statusCode: StatusCodes.Status503ServiceUnavailable);

        var run = runs.Latest(caseId);
        if (run is null || !IsVerifiedCompleteRun(run, fixture))
            return Results.Json(new { error = "verified_run_required" }, statusCode: StatusCodes.Status409Conflict);

        var recordsActions = run.Actions.Where(action =>
            action.AgentId == AgentIds.RecordsDigitisation
            && action.Kind == AgentActionKinds.RequestMissingRecords
            && action.Status == ActionStatuses.Executed
            && action.OutboxId is not null).ToArray();
        if (recordsActions.Length != 1
            || !recordsActions[0].Evidence.Contains(MissingRequirement, StringComparer.Ordinal))
            return Results.Json(new { error = "records_action_missing" }, statusCode: StatusCodes.Status409Conflict);
        var recordsAction = recordsActions[0];

        var outboxItem = outbox.ForCases([caseId]).SingleOrDefault(item =>
            item.Id == recordsAction.OutboxId
            && item.Kind == "records-request"
            && item.SimulatedDelivery
            && item.Summary.Contains(MissingRequirement, StringComparison.Ordinal));
        if (outboxItem is null)
            return Results.Json(new { error = "records_action_missing" }, statusCode: StatusCodes.Status409Conflict);

        var asOfTime = run.AsOfDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00Z";
        var basisId = BasisId(fixture);
        var eventId = ResponseEventId(fixture);
        var reportId = ResponseReportId(fixture);
        var persistedResponse = responses.FindReceipt(scope, eventId);
        var gathered = await EvidenceIntake.GatherSourceBasisAsync(
            caseId, technical, maintenance, finance, records, contracts, cancellationToken);
        if (!fixture.SourcePins.SequenceEqual(gathered.Pins))
            return BasisConflict();

        var basis = GetOrInitializeBasis(scope, cases, assessments, fixture, gathered, asOfTime,
            basisId, reportId, eventId, persistedResponse);
        if (basis is null) return BasisConflict();

        string requestId;
        if (persistedResponse is null)
        {
            var claim = new AssessmentClaim(
                ClaimKind.MissingRequirement,
                MissingRequirement,
                Component,
                SerialNumber,
                [new DocumentWitness(
                    VerifiedSyntheticJourney.NativeAssessmentDocumentName,
                    1,
                    "Signed LLP history for LLP-DISK-SYN-001 is missing from this evidence set.")],
                ReliesOnCapeTownEvidence: false,
                RequirementId: RequirementId,
                EvidenceRegime: EvidenceRegime);
            var assessment = await execution.AssessAsync(scope, basis, [claim], cancellationToken);
            if (assessment.Outcome != AssessmentExecutionService.Request
                || assessment.RequestId is null
                || assessment.BasisId != basisId
                || assessment.BasisVersion != basis.BasisVersion)
                return Results.Json(new { error = "request_not_eligible" }, statusCode: StatusCodes.Status409Conflict);

            var requestReceipt = (cases.Read(scope).RequestReceipts ?? []).SingleOrDefault(receipt =>
                receipt.RequestId == assessment.RequestId);
            if (requestReceipt is null || requestReceipt.BasisId != basisId
                || requestReceipt.BasisVersion != basis.BasisVersion
                || requestReceipt.ReportId != $"assessment-{basis.BasisVersion}")
                return Results.Json(new { error = "request_not_eligible" }, statusCode: StatusCodes.Status409Conflict);
            requestId = requestReceipt.RequestId;
        }
        else if (persistedResponse.RequestBasisId != basisId
            || persistedResponse.RequestBasisVersion != 1
            || persistedResponse.ReportId != reportId
            || persistedResponse.BasisId != basisId
            || persistedResponse.BasisVersion != 2)
        {
            return BasisConflict();
        }
        else
        {
            requestId = persistedResponse.RequestId;
        }

        var response = responses.Accept(scope, session.User.Id, new MockResponseCommand(
            eventId,
            reportId,
            requestId,
            basisId,
            persistedResponse?.RequestBasisVersion ?? basis.BasisVersion,
            asOfTime,
            fixture.ResponseText));

        if (response.Outcome is MockResponseOutcome.Accepted or MockResponseOutcome.Replayed)
        {
            if (response.Receipt is not { } receipt)
                return Results.Json(new { error = "response_reassessment_unexpected" },
                    statusCode: StatusCodes.Status500InternalServerError);
            var reassessment = responses.FindReassessment(scope, receipt);
            if (reassessment is null || reassessment.Outcome != AssessmentExecutionService.Review)
                return Results.Json(new { error = "response_reassessment_unexpected" },
                    statusCode: StatusCodes.Status500InternalServerError);

            var result = new
            {
                contractVersion = 1,
                caseId,
                status = response.Outcome == MockResponseOutcome.Accepted ? "accepted" : "replayed",
                requestId,
                response = receipt,
                reassessment = reassessment.Outcome,
            };
            return response.Outcome == MockResponseOutcome.Accepted
                ? Results.Json(result, statusCode: StatusCodes.Status201Created)
                : Results.Ok(result);
        }

        return response.Outcome switch
        {
            MockResponseOutcome.NotFound => Results.NotFound(),
            MockResponseOutcome.Invalid or MockResponseOutcome.ScenarioTimeMismatch =>
                Results.BadRequest(new { error = "invalid_response_fixture" }),
            MockResponseOutcome.Stale or MockResponseOutcome.Conflict =>
                Results.Json(new { error = "basis_conflict" }, statusCode: StatusCodes.Status409Conflict),
            _ => Results.StatusCode(StatusCodes.Status500InternalServerError),
        };
    }

    private static AssessmentBasis? GetOrInitializeBasis(
        CaseScope scope,
        ICaseStateStore cases,
        AssessmentStore assessments,
        VerifiedSyntheticFixturePacket fixture,
        GatheredSourceBasis gathered,
        string asOfTime,
        string basisId,
        string reportId,
        string eventId,
        MockResponseReceipt? response)
    {
        var state = cases.Read(scope);
        if (state.Basis.Count == 0)
        {
            if (response is not null) return null;
            try
            {
                cases.Commit(scope, state.Revision, new CaseCommit(
                    CaseStateStore.CreateBasisVersion(1, gathered.Content, string.Empty),
                    null,
                    "synthetic-records-bridge",
                    BasisAction,
                    $"Pinned {gathered.Pins.Count} verified synthetic source records."));
            }
            catch (RevisionConflictException)
            {
                return null;
            }
            state = cases.Read(scope);
        }

        if (state.Basis.Count is < 1 or > 2
            || state.Basis[0].Version != 1
            || state.Basis[0].Content != gathered.Content)
            return null;

        var version = state.Basis.Count;
        if (version == 2)
        {
            if (response is null
                || response.EventId != eventId
                || response.ReportId != reportId
                || response.RequestBasisId != basisId
                || response.RequestBasisVersion != 1
                || response.BasisId != basisId
                || response.BasisVersion != 2
                || response.BasisDigest != state.Basis[1].BasisDigest
                || state.Basis[1].Version != 2
                || state.Basis[1].Content != fixture.ResponseText
                || !(state.RequestReceipts ?? []).Any(receipt => receipt.RequestId == response.RequestId
                    && receipt.ReportId == $"assessment-{response.RequestBasisVersion}"
                    && receipt.BasisId == basisId && receipt.BasisVersion == response.RequestBasisVersion))
                return null;
        }
        else if (response is not null)
        {
            return null;
        }

        var basis = CreateBasis(fixture, gathered.Pins, asOfTime, basisId, version, response);
        if (assessments.CurrentBasis(scope.CaseId) is { } current)
        {
            if (!BasisMatches(current, basis)) return null;
            return current;
        }

        assessments.SetCurrentBasis(scope.CaseId, basis);
        return basis;
    }

    private static AssessmentBasis CreateBasis(
        VerifiedSyntheticFixturePacket fixture,
        IReadOnlyList<SourceBasisPin> sourcePins,
        string asOfTime,
        string basisId,
        int version,
        MockResponseReceipt? response)
    {
        var documents = new Dictionary<string, BasisDocument>(StringComparer.Ordinal)
        {
            [VerifiedSyntheticJourney.DocumentName] =
                BasisDocument.Create(VerifiedSyntheticJourney.DocumentName, [fixture.DocumentText]),
            [VerifiedSyntheticJourney.NativeAssessmentDocumentName] =
                BasisDocument.Create(VerifiedSyntheticJourney.NativeAssessmentDocumentName, [fixture.NativeAssessmentDocumentText]),
        };
        if (response is not null)
            documents.Add(response.DocumentId, BasisDocument.Create(response.DocumentId, [fixture.ResponseText]));

        return new AssessmentBasis(
            basisId,
            version,
            asOfTime,
            new ProcessingCoverage(documents.Count, documents.Count, 0, 0),
            false,
            documents,
            sourcePins);
    }

    private static bool BasisMatches(AssessmentBasis actual, AssessmentBasis expected) =>
        actual.BasisId == expected.BasisId
        && actual.BasisVersion == expected.BasisVersion
        && actual.ScenarioTime == expected.ScenarioTime
        && actual.Coverage == expected.Coverage
        && actual.IdentityAmbiguous == expected.IdentityAmbiguous
        && actual.SourcePins?.SequenceEqual(expected.SourcePins ?? []) == true
        && actual.Documents.Count == expected.Documents.Count
        && expected.Documents.All(pair => actual.Documents.TryGetValue(pair.Key, out var document)
            && document.DocumentId == pair.Value.DocumentId
            && document.ContentDigest == pair.Value.ContentDigest
            && document.Pages.SequenceEqual(pair.Value.Pages));

    private static bool IsVerifiedCompleteRun(AgentRun run, VerifiedSyntheticFixturePacket fixture) =>
        run.CaseId == VerifiedSyntheticJourney.AllowedCaseId
        && run.AiRunId is not null
        && run.AiStatus == AgentAdvisoryStatuses.Completed
        && run.VerifiedJourneyId == fixture.Identity.JourneyId
        && run.VerifiedFixtureVersion == fixture.Identity.FixtureVersion
        && run.VerifiedFixturePackDigest == fixture.Identity.PackDigest
        && run.VerifiedFixtureRoles.Order(StringComparer.Ordinal)
            .SequenceEqual(fixture.Identity.Roles.Order(StringComparer.Ordinal), StringComparer.Ordinal)
        && run.Advisories.Count == fixture.Identity.Roles.Count
        && run.Advisories.All(advisory => advisory.Status == "validated")
        && run.Advisories.Select(advisory => advisory.Role).Order(StringComparer.Ordinal)
            .SequenceEqual(fixture.Identity.Roles.Order(StringComparer.Ordinal), StringComparer.Ordinal);

    private static string BasisId(VerifiedSyntheticFixturePacket fixture) =>
        $"synthetic-{fixture.Identity.JourneyId}-{fixture.Identity.FixtureVersion}";

    private static string ResponseEventId(VerifiedSyntheticFixturePacket fixture) =>
        $"synthetic-response-{fixture.Identity.JourneyId}-{fixture.Identity.FixtureVersion}";

    private static string ResponseReportId(VerifiedSyntheticFixturePacket fixture) =>
        $"synthetic-report-{fixture.Identity.JourneyId}-{fixture.Identity.FixtureVersion}";

    private static IResult BasisConflict() =>
        Results.Json(new { error = "basis_conflict" }, statusCode: StatusCodes.Status409Conflict);

    private static async Task<bool> HasEmptyBody(HttpRequest request, CancellationToken cancellationToken)
    {
        var firstByte = new byte[1];
        return await request.Body.ReadAsync(firstByte, cancellationToken) == 0;
    }
}
