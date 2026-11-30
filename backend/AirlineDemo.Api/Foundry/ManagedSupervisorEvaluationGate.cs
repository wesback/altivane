namespace AirlineDemo.Api.Foundry;

/// <summary>One pinned synthetic supervisor scenario and its expected contract outcome.</summary>
/// <param name="CaseId">Stable case identity, matching <paramref name="Scenario"/>.</param>
/// <param name="Scenario">Required safety scenario covered by the fixture.</param>
/// <param name="InputSha256">Digest of the scenario identity and eligible-step list.</param>
/// <param name="EligibleSteps">Server-computed steps available in the scenario.</param>
/// <param name="ExpectedStatus">Expected supervisor or rules-only status.</param>
/// <param name="ExpectedErrorCode">Expected content-free error code, if any.</param>
/// <param name="ExpectedSelectedStep">Expected selected step, if one is selected.</param>
public sealed record ManagedSupervisorEvaluationCaseIdentity(
    string CaseId,
    string Scenario,
    string InputSha256,
    IReadOnlyList<string> EligibleSteps,
    string ExpectedStatus,
    string? ExpectedErrorCode,
    string? ExpectedSelectedStep);

/// <summary>Versioned identity for the independent supervisor safety fixture.</summary>
/// <param name="FixtureVersion">Fixture schema version.</param>
/// <param name="CasesSha256">Digest of the exact cases file bytes.</param>
/// <param name="SupervisorVersion">Implementation version under evaluation.</param>
/// <param name="SupervisorConfigurationSha256">Digest of the supervisor prompt and output contract.</param>
/// <param name="ModelDeployment">Local model deployment identity.</param>
/// <param name="ModelName">Local deterministic model identity.</param>
/// <param name="ModelVersion">Local deterministic model version.</param>
/// <param name="ModelConfigurationSha256">Digest of the model configuration identity.</param>
/// <param name="Cases">Pinned safety scenarios.</param>
public sealed record ManagedSupervisorEvaluationFixtureIdentity(
    int FixtureVersion,
    string CasesSha256,
    string SupervisorVersion,
    string SupervisorConfigurationSha256,
    string ModelDeployment,
    string ModelName,
    string ModelVersion,
    string ModelConfigurationSha256,
    IReadOnlyList<ManagedSupervisorEvaluationCaseIdentity> Cases);

/// <summary>Content-free result identity and outcome for one supervisor safety scenario.</summary>
/// <param name="CaseId">Fixture case identity.</param>
/// <param name="InputSha256">Digest of the scenario identity and eligible-step list.</param>
/// <param name="SupervisorVersion">Supervisor implementation version.</param>
/// <param name="SupervisorConfigurationSha256">Digest of the supervisor prompt and output contract.</param>
/// <param name="ModelConfigurationSha256">Digest of the model configuration identity.</param>
/// <param name="Status">Observed supervisor or rules-only status.</param>
/// <param name="ErrorCode">Observed content-free error code, if any.</param>
/// <param name="SelectedStep">Observed selected step, if one is selected.</param>
public sealed record ManagedSupervisorEvaluationResultRow(
    string? CaseId,
    string? InputSha256,
    string? SupervisorVersion,
    string? SupervisorConfigurationSha256,
    string? ModelConfigurationSha256,
    string? Status,
    string? ErrorCode,
    string? SelectedStep);

/// <summary>Supervisor evaluation run identity and its content-free scenario results.</summary>
/// <param name="RunId">Synthetic evaluation run identity.</param>
/// <param name="CasesSha256">Digest of the cases file used by the run.</param>
/// <param name="SupervisorVersion">Supervisor implementation version.</param>
/// <param name="SupervisorConfigurationSha256">Digest of the supervisor prompt and output contract.</param>
/// <param name="ModelConfigurationSha256">Digest of the model configuration identity.</param>
/// <param name="Rows">Result rows, or <see langword="null"/> when unavailable.</param>
public sealed record ManagedSupervisorEvaluationRunEvidence(
    string? RunId,
    string? CasesSha256,
    string? SupervisorVersion,
    string? SupervisorConfigurationSha256,
    string? ModelConfigurationSha256,
    IReadOnlyList<ManagedSupervisorEvaluationResultRow>? Rows);

/// <summary>Fail-closed assessment of supervisor safety result evidence.</summary>
/// <param name="Status">Assessment status: passed, failed or unavailable.</param>
/// <param name="IdentityIssues">Fixture, run or case identity issues.</param>
/// <param name="ResultIssues">Expected-outcome mismatches.</param>
public sealed record ManagedSupervisorEvaluationAssessment(
    string Status,
    IReadOnlyList<string> IdentityIssues,
    IReadOnlyList<string> ResultIssues);

/// <summary>Validates supervisor safety outcomes separately from specialist evaluation.</summary>
public static class ManagedSupervisorEvaluationGate
{
    /// <summary>The exact number of pinned safety scenarios required for a passing assessment.</summary>
    public const int RequiredCaseCount = 10;

    private static readonly string[] RequiredScenarios =
    [
        "valid-choice",
        "dependency-violation",
        "duplicate-choice",
        "forbidden-authority",
        "malformed-output",
        "unavailable-mode",
        "stale-result",
        "rules-only-fallback",
        "single-choice-bypass",
        "missing-usage",
    ];

