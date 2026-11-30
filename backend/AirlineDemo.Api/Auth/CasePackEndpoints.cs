using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AirlineDemo.Api.Admission;
using AirlineDemo.Api.Dashboard;
using AirlineDemo.Api.Decisions;
using AirlineDemo.Api.Finance;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Projection;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Reviews;
using AirlineDemo.Api.SourceSystems;
using AirlineDemo.Api.Runs;
using AirlineDemo.Api.Diagnostics;
using System.Diagnostics;
namespace AirlineDemo.Api.Auth;

/// <summary>The versioned envelope returned by the case-pack list endpoint.</summary>
public sealed record CasePackListResponse(int ContractVersion, string PackVersion, IReadOnlyList<CasePackCaseSummary> Cases);
/// <summary>The role-visible ARR state tokens for a case.</summary>
public sealed record CasePackCaseStates(
    string? Assessment,
    string? Review,
    string? Request,
    string? Finance,
    string? Legal,
    string? Acceptance);

/// <summary>A permitted action available to the signed-in user's role.</summary>
public sealed record CasePackActionSummary(string ActionId, string Text);

/// <summary>An in-scope case summary combining the published pack and current ARR state.</summary>
public sealed record CasePackCaseSummary(
    string CaseId,
    string Name,
    string AircraftCategory,
    long CaseRevision,
    string CurrentRunId,
    CasePackCaseStates Status,
    string? Owner,
    CasePackActionSummary? NextAction,
    string? ActivityId,
    string CapabilityLabel);
public sealed record CasePackResetBlockedVariantRequest(
    int? ContractVersion,
    string? CommandId,
    long? ExpectedRevision,
    string? Variant)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; init; }
}

