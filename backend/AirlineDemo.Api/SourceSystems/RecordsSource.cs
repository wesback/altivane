using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace AirlineDemo.Api.SourceSystems;

// Typed payload for records-index entries: document metadata only, never document content.
public sealed record RecordsPayload
{
    public RecordsPayload(IReadOnlyDictionary<string, string> fields)
    {
        Fields = new ReadOnlyDictionary<string, string>(
            fields.ToDictionary(field => field.Key, field => field.Value, StringComparer.Ordinal));
        DocumentId = Fields.GetValueOrDefault("documentId") ?? string.Empty;
        DocumentVersion = Fields.GetValueOrDefault("documentVersion") ?? string.Empty;
        DocumentType = Fields.GetValueOrDefault("documentType") ?? string.Empty;
        ParseStatus = Fields.GetValueOrDefault("parseStatus") ?? string.Empty;
        ContainsPersonalData = bool.TryParse(Fields.GetValueOrDefault("containsPersonalData"), out var marker) && marker;
    }

    public string DocumentId { get; }

    public string DocumentVersion { get; }

    [JsonIgnore]
    public string DocumentType { get; }

    [JsonIgnore]
    public string ParseStatus { get; }

    public bool ContainsPersonalData { get; }

    [JsonIgnore]
    public IReadOnlyDictionary<string, string> Fields { get; }
}

// Synthetic document index over the case's evidence metadata.
public sealed class RecordsSource(AppClock? clock = null)
    : FixtureSourceSystem<RecordsPayload>(
        "records",
        "AirlineDemo.Api.Fixtures.sources.records.json",
        CoreManifest,
        fields => new RecordsPayload(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["documentId"] = fields["documentId"],
            ["documentVersion"] = fields["documentVersion"],
            ["containsPersonalData"] = fields["containsPersonalData"],
            ["documentType"] = fields["documentType"],
            ["parseStatus"] = fields["parseStatus"],
        }),
        clock: clock)
{
    // Embedded manifest for records.json: its SHA-256 digest and declared record counts (AC-004).
    internal static readonly SourceFixtureManifest CoreManifest = new()
    {
        SchemaVersion = SourceFixtureManifest.SupportedSchemaVersion,
        SourceFixtureVersion = SourceFixtureManifest.SupportedSourceFixtureVersion,
        DateAnchor = SourceFixtureManifest.RelativeDateAnchor,
        Sha256 = "e0f529d148699e17f5eb9d68ff51160809b33b8fd3a6a22c716c6c27b7902920",
        RecordCounts = new Dictionary<string, int>
        {
            ["technical"] = 0,
            ["maintenance"] = 0,
            ["finance"] = 0,
            ["records"] = 10,
            ["contracts"] = 0,
        },
    };
}