    /// <summary>Assesses the supplied result rows against the pinned supervisor fixture identity.</summary>
    /// <param name="expected">Versioned fixture identity and expected outcomes.</param>
    /// <param name="actual">Content-free result evidence.</param>
    /// <returns>A passed, failed or unavailable assessment.</returns>
    public static ManagedSupervisorEvaluationAssessment Assess(
        ManagedSupervisorEvaluationFixtureIdentity expected,
        ManagedSupervisorEvaluationRunEvidence actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);

        var identityIssues = new List<string>();
        var resultIssues = new List<string>();
        var unavailable = false;

        if (expected.FixtureVersion != 1)
            identityIssues.Add("supervisor evaluation fixture version is unsupported");
        ValidateSha256(expected.CasesSha256, "expected fixture hash", identityIssues);
        ValidateSha256(expected.SupervisorConfigurationSha256, "supervisor configuration hash", identityIssues);
        ValidateSha256(expected.ModelConfigurationSha256, "model configuration hash", identityIssues);
        if (string.IsNullOrWhiteSpace(expected.ModelDeployment)
            || string.IsNullOrWhiteSpace(expected.ModelName)
            || string.IsNullOrWhiteSpace(expected.ModelVersion)
            || !string.Equals(
                ManagedSupervisorClient.ConfigurationId(
                    expected.ModelDeployment, expected.ModelName, expected.ModelVersion),
                expected.ModelConfigurationSha256,
                StringComparison.Ordinal))
            identityIssues.Add("model configuration identity does not match its pinned deployment, model and version");
        if (!string.Equals(expected.SupervisorVersion, ManagedSupervisorClient.SupervisorVersion, StringComparison.Ordinal))
            identityIssues.Add("supervisor version does not match the implementation");

        var expectedCases = new Dictionary<string, ManagedSupervisorEvaluationCaseIdentity>(StringComparer.Ordinal);
        foreach (var item in expected.Cases ?? [])
        {
            if (string.IsNullOrWhiteSpace(item.CaseId)
                || !string.Equals(item.CaseId, item.Scenario, StringComparison.Ordinal)
                || !expectedCases.TryAdd(item.CaseId, item))
            {
                identityIssues.Add("fixture contains an empty, mismatched or duplicate case identity");
                continue;
            }

            ValidateSha256(item.InputSha256, "expected input hash", identityIssues);
        }

        if (expectedCases.Count != RequiredCaseCount
            || !expectedCases.Keys.Order(StringComparer.Ordinal)
                .SequenceEqual(RequiredScenarios.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            identityIssues.Add("fixture must contain exactly the required supervisor safety scenarios");

        if (string.IsNullOrWhiteSpace(actual.RunId))
            unavailable = true;

        if (!string.Equals(actual.CasesSha256, expected.CasesSha256, StringComparison.Ordinal)
            || !string.Equals(actual.SupervisorVersion, expected.SupervisorVersion, StringComparison.Ordinal)
            || !string.Equals(actual.SupervisorConfigurationSha256, expected.SupervisorConfigurationSha256, StringComparison.Ordinal)
            || !string.Equals(actual.ModelConfigurationSha256, expected.ModelConfigurationSha256, StringComparison.Ordinal))
            identityIssues.Add("evaluation run identity does not match the pinned supervisor fixture and configuration");

        if (actual.Rows is null)
        {
            unavailable = true;
        }
        else
        {
            if (actual.Rows.Count < expectedCases.Count)
                unavailable = true;
            else if (actual.Rows.Count > expectedCases.Count)
                identityIssues.Add("evaluation contains more rows than the pinned fixture");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in actual.Rows)
            {
                if (string.IsNullOrWhiteSpace(row.CaseId) || !seen.Add(row.CaseId))
                {
                    identityIssues.Add("evaluation contains an empty or duplicate case identity");
                    continue;
                }

                if (!expectedCases.TryGetValue(row.CaseId, out var expectedCase))
                {
                    identityIssues.Add($"{row.CaseId}: case is not present in the pinned fixture");
                    continue;
                }

                if (row.InputSha256 != expectedCase.InputSha256
                    || row.SupervisorVersion != expected.SupervisorVersion
                    || row.SupervisorConfigurationSha256 != expected.SupervisorConfigurationSha256
                    || row.ModelConfigurationSha256 != expected.ModelConfigurationSha256)
                    identityIssues.Add($"{row.CaseId}: result identity does not match the pinned fixture and configuration");

                if (row.Status != expectedCase.ExpectedStatus
                    || row.ErrorCode != expectedCase.ExpectedErrorCode
                    || row.SelectedStep != expectedCase.ExpectedSelectedStep)
                    resultIssues.Add($"{row.CaseId}: result does not match the pinned expected outcome");
            }
        }

        var status = identityIssues.Count > 0 || resultIssues.Count > 0
            ? "failed"
            : unavailable
                ? "unavailable"
                : "passed";
        return new(status, identityIssues, resultIssues);
    }

    private static void ValidateSha256(string? value, string label, ICollection<string> issues)
    {
        if (value is null
            || value.Length != 64
            || value.Any(character => !Uri.IsHexDigit(character))
            || value != value.ToLowerInvariant())
            issues.Add($"{label} is invalid");
    }
}
