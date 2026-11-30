using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AirlineDemo.Api.Admission;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.SourceSystems;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Evidence;

public sealed record EvidencePackageRecord(string PackageId, string CaseId, string State, IReadOnlyList<EvidenceDocumentResult> Documents);

/// <summary>
/// Package receipts keyed by a digest of case, ordered filenames and exact document bytes. A repeated submission
/// returns the original receipt and never re-runs intake, so it cannot create another basis version.
/// </summary>
public sealed class EvidencePackageStore
{
    private readonly Dictionary<string, EvidencePackageRecord> _packages = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<EvidencePackageRecord>> _processing = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public (EvidencePackageRecord Record, bool Created) Submit(string packageId, string caseId, Func<EvidencePackageOutcome> process)
    {
        lock (_gate)
        {
            if (_packages.TryGetValue(packageId, out var existing))
            {
                return (existing, false);
            }
        }

        var candidate = new Lazy<EvidencePackageRecord>(() =>
        {
            var outcome = process();
            return new EvidencePackageRecord(packageId, caseId, outcome.State, outcome.Documents);
        }, LazyThreadSafetyMode.ExecutionAndPublication);
        var stored = _processing.GetOrAdd(packageId, candidate);
        var created = ReferenceEquals(stored, candidate);
        EvidencePackageRecord record;
        try
        {
            record = stored.Value;
        }
        catch
        {
            if (created)
            {
                _processing.TryRemove(new KeyValuePair<string, Lazy<EvidencePackageRecord>>(packageId, stored));
            }
            throw;
        }

        if (created)
        {
            lock (_gate)
            {
                if (!_packages.ContainsKey(packageId))
                {
                    _packages.Add(packageId, record);
                }
            }
            _processing.TryRemove(new KeyValuePair<string, Lazy<EvidencePackageRecord>>(packageId, stored));
        }

        return (record, created);
    }

    public EvidencePackageRecord? Find(string caseId, string packageId)
    {
        lock (_gate)
        {
            return _packages.TryGetValue(packageId, out var record) && record.CaseId == caseId ? record : null;
        }
    }

    public IReadOnlyList<EvidencePackageRecord> ListForCase(string caseId)
    {
        lock (_gate)
        {
            return _packages.Values.Where(record => record.CaseId == caseId).ToArray();
        }
    }
}

public static class EvidenceEndpoints
{
    public const string PresenterRole = "presenter";
    public const string FormFieldName = "files";
    public const long MaxRequestBytes = 64L * 1024 * 1024;

