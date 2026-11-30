using System.Text.Json;
using System.Text.Json.Serialization;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Dashboard;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Reviews;

namespace AirlineDemo.Api.Runs;

/// <summary>History for one authorized case, run, and evidence-basis tuple.</summary>
public sealed record CaseHistoryResponse(
    string CaseId,
    string RunId,
    string BasisId,
    IReadOnlyList<CaseHistoryEvent> Events);

/// <summary>
/// One recorded journey event plus server-derived provenance. <see cref="Provenance"/> is "seeded" for demo-seeder
/// events and "executed" for an AI-agent event only when an immutable investigation trace exists for its run; then
/// <see cref="TraceUrl"/> links that trace. Otherwise both are omitted, and no link is ever inferred.
/// </summary>
public sealed record CaseHistoryEvent(
    string EventId,
    string RunId,
    long Sequence,
    string CaseId,
    string EventType,
    string? BasisId,
    int? BasisVersion,
    string ActorRole,
    string Summary,
    string CapabilityLabel,
    IReadOnlyList<CaseJourneyWitness> Witnesses,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Provenance,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProvenanceNote,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Illustrative,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TraceUrl);

public static class CaseHistoryEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapCaseHistoryEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/cases/{caseId}/history", GetHistory)
            .WithName("GetCaseHistory")
            .WithSummary("Read case history for a run and evidence basis")
            .WithDescription("Returns recorded events and their exact historical witnesses for an authorized case/run/basis tuple.")
            .Produces<CaseHistoryResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status500InternalServerError);
        return app;
    }

    private static IResult GetHistory(
        string caseId,
        string? runId,
        string? basisId,
        HttpContext http,
        DemoSessionStore sessions,
        ICaseStateStore cases,
        ILogger<Program> logger)
    {
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!session.User.CaseScopes.Contains(caseId, StringComparer.Ordinal)) return Results.NotFound();

        try
        {
            var scope = TechnicalReviewPolicy.ScopeFor(cases, session.User.CaseScopes, caseId);
            if (scope is null) return Results.NotFound();
            var state = cases.Read(scope);
            var history = (state.JourneyEvents ?? Array.Empty<CaseJourneyEvent>())
                .Where(item => string.Equals(item.CaseId, caseId, StringComparison.Ordinal))
                .OrderBy(item => item.Sequence)
                .ToArray();

            var selectedRunId = runId ?? history.LastOrDefault()?.RunId;
            if (selectedRunId is null) return Results.NotFound();

            var runHistory = history
                .Where(item => string.Equals(item.RunId, selectedRunId, StringComparison.Ordinal))
                .ToArray();
            var selectedBasisId = basisId
                ?? runHistory.LastOrDefault(item => item.BasisId is not null)?.BasisId;
            if (selectedBasisId is null) return Results.NotFound();

            var selectedEvents = runHistory
                .Where(item => string.Equals(item.BasisId, selectedBasisId, StringComparison.Ordinal))
                .ToArray();
            if (selectedEvents.Length == 0) return Results.NotFound();

            var response = new CaseHistoryResponse(caseId, selectedRunId, selectedBasisId,
                selectedEvents.Select(item => Project(item, state)).ToArray());
            var body = JsonSerializer.SerializeToUtf8Bytes(response, JsonOptions);
            return Results.Bytes(body, "application/json; charset=utf-8");
        }
        catch (CaseAccessDeniedException)
        {
            return Results.NotFound();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Case history read failed.");
            return Results.Json(new { error = "Case history could not be read." },
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    internal const string SeededNote = "Seeded illustration set up by the demo seeder. No model ran, so there is no trace.";

    internal static CaseHistoryEvent Project(CaseJourneyEvent item, CaseState state)
    {
        string? provenance = null, note = null, traceUrl = null;
        if (DemoJourneySeeder.IsSeeded(item))
            (provenance, note) = ("seeded", SeededNote);
        else if (item.CapabilityLabel == CapabilityLabels.AiAgent)
        {
            // Link only an exact, unambiguous trace recorded for this case and run.
            var traces = (state.Traces ?? [])
                .Where(trace => trace.CaseId == item.CaseId && trace.RunId == item.RunId)
                .Take(2).ToArray();
            if (traces.Length == 1)
            {
                provenance = "executed";
                traceUrl = $"/api/cases/{Uri.EscapeDataString(item.CaseId)}/dashboard/traces/" +
                    $"{Uri.EscapeDataString(traces[0].RunId)}/{Uri.EscapeDataString(traces[0].InvestigationId)}";
            }
        }
        return new CaseHistoryEvent(item.EventId, item.RunId, item.Sequence, item.CaseId, item.EventType, item.BasisId,
            item.BasisVersion, item.ActorRole, item.Summary, item.CapabilityLabel, item.Witnesses, provenance, note,
            provenance == "seeded", traceUrl);
    }
}
