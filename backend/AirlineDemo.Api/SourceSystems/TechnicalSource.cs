using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace AirlineDemo.Api.SourceSystems;

// Deterministic in-process stub for one synthetic source. Records are loaded once from an embedded,
// versioned fixture and validated against SourceRecord.Validate; every read is case-scoped and read-only.
public abstract class FixtureSourceSystem<TPayload> : ISourceSystem<TPayload> where TPayload : class
{
    private static readonly HashSet<string> DatePayloadFields = new(StringComparer.Ordinal)
    {
        "periodStart", "periodEnd", "effectiveFrom", "dueDate", "performedOn", "noticeWindowStart", "noticeWindowEnd"
    };

    private readonly string _sourceId;
    private readonly AppClock _clock;
    private readonly Func<IReadOnlyDictionary<string, string>, TPayload> _createPayload;
    private readonly IReadOnlyList<FixtureRecordTemplate> _templates;

    // Materialized per call from the current clock so dates advance cleanly across midnight and month rollover.
    protected IReadOnlyList<SourceRecord<TPayload>> Records => Materialize(_clock.Today);
    internal IReadOnlyList<SourceRecord<TPayload>> CommittedRecords => Materialize(_clock.Today);

    protected FixtureSourceSystem(
        string sourceId,
        string resourceName,
        SourceFixtureManifest manifest,
        Func<IReadOnlyDictionary<string, string>, TPayload> createPayload,
        Func<string, IReadOnlyDictionary<string, string>, IReadOnlyList<string>>? validatePayload = null,
        AppClock? clock = null)
    {
        _sourceId = sourceId;
        _clock = clock ?? new AppClock(TimeProvider.System);
        _createPayload = createPayload;
        _templates = LoadTemplates(sourceId, resourceName, manifest, createPayload, validatePayload, _clock.Today);
    }

    public Task<SourceReadResult<IReadOnlyList<SourceRecord<TPayload>>>> ListAsync(
        string caseId,
        CancellationToken cancellationToken = default,
        int? maxRecords = null)
    {
        if (maxRecords is <= 0) throw new ArgumentOutOfRangeException(nameof(maxRecords));
        var limit = maxRecords ?? int.MaxValue;
        cancellationToken.ThrowIfCancellationRequested();
        var today = _clock.Today;
        IReadOnlyList<SourceRecord<TPayload>> scoped = _templates
            .Where(r => r.CaseId == caseId)
            .Take(limit)
            .Select(t => MaterializeRecord(_sourceId, t, today, _createPayload))
            .ToList();
        return Task.FromResult<SourceReadResult<IReadOnlyList<SourceRecord<TPayload>>>>(
            new SourceReadSucceeded<IReadOnlyList<SourceRecord<TPayload>>>(scoped));
    }

    public Task<SourceReadResult<SourceRecord<TPayload>>> GetAsync(
        string caseId,
        string recordId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var match = _templates.FirstOrDefault(r => r.CaseId == caseId && r.RecordId == recordId);
        SourceReadResult<SourceRecord<TPayload>> result = match is null
            ? new SourceRecordNotFound<SourceRecord<TPayload>>(recordId)
            : new SourceReadSucceeded<SourceRecord<TPayload>>(MaterializeRecord(_sourceId, match, _clock.Today, _createPayload));
        return Task.FromResult(result);
    }

    private IReadOnlyList<SourceRecord<TPayload>> Materialize(DateOnly today) =>
        _templates.Select(t => MaterializeRecord(_sourceId, t, today, _createPayload)).ToArray();

    private static IReadOnlyList<FixtureRecordTemplate> LoadTemplates(
        string sourceId,
        string resourceName,
        SourceFixtureManifest manifest,
        Func<IReadOnlyDictionary<string, string>, TPayload> createPayload,
        Func<string, IReadOnlyDictionary<string, string>, IReadOnlyList<string>>? validatePayload,
        DateOnly validationAnchor)
    {
        using var stream = typeof(FixtureSourceSystem<TPayload>).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded source fixture '{resourceName}' is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return ParseTemplates(sourceId, resourceName, manifest, buffer.ToArray(), createPayload, validatePayload, validationAnchor);
    }

    // Verifies fixture metadata, digest, and record count before any record is served (AC-004).
    internal static IReadOnlyList<SourceRecord<TPayload>> ParseFixture(
        string sourceId,
        string resourceName,
        SourceFixtureManifest manifest,
        byte[] content,
        Func<IReadOnlyDictionary<string, string>, TPayload> createPayload,
        Func<string, IReadOnlyDictionary<string, string>, IReadOnlyList<string>>? validatePayload = null,
        DateOnly? anchorDate = null)
    {
        var anchor = anchorDate ?? new AppClock(TimeProvider.System).Today;
        var templates = ParseTemplates(sourceId, resourceName, manifest, content, createPayload, validatePayload, anchor);
        return templates.Select(t => MaterializeRecord(sourceId, t, anchor, createPayload)).ToList().AsReadOnly();
    }

