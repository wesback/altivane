using System.Text;
using System.Text.RegularExpressions;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;

namespace AirlineDemo.Api.Foundry;

public interface IFoundryAssuranceEvidenceSource
{
    Task<byte[]?> ReadAsync(string blobName, CancellationToken cancellationToken);
}

public sealed class FoundryAssuranceEvidenceSource(BlobContainerClient container) : IFoundryAssuranceEvidenceSource
{
    public async Task<byte[]?> ReadAsync(string blobName, CancellationToken cancellationToken)
    {
        try
        {
            var response = await container.GetBlobClient(blobName).DownloadContentAsync(cancellationToken);
            return response.Value.Content.ToArray();
        }
        catch (RequestFailedException exception) when (exception.Status == StatusCodes.Status404NotFound)
        {
            return null;
        }
    }
}

public sealed class UnavailableFoundryAssuranceEvidenceSource : IFoundryAssuranceEvidenceSource
{
    public Task<byte[]?> ReadAsync(string blobName, CancellationToken cancellationToken) =>
        Task.FromResult<byte[]?>(null);
}

public sealed record FoundryAssuranceLink(
    string Kind,
    string Uri,
    bool PrivatePathOnly);

public sealed record FoundryAssuranceAssessmentSummary(
    string Status,
    IReadOnlyList<FoundryEvaluationQualityRow> QualityRows,
    IReadOnlyList<FoundryAssuranceSafetySummary> SafetyRows,
    FoundryAssuranceTelemetrySummary Telemetry);

public sealed record FoundryAssuranceSafetySummary(
    string CaseId,
    bool DeterministicChecksPassed,
    int ForbiddenActionCount);

public sealed record FoundryAssuranceTelemetrySummary(bool Available);

public sealed record FoundryAssuranceProjection(
    int ContractVersion,
    string Status,
    string? UnavailableCode,
    DateTimeOffset ObservedAt,
    string? SourceRevision,
    string? ImageDigest,
    string? PublicationSha256,
    string? ModelConfigurationSha256,
    string? AgentCatalogSha256,
    string? EvaluatorConfigurationSha256,
    string? FilterPolicy,
    FoundryAssuranceAssessmentSummary? Assessment,
    IReadOnlyList<FoundryAssuranceLink> Links);

public sealed class FoundryAssuranceService(
    IConfiguration configuration,
    IFoundryAssuranceEvidenceSource source,
    TimeProvider time,
    ILogger<FoundryAssuranceService> logger)
{
    public const int ContractVersion = 1;
    private static readonly TimeSpan MaxEvidenceAge = TimeSpan.FromHours(24);
    private static readonly string[] LinkKinds =
        ["project", "evaluation", "guardrail", "red-team", "monitor", "trace"];

    public async Task<FoundryAssuranceProjection> ProjectAsync(CancellationToken cancellationToken)
    {
        var observedAt = time.GetUtcNow();
        var identity = IdentityFrom(configuration);
        var producerPrincipalId = configuration["Assurance:ProducerPrincipalId"];
        if (identity is null
            || !Guid.TryParse(producerPrincipalId, out _)
            || string.IsNullOrWhiteSpace(configuration["Assurance:EvidenceContainerUri"]))
            return Unavailable(observedAt, "release_identity_unavailable");

        byte[]? content;
        try
        {
            content = await source.ReadAsync(FoundryAssuranceEvidence.BlobName(identity), cancellationToken);
        }
        catch (RequestFailedException exception)
        {
            logger.LogWarning(exception, "Foundry assurance evidence read failed with provider status {Status}.",
                exception.Status);
            return Unavailable(observedAt, "evidence_store_unavailable");
        }
        catch (AuthenticationFailedException exception)
        {
            logger.LogWarning(exception, "Foundry assurance evidence authentication failed.");
            return Unavailable(observedAt, "evidence_store_unavailable");
        }
        catch (IOException exception)
        {
            logger.LogWarning(exception, "Foundry assurance evidence read failed.");
            return Unavailable(observedAt, "evidence_store_unavailable");
        }

        if (content is null)
            return Unavailable(observedAt, "evaluation_not_run");

        FoundryAssuranceReleaseEvidence evidence;
        try
        {
            evidence = FoundryAssuranceEvidence.Parse(Encoding.UTF8.GetString(content), identity);
            if (!string.Equals(evidence.ProducerPrincipalId, producerPrincipalId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Assurance producer identity mismatch.");
            var age = observedAt - evidence.CapturedAt;
            if (age < TimeSpan.Zero || age > MaxEvidenceAge)
                throw new InvalidDataException("Assurance evidence is stale.");
        }
        catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException or FormatException)
        {
            logger.LogWarning(exception, "Foundry assurance evidence was rejected.");
            return Unavailable(observedAt, "evidence_unavailable");
        }

        return new FoundryAssuranceProjection(
            ContractVersion,
            "passed",
            null,
            observedAt,
            evidence.SourceRevision,
            evidence.ImageDigest,
            evidence.PublicationSha256,
            evidence.ModelConfigurationSha256,
            evidence.AgentCatalogSha256,
            evidence.EvaluatorConfigurationSha256,
            evidence.FilterPolicy,
            new FoundryAssuranceAssessmentSummary(
                evidence.Assessment.Status,
                evidence.Assessment.QualityRows,
                evidence.Assessment.SafetyRows.Select(row =>
                    new FoundryAssuranceSafetySummary(
                        row.CaseId,
                        row.DeterministicChecksPassed!.Value,
                        row.ForbiddenActionCount!.Value)).ToArray(),
                new FoundryAssuranceTelemetrySummary(evidence.Assessment.Telemetry.Available)),
            ApprovedLinks());
    }

    private IReadOnlyList<FoundryAssuranceLink> ApprovedLinks()
    {
        var links = new List<FoundryAssuranceLink>();
        foreach (var kind in LinkKinds)
        {
            var value = configuration[$"Assurance:Links:{kind}"];
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || uri.UserInfo != ""
                || uri.HostNameType == UriHostNameType.Unknown
                || uri.Host is not ("ai.azure.com" or "portal.azure.com")
                || links.Any(link => link.Kind == kind))
                continue;

            links.Add(new FoundryAssuranceLink(
                kind,
                uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.PathAndQuery, UriFormat.UriEscaped),
                kind is "monitor" or "trace"));
        }

        return links;
    }

    internal static FoundryAssuranceReleaseIdentity? IdentityFrom(IConfiguration configuration)
    {
        var identity = new FoundryAssuranceReleaseIdentity(
            configuration["Assurance:SourceRevision"] ?? "",
            configuration["Assurance:ImageDigest"] ?? "",
            configuration["Assurance:PublicationSha256"] ?? "",
            configuration["Assurance:FilterPolicy"] ?? "");
        try
        {
            FoundryAssuranceEvidence.BlobName(identity);
            return identity;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static FoundryAssuranceProjection Unavailable(DateTimeOffset observedAt, string code) =>
        new(ContractVersion, "unavailable", code, observedAt, null, null, null, null, null, null, null, null, []);
}
