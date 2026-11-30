using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirlineDemo.Api.SourceSystems;

public sealed record SpecialistReviewFlag(
    string RelatedRequirementId,
    string Topic,
    string Result,
    string? Regime = null)
{
    private static readonly string[] Topics = ["sanctions", "cape_town", "ifrs16", "gdpr", "other"];
    private static readonly string[] Results = ["specialist_review_required", "not_assessed"];
    private static readonly string[] Regimes = ["EU", "US", "UK"];
    private static readonly string[] Fields = ["relatedRequirementId", "topic", "result", "regime"];

    public static bool TryParse(IReadOnlyDictionary<string, string> fields, out SpecialistReviewFlag? flag)
    {
        ArgumentNullException.ThrowIfNull(fields);
        flag = null;
        if (fields.Keys.Any(key => !Fields.Contains(key, StringComparer.Ordinal))
            || !fields.TryGetValue("relatedRequirementId", out var relatedRequirementId)
            || string.IsNullOrWhiteSpace(relatedRequirementId)
            || !fields.TryGetValue("topic", out var topic)
            || !Topics.Contains(topic, StringComparer.Ordinal)
            || !fields.TryGetValue("result", out var result)
            || !Results.Contains(result, StringComparer.Ordinal))
        {
            return false;
        }

        if (topic == "sanctions")
        {
            if (fields.Count != 4
                || !fields.TryGetValue("regime", out var regime)
                || !Regimes.Contains(regime, StringComparer.Ordinal))
            {
                return false;
            }

            flag = new SpecialistReviewFlag(relatedRequirementId, topic, result, regime);
            return true;
        }

        if (fields.Count != 3 || fields.ContainsKey("regime"))
            return false;

        flag = new SpecialistReviewFlag(relatedRequirementId, topic, result);
        return true;
    }

    public static SpecialistReviewFlag Parse(IReadOnlyDictionary<string, string> fields) =>
        TryParse(fields, out var flag)
            ? flag!
            : throw new InvalidDataException("Contracts specialist_flag payload is invalid.");
}

public sealed record CapeTownInterestEvidence(
    string InternationalInterestRef,
    string RegistrationRef,
    string Idera,
    bool StateDeclarationNoted);

