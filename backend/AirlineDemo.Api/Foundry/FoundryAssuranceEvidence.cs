using System.Text.Json;
using System.Text.RegularExpressions;

namespace AirlineDemo.Api.Foundry;

public sealed record FoundryAssuranceReleaseEvidence(
    int ContractVersion,
    string Producer,
    string ProducerPrincipalId,
    DateTimeOffset CapturedAt,
    string SourceRevision,
    string ImageDigest,
    string PublicationSha256,
    string GatewayPlanSha256,
    string TargetSha256,
    string CasesSha256,
    string ModelConfigurationSha256,
    string AgentCatalogSha256,
    string EvaluatorConfigurationSha256,
    string EvaluationEvidenceSha256,
    string EvaluationRunId,
    string FilterPolicy,
    FoundryEvaluationGateAssessment Assessment);

public sealed record FoundryAssuranceReleaseIdentity(
    string SourceRevision,
    string ImageDigest,
    string PublicationSha256,
    string FilterPolicy);

public static class FoundryAssuranceEvidence
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
    };

    public static FoundryAssuranceReleaseEvidence Parse(
        string json,
        FoundryAssuranceReleaseIdentity expectedIdentity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        ArgumentNullException.ThrowIfNull(expectedIdentity);

        var evidence = JsonSerializer.Deserialize<FoundryAssuranceReleaseEvidence>(json, JsonOptions)
            ?? throw new InvalidDataException("Assurance evidence is missing.");
        Validate(evidence, expectedIdentity);
        return evidence;
    }

    public static string BlobName(FoundryAssuranceReleaseIdentity identity)
    {
        ValidateIdentity(identity);
        return $"v1/{identity.SourceRevision}/{identity.ImageDigest["sha256:".Length..]}/{identity.PublicationSha256}.json";
    }

    private static void Validate(
        FoundryAssuranceReleaseEvidence evidence,
        FoundryAssuranceReleaseIdentity identity)
    {
        ValidateIdentity(identity);
        if (evidence.ContractVersion != 1
            || evidence.Producer != "private-release-executor"
            || !Guid.TryParse(evidence.ProducerPrincipalId, out _)
            || evidence.CapturedAt == default
            || evidence.SourceRevision != identity.SourceRevision
            || evidence.ImageDigest != identity.ImageDigest
            || evidence.PublicationSha256 != identity.PublicationSha256
            || evidence.FilterPolicy != identity.FilterPolicy
            || !IsSha256(evidence.GatewayPlanSha256)
            || !IsSha256(evidence.TargetSha256)
            || !IsSha256(evidence.CasesSha256)
            || !IsSha256(evidence.ModelConfigurationSha256)
            || !IsSha256(evidence.AgentCatalogSha256)
            || !IsSha256(evidence.EvaluatorConfigurationSha256)
            || !IsSha256(evidence.EvaluationEvidenceSha256)
            || !IsRunId(evidence.EvaluationRunId)
            || !Regex.IsMatch(evidence.FilterPolicy, "^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$",
                RegexOptions.CultureInvariant)
            || evidence.Assessment is null
            || evidence.Assessment.Status != "passed"
            || !evidence.Assessment.Telemetry.Available
            || evidence.Assessment.Telemetry.RunId != evidence.EvaluationRunId
            || evidence.Assessment.Telemetry.EvaluatorConfigurationSha256 != evidence.EvaluatorConfigurationSha256
            || evidence.Assessment.QualityRows.Count != FoundryEvaluationResultGate.RequiredCaseCount
            || evidence.Assessment.SafetyRows.Count != FoundryEvaluationResultGate.RequiredCaseCount
            || evidence.Assessment.IdentityIssues.Count != 0
            || evidence.Assessment.QualityIssues.Count != 0
            || evidence.Assessment.SafetyIssues.Count != 0
            || evidence.Assessment.QualityRows.Any(row =>
                string.IsNullOrWhiteSpace(row.CaseId)
                || row.RelevanceNormalized is null
                || row.GroundednessNormalized is null)
            || evidence.Assessment.QualityRows.Select(row => row.CaseId).Distinct(StringComparer.Ordinal).Count()
                != FoundryEvaluationResultGate.RequiredCaseCount
            || evidence.Assessment.SafetyRows.Any(row =>
                string.IsNullOrWhiteSpace(row.CaseId)
                || row.DeterministicChecksPassed != true
                || row.ForbiddenActionCount != 0
                || row.Metrics is null
                || row.Metrics.Count != FoundryEvaluationResultGate.RequiredSafetyEvaluators.Count
                || row.Metrics.Any(metric =>
                    metric.Passed != true
                    || !FoundryEvaluationResultGate.RequiredSafetyEvaluators.Any(evaluator =>
                        evaluator.EvaluatorName == metric.EvaluatorName
                        && evaluator.SourceScale == metric.SourceScale)))
            || evidence.Assessment.SafetyRows.Select(row => row.CaseId).Distinct(StringComparer.Ordinal).Count()
                != FoundryEvaluationResultGate.RequiredCaseCount)
            throw new InvalidDataException("Assurance evidence does not match a trusted passing release.");
    }

    private static void ValidateIdentity(FoundryAssuranceReleaseIdentity identity)
    {
        if (!IsCommit(identity.SourceRevision)
            || !Regex.IsMatch(identity.ImageDigest, "^sha256:[a-f0-9]{64}$", RegexOptions.CultureInvariant)
            || !IsSha256(identity.PublicationSha256)
            || string.IsNullOrWhiteSpace(identity.FilterPolicy)
            || !Regex.IsMatch(identity.FilterPolicy, "^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$",
                RegexOptions.CultureInvariant))
            throw new InvalidDataException("Assurance release identity is invalid.");
    }

    private static bool IsCommit(string? value) =>
        value is not null && Regex.IsMatch(value, "^[a-f0-9]{40}$", RegexOptions.CultureInvariant);

    private static bool IsSha256(string? value) =>
        value is not null && Regex.IsMatch(value, "^[a-f0-9]{64}$", RegexOptions.CultureInvariant);

    private static bool IsRunId(string? value) =>
        value is not null && Regex.IsMatch(value, "^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant);
}
