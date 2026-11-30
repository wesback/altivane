using System.Globalization;
using System.Text.RegularExpressions;

namespace AirlineDemo.Api.SourceSystems;

// Versioned metadata that describes a source fixture set.
public sealed record SourceFixtureManifest
{
    public const string SupportedSchemaVersion = "1";

    public const string SupportedSourceFixtureVersion = "1.1.7";

    public static readonly IReadOnlyList<string> RequiredSources =
        ["technical", "maintenance", "finance", "records", "contracts"];

    private static readonly Regex Sha256Pattern = new(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);

    public const string RelativeDateAnchor = "relative";

    public string SchemaVersion { get; init; } = string.Empty;

    public string SourceFixtureVersion { get; init; } = string.Empty;

    // Date anchor mode ("relative") or legacy YYYY-MM-DD calendar date for test fixtures.
    public string DateAnchor { get; init; } = string.Empty;

    // Legacy calendar date serialized as YYYY-MM-DD (retained for test compatibility).
    public string ScenarioDate { get; init; } = string.Empty;

    // Hex-encoded SHA-256 digest of the fixture payload.
    public string Sha256 { get; init; } = string.Empty;

    // Declared record count per source; every entry in RequiredSources must be present.
    public IReadOnlyDictionary<string, int> RecordCounts { get; init; } = new Dictionary<string, int>();

    // Returns every metadata violation. An empty list means the manifest is valid.
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();

        if (SchemaVersion != SupportedSchemaVersion)
        {
            problems.Add($"schemaVersion '{SchemaVersion}' is not supported; expected '{SupportedSchemaVersion}'.");
        }

        if (string.IsNullOrWhiteSpace(SourceFixtureVersion))
        {
            problems.Add("sourceFixtureVersion is required.");
        }
        else if (SourceFixtureVersion is not ("2026.10.1" or "2026.10.2" or "2026.10.3" or "2026.10.4" or "1.1.0" or "1.1.1" or "1.1.2" or "1.1.3" or "1.1.4" or "1.1.5" or "1.1.6" or SupportedSourceFixtureVersion))
        {
            problems.Add($"sourceFixtureVersion '{SourceFixtureVersion}' is not supported; expected a legacy 2026.10 version, '1.1.0', '1.1.1', '1.1.2', '1.1.3', '1.1.4', '1.1.5', '1.1.6', or '{SupportedSourceFixtureVersion}'.");
        }

        var hasRelativeAnchor = string.Equals(DateAnchor, RelativeDateAnchor, StringComparison.Ordinal);
        var hasLegacyDate = !string.IsNullOrWhiteSpace(ScenarioDate)
            && DateOnly.TryParseExact(ScenarioDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        if (!hasRelativeAnchor && !hasLegacyDate)
        {
            problems.Add($"dateAnchor must be '{RelativeDateAnchor}' (or a valid YYYY-MM-DD date).");
        }

        if (Sha256 is null || !Sha256Pattern.IsMatch(Sha256))
        {
            problems.Add("sha256 must be 64 hexadecimal characters.");
        }

        if (RecordCounts is null)
        {
            problems.Add("recordCounts is required.");
            return problems;
        }

        foreach (var source in RequiredSources)
        {
            if (!RecordCounts.TryGetValue(source, out var count))
            {
                problems.Add($"recordCounts is missing a count for source '{source}'.");
            }
            else if (count < 0)
            {
                problems.Add($"recordCounts for source '{source}' must not be negative.");
            }
        }

        return problems;
    }
}