public sealed record ContractsPayload(
    IReadOnlyDictionary<string, string> Fields,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    CapeTownInterestEvidence? CapeTownInterest = null)
{
    private static readonly string[] ClauseFields =
        ["clauseId", "obligation", "noticeWindowStart", "noticeWindowEnd", "noticeWindowDays"];
    private static readonly string[] SpecialistFields = ["relatedRequirementId", "topic", "result", "regime"];

    public static ContractsPayload FromFields(IReadOnlyDictionary<string, string> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Keys.Any(key => key is "internationalInterestRef" or "registrationRef" or "idera" or "stateDeclarationNoted"))
        {
            if (fields.Count != 4
                || !fields.TryGetValue("internationalInterestRef", out var internationalInterestRef)
                || string.IsNullOrWhiteSpace(internationalInterestRef)
                || !fields.TryGetValue("registrationRef", out var registrationRef)
                || string.IsNullOrWhiteSpace(registrationRef)
                || !fields.TryGetValue("idera", out var idera)
                || !new[] { "present", "absent", "not_recorded" }.Contains(idera, StringComparer.Ordinal)
                || !fields.TryGetValue("stateDeclarationNoted", out var stateDeclarationNoted)
                || stateDeclarationNoted is not ("true" or "false"))
            {
                throw new InvalidDataException("Contracts cape_town_interest payload is invalid.");
            }

            return new ContractsPayload(fields, new CapeTownInterestEvidence(
                internationalInterestRef, registrationRef, idera, stateDeclarationNoted == "true"));
        }

        if (fields.Keys.Any(key => SpecialistFields.Contains(key, StringComparer.Ordinal))
            || fields.Count != ClauseFields.Length
            || ClauseFields.Any(key => !fields.ContainsKey(key)))
        {
            _ = SpecialistReviewFlag.Parse(fields);
        }

        return new ContractsPayload(fields);
    }

    internal static ContractsPayload FromJsonPayload(string kind, JsonElement payload)
    {
        if (kind == "cape_town_interest")
        {
            var interest = ParseCapeTownInterest(payload, false);
            var fields = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["internationalInterestRef"] = interest.InternationalInterestRef,
                ["registrationRef"] = interest.RegistrationRef,
                ["idera"] = interest.Idera,
                ["stateDeclarationNoted"] = interest.StateDeclarationNoted ? "true" : "false",
            });
            return new ContractsPayload(fields, interest);
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (payload.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Contracts payload must be an object.");
        foreach (var property in payload.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String || !values.TryAdd(property.Name, property.Value.GetString()!))
                throw new InvalidDataException("Contracts payload fields must be unique strings.");
        }
        return FromFields(new ReadOnlyDictionary<string, string>(values));
    }
    internal static CapeTownInterestEvidence ParsePinnedCapeTownInterest(JsonElement payload)
    {
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("fields", out var fields))
            return ParseCapeTownInterest(fields, true);
        return ParseCapeTownInterest(payload, false);
    }

    private static CapeTownInterestEvidence ParseCapeTownInterest(JsonElement payload, bool allowStringBoolean)
    {
        string[] fields = ["internationalInterestRef", "registrationRef", "idera", "stateDeclarationNoted"];
        if (payload.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Contracts cape_town_interest payload is invalid.");
        var properties = payload.EnumerateObject().ToArray();
        if (properties.Length != fields.Length
            || properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length
            || fields.Any(field => !payload.TryGetProperty(field, out _)))
        {
            throw new InvalidDataException("Contracts cape_town_interest payload is invalid.");
        }

        var internationalInterestRef = payload.GetProperty("internationalInterestRef");
        var registrationRef = payload.GetProperty("registrationRef");
        var idera = payload.GetProperty("idera");
        var stateDeclarationNoted = payload.GetProperty("stateDeclarationNoted");
        if (internationalInterestRef.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(internationalInterestRef.GetString())
            || registrationRef.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(registrationRef.GetString())
            || idera.ValueKind != JsonValueKind.String
            || !new[] { "present", "absent", "not_recorded" }.Contains(idera.GetString(), StringComparer.Ordinal)
            || stateDeclarationNoted.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                && !(allowStringBoolean && stateDeclarationNoted.ValueKind == JsonValueKind.String
                    && stateDeclarationNoted.GetString() is "true" or "false"))
        {
            throw new InvalidDataException("Contracts cape_town_interest payload is invalid.");
        }

        return new CapeTownInterestEvidence(
            internationalInterestRef.GetString()!,
            registrationRef.GetString()!,
            idera.GetString()!,
            stateDeclarationNoted.ValueKind == JsonValueKind.True
                || stateDeclarationNoted.ValueKind == JsonValueKind.String && stateDeclarationNoted.GetString() == "true");
    }
}

public sealed class ContractsSource(AppClock? clock = null)
    : FixtureSourceSystem<ContractsPayload>(
        "contracts",
        ResourceName,
        CoreManifest,
        ContractsPayload.FromFields,
        clock: clock)
{
    private const string ResourceName = "AirlineDemo.Api.Fixtures.sources.contracts.json";
    internal static IReadOnlyList<SourceRecord<ContractsPayload>> ParseFixture(
        string resourceName,
        SourceFixtureManifest manifest,
        byte[] content,
        DateOnly? anchorDate = null)
    {
        try
        {
            return FixtureSourceSystem<ContractsPayload>.ParseFixture(
                "contracts", resourceName, manifest, content, ContractsPayload.FromFields, anchorDate: anchorDate);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException(exception.Message, exception);
        }
    }

    // Embedded manifest for contracts.json: its SHA-256 digest and declared record counts (AC-004).
    internal static readonly SourceFixtureManifest CoreManifest = new()
    {
        SchemaVersion = SourceFixtureManifest.SupportedSchemaVersion,
        SourceFixtureVersion = SourceFixtureManifest.SupportedSourceFixtureVersion,
        DateAnchor = SourceFixtureManifest.RelativeDateAnchor,
        Sha256 = "736a06f060530808868a274d64e42db8ad83610f2090d47ec7e1b8d4eae15e84",
        RecordCounts = new Dictionary<string, int>
        {
            ["technical"] = 0,
            ["maintenance"] = 0,
            ["finance"] = 0,
            ["records"] = 0,
            ["contracts"] = 29,
        },
    };
}