public static class CasePackEndpoints
{
    private const int ContractVersion = 1;
    public static IEndpointRouteBuilder MapCasePackEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v{version:int}/cases", GetCases)
            .WithName("GetCasePackCases")
            .WithSummary("List authorized case-pack cases")
            .WithDescription("Returns summaries for published case-pack cases in the signed-in user's scope.")
            .Produces<CasePackListResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status429TooManyRequests)
            .Produces(StatusCodes.Status500InternalServerError)
            .Produces(StatusCodes.Status503ServiceUnavailable);
        app.MapPost("/api/v{version:int}/cases", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed))
            .ExcludeFromDescription();

        app.MapGet("/api/v{version:int}/cases/{caseId}/scene", GetScene)
            .WithName("GetCasePackScene")
            .WithSummary("Read an authorized case-pack scene")
            .WithDescription("Returns the published, role-visible scene for one authorized case.");
        app.MapGet("/api/v{version:int}/cases/{*caseId}", GetScene);
        app.MapPost("/api/v{version:int}/cases/{caseId}/reset-blocked-variant",
                ResetBlockedVariant);
        app.MapMethods("/api/v{version:int}/cases/{caseId}/scene",
                new[] { "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" },
                (int version) => version == ContractVersion
                    ? Error(StatusCodes.Status405MethodNotAllowed, "method_not_allowed", "method_not_allowed")
                    : Error(StatusCodes.Status400BadRequest, "unsupported_contract_version", "unsupported_contract_version"))
            .ExcludeFromDescription();
        return app;
    }

    private static async Task<IResult> ResetBlockedVariant(
        int version,
        string caseId,
        HttpContext http,
        IConfiguration config,
        DemoSessionStore sessions,
        CasePackRequestLimiter limiter,
        ICaseStateStore caseStates,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var logger = loggers.CreateLogger("AirlineDemo.Api.CasePackDiagnostics");
        var started = Stopwatch.GetTimestamp();
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        IResult Audited(IResult response, string outcome)
        {
            if (!cancellationToken.IsCancellationRequested)
                TelemetryRedaction.EmitCaseResetEvent(logger, outcome, session?.User.Role ?? "unknown", session?.Id,
                    TelemetryRedaction.ServiceVersion, config["Telemetry:Environment"] ?? "demo");
            return response;
        }
        if (session is null)
            { CasePackDiagnostics.Reset(logger, "denied", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return Audited(Error(StatusCodes.Status401Unauthorized, "unauthenticated", "Not signed in."), "unauthorized"); }

        try
        {
            if (!await limiter.TryRecordAttemptAsync(session.User.Id,
                    CasePackRequestLimiter.ResetEndpoint, cancellationToken))
                { CasePackDiagnostics.Reset(logger, "rate_limited", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return Audited(Error(StatusCodes.Status429TooManyRequests, "rate_limit_exceeded", "rate_limit_exceeded"), "rate_limited"); }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            CasePackDiagnostics.Reset(logger, "failed", CasePackDiagnostics.ElapsedMilliseconds(started), caseId);
            return Audited(Error(StatusCodes.Status503ServiceUnavailable, "rate_limit_unavailable", "rate_limit_unavailable"), "failed");
        }

        if (version != ContractVersion)
            { CasePackDiagnostics.Reset(logger, "invalid", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return Audited(Error(StatusCodes.Status400BadRequest, "unsupported_contract_version", "unsupported_contract_version"), "invalid"); }
        if (!string.Equals(session.User.Role, "presenter", StringComparison.Ordinal))
            { CasePackDiagnostics.Reset(logger, "denied", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return Audited(Error(StatusCodes.Status403Forbidden, "forbidden", "forbidden"), "denied"); }

        if (!session.User.CaseScopes.Contains(caseId, StringComparer.Ordinal))
            { CasePackDiagnostics.Reset(logger, "invalid", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return Audited(SceneNotFound(), "denied"); }

        string? owner;
        try { owner = caseStates.OwnerOf(caseId); }
        catch (CaseAccessDeniedException) { return Audited(SceneNotFound(), "denied"); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            CasePackDiagnostics.Reset(logger, "failed", CasePackDiagnostics.ElapsedMilliseconds(started), caseId);
            return Audited(Error(StatusCodes.Status500InternalServerError,
                "internal_error", "The request could not be completed."), "failed");
        }

        if (owner is null)
            { CasePackDiagnostics.Reset(logger, "invalid", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return Audited(SceneNotFound(), "denied"); }

        CaseScope scope;
        try { scope = caseStates.AuthorizeCase(caseId, owner); }
        catch (CaseAccessDeniedException) { return Audited(SceneNotFound(), "denied"); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            CasePackDiagnostics.Reset(logger, "failed", CasePackDiagnostics.ElapsedMilliseconds(started), caseId);
            return Audited(Error(StatusCodes.Status500InternalServerError,
                "internal_error", "The request could not be completed."), "failed");
        }

        if (!DemoAuthEndpoints.HasValidAntiForgery(http, session))
        {
            CasePackDiagnostics.Reset(logger, "denied", CasePackDiagnostics.ElapsedMilliseconds(started), caseId);
            return Audited(Error(StatusCodes.Status400BadRequest, "anti_forgery_failed", "Anti-forgery validation failed."), "anti_forgery_failed");
        }

        CasePackResetBlockedVariantRequest? body;
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: cancellationToken);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ValidationError();

            JsonElement contractVersion = default;
            JsonElement commandId = default;
            JsonElement expectedRevision = default;
            JsonElement variant = default;
            var contractFound = false;
            var commandFound = false;
            var revisionFound = false;
            var variantFound = false;
            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "contractVersion": if (contractFound) return ValidationError(); contractVersion = property.Value; contractFound = true; break;
                    case "commandId": if (commandFound) return ValidationError(); commandId = property.Value; commandFound = true; break;
                    case "expectedRevision": if (revisionFound) return ValidationError(); expectedRevision = property.Value; revisionFound = true; break;
                    case "variant": if (variantFound) return ValidationError(); variant = property.Value; variantFound = true; break;
                    default: return ValidationError();
                }
            }

            if (!contractFound || contractVersion.ValueKind != JsonValueKind.Number
                || !contractVersion.TryGetInt32(out var versionValue)
                || !commandFound || commandId.ValueKind != JsonValueKind.String
                || !revisionFound || expectedRevision.ValueKind != JsonValueKind.Number
                || !expectedRevision.TryGetInt64(out var revisionValue)
                || !variantFound || variant.ValueKind != JsonValueKind.String)
                return ValidationError();
            if (versionValue != ContractVersion)
                return Audited(Error(StatusCodes.Status400BadRequest, "unsupported_contract_version", "unsupported_contract_version"), "invalid");

            body = new CasePackResetBlockedVariantRequest(
                versionValue, commandId.GetString(), revisionValue, variant.GetString());
        }
        catch (JsonException)
        {
            return ValidationError();
        }

        IResult ValidationError(string? commandId = null) { CasePackDiagnostics.Reset(logger, "validation_failed", CasePackDiagnostics.ElapsedMilliseconds(started), caseId, commandId); return Audited(Error(StatusCodes.Status400BadRequest, "validation_error", "Reset command fields are invalid."), "validation_failed"); }

        if (!Regex.IsMatch(body.CommandId!, "^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)
            || body.ExpectedRevision is not { } revision || revision < 0)
            return ValidationError(body.CommandId);

        if (!string.Equals(caseId, "cp-case-c", StringComparison.Ordinal)
            || !string.Equals(body.Variant, "blocked", StringComparison.Ordinal))
            { CasePackDiagnostics.Reset(logger, "invalid", CasePackDiagnostics.ElapsedMilliseconds(started), caseId, body.CommandId); return Audited(Error(StatusCodes.Status422UnprocessableEntity, "unsupported_target", "Only the Case C blocked variant can be reset."), "invalid"); }

        try
        {
            var reset = new CasePackBlockedVariantReset(caseStates, time);
            var result = reset.Reset(scope, session.User.Id, body.CommandId!,
                revision, body.Variant!);
            CasePackDiagnostics.Reset(logger, result.Replayed ? "replayed" : "success", CasePackDiagnostics.ElapsedMilliseconds(started), caseId, body.CommandId);
            return Audited(Results.Ok(result.Receipt), result.Replayed ? "replayed" : "success");
        }
        catch (CasePackBlockedVariantResetException exception)
        {
            var outcome = exception.Code switch { "validation_error" => "validation_failed", "command_id_conflict" or "stale_revision" => "conflict", "unsupported_target" => "invalid", _ => "failed" };
            CasePackDiagnostics.Reset(logger, outcome, CasePackDiagnostics.ElapsedMilliseconds(started), caseId, body.CommandId);
            return Audited(Error(exception.StatusCode, exception.Code, exception.Message), outcome);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            CasePackDiagnostics.Reset(logger, "failed", CasePackDiagnostics.ElapsedMilliseconds(started), caseId, body?.CommandId);
            return Audited(Error(StatusCodes.Status500InternalServerError,
                "internal_error", "The request could not be completed."), "failed");
        }
    }

    private static async Task<IResult> GetScene(
        int version,
        string caseId,
        HttpContext http,
        DemoSessionStore sessions,
        CasePackRequestLimiter limiter,
        IAircraftCasePackSnapshotStore snapshots,
        ICaseStateStore caseStates,
        EvidencePackageStore packages,
        IArrCaseHistorySource history,
        FinanceInputStore financeInputs,
        SourceModeStore sourceModes,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var logger = loggers.CreateLogger("AirlineDemo.Api.CasePackDiagnostics");
        var started = Stopwatch.GetTimestamp();
        if (caseId.EndsWith("/scene", StringComparison.Ordinal))
            caseId = caseId[..^"/scene".Length];
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null)
            { CasePackDiagnostics.SceneProjection(logger, "denied", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return Error(StatusCodes.Status401Unauthorized, "unauthenticated", "unauthenticated"); }
        if (version != ContractVersion)
            { CasePackDiagnostics.SceneProjection(logger, "invalid", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return Error(StatusCodes.Status400BadRequest, "unsupported_contract_version", "unsupported_contract_version"); }

        try
        {
            if (!await limiter.TryRecordAttemptAsync(session.User.Id, CasePackRequestLimiter.SceneEndpoint, cancellationToken))
                { CasePackDiagnostics.SceneProjection(logger, "rate_limited", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return Error(StatusCodes.Status429TooManyRequests, "rate_limit_exceeded", "rate_limit_exceeded"); }

            if (!session.User.CaseScopes.Contains(caseId, StringComparer.Ordinal))
                { CasePackDiagnostics.SceneProjection(logger, "denied", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return SceneNotFound(); }

            var snapshot = snapshots.Read();
            var published = snapshot?.Cases.SingleOrDefault(item =>
                StringComparer.Ordinal.Equals(item.CaseId, caseId));
            if (snapshot is null || published is null)
                { CasePackDiagnostics.SceneProjection(logger, "failed", CasePackDiagnostics.ElapsedMilliseconds(started), caseId); return SceneNotFound(); }

            var owner = caseStates.OwnerOf(caseId);
            if (owner is null)
                return SceneNotFound();

            CaseScope scope;
            try { scope = caseStates.AuthorizeCase(caseId, owner); }
            catch (CaseAccessDeniedException) { return SceneNotFound(); }

            var result = CasePackSceneProjection.BuildResult(
                caseStates, scope, snapshot, session.User.Role, packages, history, financeInputs, sourceModes);
            if (!result.Succeeded)
            {
                if (result.IsPayloadLimit)
                    return Error(StatusCodes.Status422UnprocessableEntity,
                        CasePackSceneProjection.PayloadLimitCode, CasePackSceneProjection.PayloadLimitCode);
                if (result.ErrorCode == "invalid_scene") return SceneNotFound();
                return Error(StatusCodes.Status500InternalServerError,
                    "internal_error", "The request could not be completed.");
            }

            CasePackDiagnostics.SceneProjection(logger, "success", CasePackDiagnostics.ElapsedMilliseconds(started), caseId);
            return Results.Ok(result.Scene);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            CasePackDiagnostics.SceneProjection(logger, "failed", CasePackDiagnostics.ElapsedMilliseconds(started), caseId);
            return Error(StatusCodes.Status500InternalServerError,
                "internal_error", "The request could not be completed.");
        }
    }

    private static IResult SceneNotFound() =>
        Error(StatusCodes.Status404NotFound, "not_found", "Not found.");
    private static async Task<IResult> GetCases(
        int version,
        HttpContext http,
        DemoSessionStore sessions,
        CasePackRequestLimiter limiter,
        IAircraftCasePackSnapshotStore snapshots,
        ICaseStateStore caseStates,
        FinanceInputStore financeInputs,
        SourceModeStore sourceModes,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var logger = loggers.CreateLogger("AirlineDemo.Api.CasePackDiagnostics");
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) { CasePackDiagnostics.CaseList(logger, "denied", CasePackDiagnostics.ElapsedMilliseconds(started)); return Error(StatusCodes.Status401Unauthorized, "unauthenticated", "unauthenticated"); }
        if (version != ContractVersion)
            { CasePackDiagnostics.CaseList(logger, "invalid", CasePackDiagnostics.ElapsedMilliseconds(started)); return Error(StatusCodes.Status400BadRequest, "unsupported_contract_version", "unsupported_contract_version"); }
        if (!CanReadSummaries(session.User.Role))
            { CasePackDiagnostics.CaseList(logger, "denied", CasePackDiagnostics.ElapsedMilliseconds(started)); return Error(StatusCodes.Status403Forbidden, "forbidden", "forbidden"); }

        try
        {
            if (!await limiter.TryRecordAttemptAsync(
                    session.User.Id, CasePackRequestLimiter.CaseListEndpoint, cancellationToken))
                { CasePackDiagnostics.CaseList(logger, "rate_limited", CasePackDiagnostics.ElapsedMilliseconds(started)); return Error(StatusCodes.Status429TooManyRequests, "rate_limit_exceeded", "rate_limit_exceeded"); }

            var snapshot = snapshots.Read();
            if (snapshot is null)
                { CasePackDiagnostics.CaseList(logger, "failed", CasePackDiagnostics.ElapsedMilliseconds(started)); return Error(StatusCodes.Status503ServiceUnavailable, "case_pack_unavailable", "case_pack_unavailable"); }

            var summaries = new List<CasePackCaseSummary>();
            foreach (var item in snapshot.Cases)
            {
                if (!session.User.CaseScopes.Contains(item.CaseId, StringComparer.Ordinal)
                    || Metadata(item.CaseId) is not { } metadata)
                    continue;

                CaseState? state = null;
                var ownerId = caseStates.OwnerOf(item.CaseId);
                if (ownerId is not null)
                    state = caseStates.Read(caseStates.AuthorizeCase(item.CaseId, ownerId));

                var decisions = state is null ? null : ReleaseEndpoints.CurrentDecisionStates(state, financeInputs, sourceModes);
                summaries.Add(Project(item.CaseId, metadata.Name, metadata.Category, state, session.User.Role, time.GetUtcNow(), decisions));
            }
            CasePackDiagnostics.CaseList(logger, "success", CasePackDiagnostics.ElapsedMilliseconds(started));
            return Results.Ok(new CasePackListResponse(ContractVersion, snapshot.PackVersion, summaries));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            CasePackDiagnostics.CaseList(logger, "failed", CasePackDiagnostics.ElapsedMilliseconds(started));
            return Error(StatusCodes.Status500InternalServerError, "internal_error", "The request could not be completed.");
        }
    }
    internal static CasePackCaseSummary Project(
        string caseId, string name, string category, CaseState? state, string role, DateTimeOffset now,
        CurrentReleaseDecisionStates? decisions)
    {
        if (state is null)
            return new(caseId, name, category, 0, string.Empty, EmptyStates, null, null, null,
                CapabilityLabels.Unknown);

        var currentBasisVersion = state.Basis.Count;
        var latestJourney = state.JourneyEvents?
            .Where(item => item.CaseId == caseId)
            .MaxBy(item => item.Sequence);
        var latestAudit = state.Audit.LastOrDefault();
        var currentRunId = latestJourney?.RunId
            ?? state.Traces?.LastOrDefault(item => item.CaseId == caseId)?.RunId
            ?? string.Empty;
        var nextItem = CapabilityProjection.NextDecisionItem(
            CapabilityProjection.Build(caseId, role, state, now).Queue);
        var latestRequest = state.RequestReceipts?.LastOrDefault(item =>
            item.CaseId == caseId && item.BasisVersion == currentBasisVersion);
        var latestAssessment = state.Assessments?.LastOrDefault(item =>
            item.CaseId == caseId && item.BasisVersion == currentBasisVersion);
        var activityLabel = latestJourney is not null && latestAudit?.Action == latestJourney.EventType
            ? latestJourney.CapabilityLabel
            : latestAudit is null ? null : CapabilityProjection.LabelForAuditAction(latestAudit.Action);
        var capabilityLabel = activityLabel is null
            ? CapabilityLabels.Unknown
            : CapabilityLabels.Normalize(activityLabel);

        ValidateDecision(state, FinanceEndpoints.ReserveDecisionAction, ["approve", "reject", "return"]);
        ValidateDecision(state, FinanceEndpoints.LegalDecisionAction, ["signed-off", "rejected"]);
        var states = new CasePackCaseStates(
            latestAssessment?.Outcome,
            state.WorkItems?.LastOrDefault(item => item.CapabilityId == AssessmentExecutionService.ReviewCapability)?.State,
            latestRequest is null ? null : "delivered",
            decisions?.Finance,
            decisions?.Legal,
            decisions?.Technical);

        return new CasePackCaseSummary(
            caseId,
            name,
            category,
            state.Revision,
            currentRunId,
            states,
            nextItem?.Owner,
            nextItem is null ? null : new CasePackActionSummary(nextItem.ItemId, nextItem.Label),
            latestAudit?.Sequence.ToString(CultureInfo.InvariantCulture),
            capabilityLabel);
    }
    private static string? ReadDecision(CaseState state, string action)
    {
        var audit = state.Audit.LastOrDefault(item => item.Action == action);
        if (audit is null) return null;

        using var document = JsonDocument.Parse(audit.Detail);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !(root.TryGetProperty("decision", out var decision)
                || root.TryGetProperty("Decision", out decision))
            || decision.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(decision.GetString()))
            throw new InvalidDataException("A decision audit record is invalid.");

        return decision.GetString();
    }
    private static void ValidateDecision(CaseState state, string action, string[] allowed)
    {
        var decision = ReadDecision(state, action);
        if (decision is not null && !allowed.Contains(decision, StringComparer.Ordinal))
            throw new InvalidDataException("A decision audit record has an invalid value.");
    }
    private static bool CanReadSummaries(string role) =>
        role is "technical-reviewer" or "finance-reviewer" or "legal-reviewer" or "presenter" or "executive";

    internal static (string Name, string Category)? Metadata(string caseId) => caseId switch
    {
        "cp-case-a" => ("Case A", "narrow-body"),
        "cp-case-b" => ("Case B", "regional"),
        "cp-case-c" => ("Case C", "wide-body"),
        _ => null,
    };

    private static readonly CasePackCaseStates EmptyStates = new(null, null, null, null, null, null);
    private static IResult Error(int statusCode, string code, string message) =>
        Results.Json(new { contractVersion = ContractVersion, error = new { code, message } }, statusCode: statusCode);
}