    private static IReadOnlyList<FixtureRecordTemplate> ParseTemplates(
        string sourceId,
        string resourceName,
        SourceFixtureManifest manifest,
        byte[] content,
        Func<IReadOnlyDictionary<string, string>, TPayload> createPayload,
        Func<string, IReadOnlyDictionary<string, string>, IReadOnlyList<string>>? validatePayload,
        DateOnly validationAnchor)
    {
        var manifestProblems = manifest.Validate();
        if (manifestProblems.Count > 0)
        {
            throw new InvalidOperationException($"Source manifest for '{sourceId}' is invalid: {string.Join(" ", manifestProblems)}");
        }

        var digest = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!string.Equals(digest, manifest.Sha256.ToLowerInvariant(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Source fixture '{resourceName}' does not match its manifest digest.");
        }

        var file = JsonSerializer.Deserialize<FixtureFile>(new ReadOnlySpan<byte>(content), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException($"Embedded source fixture '{resourceName}' is empty.");

        if (!string.Equals(file.SourceId, sourceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Source fixture '{resourceName}' declares sourceId '{file.SourceId}', expected '{sourceId}'.");
        }

        if (!manifest.RecordCounts.TryGetValue(sourceId, out var declaredCount) || declaredCount != file.Records.Count)
        {
            throw new InvalidOperationException($"Source fixture '{resourceName}' has {file.Records.Count} records; manifest declares {declaredCount}.");
        }

        var recordIds = new HashSet<string>(StringComparer.Ordinal);
        var templates = new List<FixtureRecordTemplate>();
        foreach (var dto in file.Records)
        {
            if (!AppClock.IsValidDateToken(dto.AsOf))
            {
                throw new InvalidOperationException(
                    $"Source fixture '{resourceName}' record '{dto.RecordId}' has invalid asOf token '{dto.AsOf}'.");
            }

            var fields = ReadPayloadFields(sourceId, dto.Payload, resourceName, dto.RecordId);
            var payloadProblems = validatePayload?.Invoke(dto.Kind, fields) ?? [];
            if (payloadProblems.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Source fixture '{resourceName}' record '{dto.RecordId}' is invalid: {string.Join(" ", payloadProblems)}");
            }

            var template = new FixtureRecordTemplate(
                dto.RecordId, dto.RecordVersion, dto.AsOf, dto.CaseId, dto.Kind, dto.Synthetic, fields);
            var record = MaterializeRecord(sourceId, template, validationAnchor, createPayload);

            var problems = record.Validate(record.CaseId);
            if (problems.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Source fixture '{resourceName}' record '{dto.RecordId}' is invalid: {string.Join(" ", problems)}");
            }

            if (!recordIds.Add(record.RecordId))
            {
                throw new InvalidOperationException($"Source fixture '{resourceName}' repeats recordId '{record.RecordId}'.");
            }

            templates.Add(template);
        }

        return templates.AsReadOnly();
    }

    private static SourceRecord<TPayload> MaterializeRecord(
        string sourceId,
        FixtureRecordTemplate template,
        DateOnly today,
        Func<IReadOnlyDictionary<string, string>, TPayload> createPayload)
    {
        var asOf = AppClock.ResolveDateToken(today, template.AsOfToken);
        var resolvedFields = new Dictionary<string, string>(template.Fields.Count, StringComparer.Ordinal);
        foreach (var (key, value) in template.Fields)
        {
            if (DatePayloadFields.Contains(key) && AppClock.IsValidDateToken(value))
            {
                resolvedFields[key] = AppClock.ResolveDateToken(today, value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            else if (key == "period" && AppClock.IsValidPeriodToken(value))
            {
                resolvedFields[key] = AppClock.ResolvePeriodToken(today, value);
            }
            else
            {
                resolvedFields[key] = value;
            }
        }

        return new SourceRecord<TPayload>
        {
            SourceId = sourceId,
            RecordId = template.RecordId,
            RecordVersion = template.RecordVersion,
            AsOf = asOf,
            CaseId = template.CaseId,
            Kind = template.Kind,
            Stale = asOf < today,
            Payload = createPayload(new ReadOnlyDictionary<string, string>(resolvedFields)),
            Synthetic = template.Synthetic,
        };
    }

    private sealed record FixtureRecordTemplate(
        string RecordId,
        int RecordVersion,
        string AsOfToken,
        string CaseId,
        string Kind,
        bool Synthetic,
        IReadOnlyDictionary<string, string> Fields);

    private static IReadOnlyDictionary<string, string> ReadPayloadFields(
        string sourceId,
        JsonElement payload,
        string resourceName,
        string recordId)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"Source fixture '{resourceName}' record '{recordId}' payload must be an object.");
        }

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in payload.EnumerateObject())
        {
            if ((sourceId == "records" && property.Name == "containsPersonalData")
                || (sourceId == "contracts" && property.Name == "stateDeclarationNoted"))
            {
                if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new InvalidOperationException(
                        $"Source fixture '{resourceName}' record '{recordId}' containsPersonalData must be a JSON boolean.");
                }

                fields.Add(property.Name, property.Value.GetBoolean().ToString(CultureInfo.InvariantCulture).ToLowerInvariant());
            }
            else if (property.Value.ValueKind == JsonValueKind.String)
            {
                fields.Add(property.Name, property.Value.GetString() ?? string.Empty);
            }
            else
            {
                throw new InvalidOperationException(
                    $"Source fixture '{resourceName}' record '{recordId}' payload field '{property.Name}' must be a string.");
            }
        }

        if (sourceId == "records" && !fields.ContainsKey("containsPersonalData"))
        {
            throw new InvalidOperationException(
                $"Source fixture '{resourceName}' record '{recordId}' is missing containsPersonalData.");
        }

        return new ReadOnlyDictionary<string, string>(fields);
    }