    public static IEndpointRouteBuilder MapEvidenceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/cases/{caseId}/packages", SubmitPackage);
        app.MapGet("/api/cases/{caseId}/packages/{packageId}", GetPackage);
        return app;
    }

    private static async Task<IResult> SubmitPackage(
        string caseId,
        HttpRequest request,
        DemoSessionStore sessions,
        EvidenceBasisStore basis,
        EvidencePackageStore packages,
        IsolatedPdfParserOptions parserOptions,
        ICaseStateStore caseStore,
        WorkloadAdmissionLimits admission,
        ArrivalJourneyService arrival,
        CancellationToken ct)
    {
        var session = DemoAuthEndpoints.CurrentSession(request.HttpContext, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!DemoAuthEndpoints.HasValidAntiForgery(request.HttpContext, session)) return DemoAuthEndpoints.AntiForgeryFailed();
        if (session.User.Role != PresenterRole) return Results.Json(new { error = "Role not permitted." }, statusCode: StatusCodes.Status403Forbidden);
        if (!session.User.CaseScopes.Contains(caseId)) return Results.NotFound();

        if (caseStore.OwnerOf(caseId) == ArrivalJourneyService.Owner)
        {
            var arrivalScope = caseStore.AuthorizeCase(caseId, ArrivalJourneyService.Owner);
            var arrivalState = caseStore.Read(arrivalScope);
            if (arrival.IsEnrolled(arrivalState) && ArrivalHandoffBlock(arrivalState, arrival) is { } blocked)
                return blocked;
        }

        // Keyed by the server session identity only; a multipart userId field is never read.
        if (!admission.TryAdmitPackage(session.User.Id))
            return Results.Json(new { error = WorkloadAdmissionLimits.PackageLimitError }, statusCode: StatusCodes.Status429TooManyRequests);

        // Raise Kestrel's default 30 MB body cap so a valid 50 MiB package reaches EvidenceIntake's own limits.
        var bodySize = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySize is not null && !bodySize.IsReadOnly) bodySize.MaxRequestBodySize = MaxRequestBytes;

        if (!request.HasFormContentType) return Results.BadRequest(new { error = "Submit a multipart form with PDF files." });
        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(ct);
        }
        catch (Exception e) when (e is InvalidDataException or BadHttpRequestException)
        {
            return Results.BadRequest(new { error = "Submit a multipart form with PDF files." });
        }

        var files = form.Files.GetFiles(FormFieldName);
        if (files.Count == 0) return Results.BadRequest(new { error = "Package must contain at least one PDF document." });
        if (files.Count > EvidenceIntake.MaxDocuments)
            return Results.BadRequest(new { error = $"package has {files.Count} documents; limit is {EvidenceIntake.MaxDocuments}" });

        var documents = new List<EvidenceDocument>(files.Count);
        foreach (var file in files)
        {
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            documents.Add(new EvidenceDocument(file.FileName, buffer.ToArray()));
        }

        var invalid = EvidenceIntake.Validate(documents);
        if (invalid is not null) return Results.BadRequest(new { error = invalid });

        // Authorize before anything is saved: a non-owner must not write evidence into another user's case.
        CaseScope scope;
        try
        {
            scope = caseStore.OwnerOf(caseId) is not null
                ? caseStore.AuthorizeCase(caseId, session.User.Id)
                : caseStore.CreateCase(caseId, session.User.Id);
        }
        catch (CaseAccessDeniedException)
        {
            return Results.NotFound();
        }

        var packageId = PackageIdFor(caseId, documents);
        var (record, created) = packages.Submit(packageId, caseId,
            () => EvidenceIntake.ProcessPackage(caseId, documents, basis, parserOptions));
        // The accepted documents become the case's evidence basis, so the journey moves past intake.
        IntakeJourneyHandover.RecordIntake(caseStore, scope, record);
        return created ? Results.Created($"/api/cases/{caseId}/packages/{packageId}", record) : Results.Ok(record);
    }

    private static IResult? ArrivalHandoffBlock(CaseState state, ArrivalJourneyService arrival)
    {
        if (state.Audit.Any(item => item.Action == ArrivalJourneyService.CompletionAction)) return null;
        var missingSources = arrival.MissingSources(state);
        return missingSources.Count > 0
            ? Results.Json(new { contractVersion = 1, error = new { code = "arrival_sources_missing", missingSources } },
                statusCode: StatusCodes.Status409Conflict)
            : Results.Json(new { contractVersion = 1, error = new { code = "arrival_not_completed" } },
                statusCode: StatusCodes.Status409Conflict);
    }

    /// <summary>Keeps one validation entry per page so page-specific citations are checked against the right text.</summary>
    internal static BasisDocument BasisDocumentFor(string name, string text) =>
        BasisDocument.Create(name, text.Split(EvidenceIntake.PageSeparator));

    private static IResult GetPackage(string caseId, string packageId, HttpContext http, DemoSessionStore sessions, EvidencePackageStore packages)
    {
        var session = DemoAuthEndpoints.CurrentSession(http, sessions);
        if (session is null) return DemoAuthEndpoints.Unauthenticated();
        if (!session.User.CaseScopes.Contains(caseId)) return Results.NotFound();

        var record = packages.Find(caseId, packageId);
        return record is null ? Results.NotFound() : Results.Ok(record);
    }

    internal static string PackageIdFor(string caseId, IReadOnlyList<EvidenceDocument> documents)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(hash, caseId);
        foreach (var document in documents)
        {
            AppendField(hash, document.FileName);
            hash.AppendData(BitConverter.GetBytes(document.Content.LongLength));
            hash.AppendData(document.Content);
        }

        return "pkg-" + Convert.ToHexString(hash.GetHashAndReset())[..24].ToLowerInvariant();
    }

    private static void AppendField(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        hash.AppendData(BitConverter.GetBytes(bytes.Length));
        hash.AppendData(bytes);
    }
}