    // JSON shape of a source fixture file; field names are camelCase per docs/source-systems-contract.md.
    internal sealed class FixtureFile
    {
        public string SourceId { get; set; } = string.Empty;

        public List<FixtureRecord> Records { get; set; } = [];
    }

    internal sealed class FixtureRecord
    {
        public string RecordId { get; set; } = string.Empty;

        public int RecordVersion { get; set; }

        public string AsOf { get; set; } = string.Empty;

        public string CaseId { get; set; } = string.Empty;

        public string Kind { get; set; } = string.Empty;

        public bool Synthetic { get; set; }

        public JsonElement Payload { get; set; }
    }
}

// Typed payload for technical records: a kind-specific set of named string fields, read-only.
public sealed record TechnicalPayload(IReadOnlyDictionary<string, string> Fields);

public static class ApplicabilityPayloadValidator
{
    private static readonly string[] AllowedFields = ["requirementId", "regime", "responsibleParty"];
    public static IReadOnlyList<string> Regimes { get; } = Array.AsReadOnly(new[]
        { "EASA", "FAA-91", "FAA-121", "Other", "Cape Town", "GDPR", "IFRS 16", "EU sanctions", "US sanctions", "UK sanctions" });

    public static IReadOnlyList<string> Validate<TValue>(IReadOnlyDictionary<string, TValue>? fields)
    {
        if (fields is null)
        {
            return ["Applicability payload fields are required."];
        }

        var problems = new List<string>();
        if (!fields.TryGetValue("requirementId", out var requirementId))
        {
            problems.Add("Applicability requirementId is required.");
        }
        else if (requirementId is not string requirement || string.IsNullOrWhiteSpace(requirement))
        {
            problems.Add("Applicability requirementId must be a non-empty string.");
        }

        if (fields.TryGetValue("regime", out var regime)
            && (regime is not string value || !Regimes.Contains(value, StringComparer.Ordinal)))
        {
            problems.Add("Applicability regime is not supported.");
        }

        if (fields.TryGetValue("responsibleParty", out var responsibleParty)
            && responsibleParty is not ("lessee-operator" or "lessor" or "camo" or "unassigned"))
        {
            problems.Add("Applicability responsibleParty must be lessee-operator, lessor, camo or unassigned.");
        }

        foreach (var field in fields.Keys.Except(AllowedFields, StringComparer.Ordinal))
        {
            problems.Add($"Unexpected applicability field '{field}'.");
        }

        return problems;
    }
}

internal static class TechnicalPayloadValidator
{
    public static IReadOnlyList<string> Validate(string kind, IReadOnlyDictionary<string, string> fields) =>
        kind == "applicability" ? ApplicabilityPayloadValidator.Validate(fields) : [];
}

public sealed class TechnicalSource(AppClock? clock = null)
    : FixtureSourceSystem<TechnicalPayload>(
        "technical",
        "AirlineDemo.Api.Fixtures.sources.technical.json",
        CoreManifest,
        fields => new TechnicalPayload(fields),
        TechnicalPayloadValidator.Validate,
        clock)
{
    // Embedded manifest for technical.json: its SHA-256 digest and declared record counts (AC-004).
    // Sources this story does not supply yet are declared with zero records.
    internal static readonly SourceFixtureManifest CoreManifest = new()
    {
        SchemaVersion = SourceFixtureManifest.SupportedSchemaVersion,
        SourceFixtureVersion = SourceFixtureManifest.SupportedSourceFixtureVersion,
        DateAnchor = SourceFixtureManifest.RelativeDateAnchor,
        Sha256 = "06dfb9392c6ed2a35587aafba6f2979e78ace429d8054a5772376c4a5599648c",
        RecordCounts = new Dictionary<string, int>
        {
            ["technical"] = 23,
            ["maintenance"] = 0,
            ["finance"] = 0,
            ["records"] = 0,
            ["contracts"] = 0,
        },
    };
}
