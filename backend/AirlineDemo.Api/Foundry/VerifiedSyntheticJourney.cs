using System.Collections.ObjectModel;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.SourceSystems;

namespace AirlineDemo.Api.Foundry;

public sealed record VerifiedSyntheticJourneyIdentity(
    string JourneyId,
    string FixtureVersion,
    string PackDigest,
    IReadOnlyList<string> Roles);

public sealed class VerifiedSyntheticSourcePacket
{
    private readonly byte[] _bytes;

    internal VerifiedSyntheticSourcePacket(string sourceId, string digest, byte[] bytes)
    {
        SourceId = sourceId;
        Digest = digest;
        _bytes = bytes.ToArray();
    }

    public string SourceId { get; }
    public string Digest { get; }
    public byte[] ReadBytes() => _bytes.ToArray();
}

public sealed class VerifiedSyntheticFixturePacket
{
    internal VerifiedSyntheticFixturePacket(
        VerifiedSyntheticJourneyIdentity identity,
        IReadOnlyDictionary<string, VerifiedSyntheticSourcePacket> sources,
        byte[] agentFixtureBytes,
        IReadOnlyList<SourceBasisPin> sourcePins,
        string documentText,
        string nativeAssessmentDocumentText,
        string responseText,
        string responseDigest)
    {
        Identity = identity;
        Sources = new ReadOnlyDictionary<string, VerifiedSyntheticSourcePacket>(
            new Dictionary<string, VerifiedSyntheticSourcePacket>(sources, StringComparer.Ordinal));
        AgentFixtureBytes = agentFixtureBytes.ToArray();
        SourcePins = Array.AsReadOnly(sourcePins.ToArray());
        DocumentText = documentText;
        NativeAssessmentDocumentText = nativeAssessmentDocumentText;
        ResponseText = responseText;
        ResponseDigest = responseDigest;
    }

    public VerifiedSyntheticJourneyIdentity Identity { get; }
    public IReadOnlyDictionary<string, VerifiedSyntheticSourcePacket> Sources { get; }
    public byte[] ReadAgentFixtureBytes() => AgentFixtureBytes.ToArray();
    internal IReadOnlyList<SourceBasisPin> SourcePins { get; }
    internal string DocumentText { get; }
    internal string NativeAssessmentDocumentText { get; }
    internal string ResponseText { get; }
    internal string ResponseDigest { get; }
    internal AgentIntegrationFixture ReadAgentFixture(DateOnly? anchorDate = null) =>
        AgentIntegrationFixture.Parse(AgentFixtureBytes, anchorDate);
    public byte[] ReadSourceBytes(string sourceId) =>
        Sources.TryGetValue(sourceId, out var source)
            ? source.ReadBytes()
            : throw new InvalidOperationException($"Unknown verified fixture source '{sourceId}'.");

    private byte[] AgentFixtureBytes { get; }
}

internal sealed class VerifiedSyntheticDocumentProcessor(VerifiedSyntheticFixturePacket packet) : IDocumentProcessingService
{
    public IReadOnlyList<string> ListDocuments(string caseFolder)
    {
        EnsureCase(caseFolder);
        return [VerifiedSyntheticJourney.DocumentName];
    }

    public ExtractedDocument Extract(string caseFolder, string fileName, int attempt)
    {
        EnsureCase(caseFolder);
        if (fileName != VerifiedSyntheticJourney.DocumentName)
            throw new ManagedWorkflowException("fixture_document_invalid");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempt);
        return new ExtractedDocument(fileName, "extracted", packet.DocumentText, attempt);
    }

    private static void EnsureCase(string caseFolder)
    {
        if (caseFolder != VerifiedSyntheticJourney.AllowedCaseId)
            throw new ManagedWorkflowException("fixture_case_invalid");
    }
}

internal sealed class VerifiedSyntheticSourceReader
{
    private readonly GovernedSourceReader _reader;

    internal VerifiedSyntheticSourceReader(VerifiedSyntheticFixturePacket packet, SourceReadBudget budget, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(packet);
        _reader = new GovernedSourceReader(new FixtureSources(new AppClock(time)), budget, time);
    }

    internal Task<GovernedSourceReadResult> ReadAsync(
        string sessionId, string caseId, string sourceId, string mode, DateTimeOffset requestedAt,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(caseId, VerifiedSyntheticJourney.AllowedCaseId, StringComparison.Ordinal))
            throw new ManagedWorkflowException("fixture_case_invalid");
        return _reader.ReadAsync(sessionId, caseId, sourceId, null, mode, requestedAt, cancellationToken);
    }

    private sealed class FixtureSources(AppClock clock) : IServiceProvider
    {
        private readonly TechnicalSource _technical = new(clock);
        private readonly MaintenanceSource _maintenance = new(clock);
        private readonly FinanceSource _finance = new(clock);
        private readonly RecordsSource _records = new(clock);
        private readonly ContractsSource _contracts = new(clock);

        public object? GetService(Type serviceType) =>
            serviceType == typeof(ISourceSystem<TechnicalPayload>) ? _technical :
            serviceType == typeof(ISourceSystem<MaintenancePayload>) ? _maintenance :
            serviceType == typeof(ISourceSystem<FinancePayload>) ? _finance :
            serviceType == typeof(ISourceSystem<RecordsPayload>) ? _records :
            serviceType == typeof(ISourceSystem<ContractsPayload>) ? _contracts : null;
    }
}

public sealed class VerifiedSyntheticJourney
{
    public const string JourneyId = "presenter-five-specialist-synthetic";
    public const string FixtureVersion = "1.1.14";
    public const string AllowedCaseId = "case-001";
    internal const string DocumentName = "llp-history-gap.txt";
    internal const string NativeAssessmentDocumentName = "native-llp-history-gap.txt";
    private const string DocumentResource = "AirlineDemo.Api.Fixtures.synthetic-journey.llp-history-gap.txt";
    private const string NativeAssessmentDocumentResource =
        "AirlineDemo.Api.Fixtures.synthetic-journey.native-llp-history-gap.txt";
    private const string ResponseResource = "AirlineDemo.Api.Fixtures.synthetic-journey.llp-history-response.txt";
    private const string DocumentDigest = "6c45f3d11797edbd2ef735aeb7d8c9077ac05cebb793c670368e987cc67a3518";
    private const string NativeAssessmentDocumentDigest =
        "a9e8ee739b54c6a01fa4ccfa88c3ee892272e1a410b8ab5899b06cf76bf55606";
    private const string ResponseDigest =
        "9fcaa9df5a1930c607aa77b3dafcdd64156787cf07e71ec1deb7ffc06057b672";

    private static readonly IReadOnlyDictionary<string, string> SourceDigests =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["technical"] = "06dfb9392c6ed2a35587aafba6f2979e78ace429d8054a5772376c4a5599648c",
            ["maintenance"] = "6335a848e25b92e17e0baa75bae2851fd883b1d9d0b633498227cc6cc9ed2ccf",
            ["finance"] = "ff986db92cbd599f78f6571aed912fd892137058635138220e3f6fa4e4117b63",
            ["records"] = "e0f529d148699e17f5eb9d68ff51160809b33b8fd3a6a22c716c6c27b7902920",
            ["contracts"] = "736a06f060530808868a274d64e42db8ad83610f2090d47ec7e1b8d4eae15e84",
        };

    private const string AgentFixtureDigest =
        "fe8647b92c3b9b41ae3ec8c4e61579f9b1eea65fe303e9a3787858c587c41ae8";

    private static readonly IReadOnlyList<string> Roles =
        Array.AsReadOnly<string>(
        [
            "records-digitisation",
            "utilisation-reserves",
            "transition-planning",
            "credit-sanctions-monitoring",
            "contract-compliance",
        ]);

    public static VerifiedSyntheticFixturePacket LoadVerifiedPacket()
    {
        if (!TryVerify(out var identity, out var error, out var sources, out var agentBytes,
                out var sourcePins, out var documentText, out var nativeAssessmentDocumentText, out var responseText))
            throw new InvalidOperationException($"Verified synthetic fixture packet refused: {error}");
        return new VerifiedSyntheticFixturePacket(identity!, sources!, agentBytes!, sourcePins!,
            documentText!, nativeAssessmentDocumentText!, responseText!, ResponseDigest);
    }

    public static bool TryCreatePacket(
        IReadOnlyDictionary<string, byte[]> sourceBytes,
        byte[] agentFixtureBytes,
        out VerifiedSyntheticFixturePacket? packet,
        out string? error,
        byte[]? nativeAssessmentDocumentBytes = null,
        byte[]? responseBytes = null)
    {
        packet = null;
        error = null;
        if (sourceBytes.Count != SourceDigests.Count)
        {
            error = "fixture_unverified";
            return false;
        }
        var sources = new Dictionary<string, VerifiedSyntheticSourcePacket>(StringComparer.Ordinal);
        foreach (var sourceId in SourceDigests.Keys.OrderBy(value => value, StringComparer.Ordinal))
        {
            if (!sourceBytes.TryGetValue(sourceId, out var bytes))
            {
                error = "fixture_resource_missing";
                return false;
            }
            if (!VerifySourceBytes(sourceId, bytes))
            {
                error = "fixture_digest_mismatch";
                return false;
            }
            sources.Add(sourceId, new VerifiedSyntheticSourcePacket(
                sourceId, SourceDigests[sourceId], bytes.ToArray()));
        }

        if (!VerifyBytes(agentFixtureBytes, AgentFixtureDigest)
            || !VerifyAgentFixture(agentFixtureBytes))
        {
            error = "fixture_unverified";
            return false;
        }

        if (!TryLoadText(DocumentResource, DocumentDigest, null, out var documentText)
            || !TryLoadText(NativeAssessmentDocumentResource, NativeAssessmentDocumentDigest,
                nativeAssessmentDocumentBytes, out var nativeAssessmentDocumentText)
            || !TryLoadText(ResponseResource, ResponseDigest, responseBytes, out var responseText))
        {
            error = "fixture_unverified";
            return false;
        }
        var sourcePins = CreateSourcePins();
        var packDigest = PackDigest(agentFixtureBytes);
        packet = new VerifiedSyntheticFixturePacket(
            new VerifiedSyntheticJourneyIdentity(JourneyId, FixtureVersion, packDigest, Roles),
            sources,
            agentFixtureBytes,
            sourcePins,
            documentText!,
            nativeAssessmentDocumentText!,
            responseText!,
            ResponseDigest);
        return true;
    }

    public static bool TryVerify(out VerifiedSyntheticJourneyIdentity? identity, out string? error)
        => TryVerify(out identity, out error, out _, out _, out _, out _, out _, out _);

    internal static bool IsVerifiedPacket(VerifiedSyntheticFixturePacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        if (!TryVerify(out var identity, out _, out var sources, out var agentBytes,
                out var sourcePins, out var documentText, out var nativeDocumentText, out var responseText))
            return false;
        return packet.Identity.JourneyId == identity!.JourneyId
            && packet.Identity.FixtureVersion == identity.FixtureVersion
            && packet.Identity.PackDigest == identity.PackDigest
            && packet.Identity.Roles.SequenceEqual(identity.Roles, StringComparer.Ordinal)
            && packet.ReadAgentFixtureBytes().SequenceEqual(agentBytes!)
            && packet.DocumentText == documentText
            && packet.NativeAssessmentDocumentText == nativeDocumentText
            && packet.ResponseText == responseText
            && packet.ResponseDigest == ResponseDigest
            && packet.Sources.Count == sources!.Count
            && packet.Sources.All(item => sources.TryGetValue(item.Key, out var expected)
                && item.Value.Digest == expected.Digest
                && item.Value.ReadBytes().SequenceEqual(expected.ReadBytes()))
            && packet.SourcePins.SequenceEqual(sourcePins!);
    }

    private static bool TryVerify(
        out VerifiedSyntheticJourneyIdentity? identity,
        out string? error,
        out IReadOnlyDictionary<string, VerifiedSyntheticSourcePacket>? sources,
        out byte[]? agentBytes,
        out IReadOnlyList<SourceBasisPin>? sourcePins,
        out string? documentText,
        out string? nativeAssessmentDocumentText,
        out string? responseText)
    {
        identity = null;
        error = null;
        sources = null;
        agentBytes = null;
        sourcePins = null;
        documentText = null;
        nativeAssessmentDocumentText = null;
        responseText = null;
        var verificationStage = "source_fixture";
        try
        {
            var assembly = typeof(VerifiedSyntheticJourney).Assembly;
            var verifiedSources = new Dictionary<string, VerifiedSyntheticSourcePacket>(StringComparer.Ordinal);
            foreach (var (sourceId, expectedDigest) in SourceDigests)
            {
                var resourceName = $"AirlineDemo.Api.Fixtures.sources.{sourceId}.json";
                using var stream = assembly.GetManifestResourceStream(resourceName);
                if (stream is null)
                {
                    error = "fixture_resource_missing";
                    return false;
                }

                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                var bytes = buffer.ToArray();
                if (!VerifyBytes(bytes, expectedDigest))
                {
                    error = "fixture_digest_mismatch";
                    return false;
                }
                if (!VerifySourceBytes(sourceId, bytes))
                {
                    error = "source_fixture_unverified";
                    return false;
                }
                verifiedSources.Add(sourceId, new VerifiedSyntheticSourcePacket(sourceId, expectedDigest, bytes));
            }

            verificationStage = "agent_fixture";
            using var agentStream = assembly.GetManifestResourceStream(
                "AirlineDemo.Api.Agents.Fixtures.agent-integrations-v1.json");
            if (agentStream is null)
            {
                error = "fixture_resource_missing";
                return false;
            }
            using var agentBuffer = new MemoryStream();
            agentStream.CopyTo(agentBuffer);
            var agentFixtureBytes = agentBuffer.ToArray();
            if (!VerifyBytes(agentFixtureBytes, AgentFixtureDigest))
            {
                error = "fixture_digest_mismatch";
                return false;
            }
            if (!VerifyAgentFixture(agentFixtureBytes))
            {
                error = "agent_fixture_unverified";
                return false;
            }

            verificationStage = "text_fixtures";
            if (!TryLoadText(DocumentResource, DocumentDigest, null, out documentText)
                || !TryLoadText(NativeAssessmentDocumentResource, NativeAssessmentDocumentDigest,
                    null, out nativeAssessmentDocumentText)
                || !TryLoadText(ResponseResource, ResponseDigest, null, out responseText))
            {
                error = "text_fixtures_unverified";
                return false;
            }

            verificationStage = "source_pins";
            var verifiedPins = CreateSourcePins();
            var packDigest = PackDigest(agentFixtureBytes);

            identity = new VerifiedSyntheticJourneyIdentity(JourneyId, FixtureVersion, packDigest, Roles);
            sources = verifiedSources;
            agentBytes = agentFixtureBytes;
            sourcePins = verifiedPins;
            return true;
        }
        catch (JsonException)
        {
            error = $"{verificationStage}_unverified";
            return false;
        }
        catch (InvalidOperationException)
        {
            error = $"{verificationStage}_unverified";
            return false;
        }
    }

    private static bool TryLoadText(string resourceName, string expectedDigest, byte[]? suppliedBytes, out string? text)
    {
        text = null;
        var bytes = suppliedBytes;
        if (bytes is null)
        {
            using var stream = typeof(VerifiedSyntheticJourney).Assembly.GetManifestResourceStream(resourceName);
            if (stream is null) return false;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            bytes = buffer.ToArray();
        }

        if (!VerifyBytes(bytes, expectedDigest)) return false;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    internal static bool VerifyDocumentBytes(byte[] bytes) => VerifyBytes(bytes, DocumentDigest);
    internal static bool VerifyNativeAssessmentDocumentBytes(byte[] bytes) =>
        VerifyBytes(bytes, NativeAssessmentDocumentDigest);
    internal static bool VerifyResponseBytes(byte[] bytes) => VerifyBytes(bytes, ResponseDigest);

    private static IReadOnlyList<SourceBasisPin> CreateSourcePins()
    {
        var technical = new TechnicalSource();
        var maintenance = new MaintenanceSource();
        var finance = new FinanceSource();
        var records = new RecordsSource();
        var contracts = new ContractsSource();
        var pins = EvidenceIntake.CreateSourcePins("technical", AllowedCaseId,
                technical.CommittedRecords.Where(record => record.CaseId == AllowedCaseId).ToArray())
            .Concat(EvidenceIntake.CreateSourcePins("maintenance", AllowedCaseId,
                maintenance.CommittedRecords.Where(record => record.CaseId == AllowedCaseId).ToArray()))
            .Concat(EvidenceIntake.CreateSourcePins("finance", AllowedCaseId,
                finance.CommittedRecords.Where(record => record.CaseId == AllowedCaseId).ToArray()))
            .Concat(EvidenceIntake.CreateSourcePins("records", AllowedCaseId,
                records.CommittedRecords.Where(record => record.CaseId == AllowedCaseId).ToArray()))
            .Concat(EvidenceIntake.CreateSourcePins("contracts", AllowedCaseId,
                contracts.CommittedRecords.Where(record => record.CaseId == AllowedCaseId).ToArray()))
            .ToArray();
        return EvidenceIntake.CreateSourceBasis(pins).Pins;
    }

    internal static void AttachProvenance(
        JsonObject input,
        IReadOnlyDictionary<string, GovernedSourceReadResult> reads,
        VerifiedSyntheticFixturePacket packet)
    {
        var workload = (string?)input["role"]
            ?? throw new ManagedWorkflowException("source_evidence_invalid");
        var sourceIds = ManagedWorkflowEvidenceProjector.SourcesFor(workload)
            .Concat(ManagedWorkflowEvidenceProjector.OptionalSourcesFor(workload).Where(reads.ContainsKey))
            .ToArray();
        foreach (var sourceId in sourceIds)
        {
            if (!packet.Sources.ContainsKey(sourceId)
                || !reads.TryGetValue(sourceId, out var read)
                || read.SourceId != sourceId || read.ErrorCode is not null)
                throw new ManagedWorkflowException("source_evidence_invalid");
        }

        var evidence = input["evidence"] as JsonArray
            ?? throw new ManagedWorkflowException("source_evidence_invalid");
        var documentCount = 0;
        foreach (var item in evidence)
        {
            if (item is not JsonObject record || record["sourceId"] is not JsonValue idValue
                || !idValue.TryGetValue<string>(out var sourceId)
                || sourceId != ManagedWorkflowEvidenceProjector.DocumentSourceId
                    && !sourceIds.Contains(sourceId, StringComparer.Ordinal))
                throw new ManagedWorkflowException("source_evidence_invalid");
            if (sourceId == ManagedWorkflowEvidenceProjector.DocumentSourceId)
            {
                documentCount++;
                if (workload != "records-digitisation"
                    || (string?)record["recordId"] != DocumentName
                    || record["excerpt"] is not JsonValue excerptValue
                    || !excerptValue.TryGetValue<string>(out var excerptText))
                    throw new ManagedWorkflowException("source_evidence_invalid");
                var excerpt = JsonNode.Parse(excerptText) as JsonObject;
                if ((string?)excerpt?["kind"] != "document_text"
                    || (string?)excerpt?["text"] != ManagedWorkflowEvidenceProjector.NormalizeDocumentText(packet.DocumentText))
                    throw new ManagedWorkflowException("source_evidence_invalid");
            }
        }
        if (documentCount != (workload == "records-digitisation" ? 1 : 0))
            throw new ManagedWorkflowException("source_evidence_invalid");

        input["syntheticFixture"] = new JsonObject
        {
            ["journeyId"] = packet.Identity.JourneyId,
            ["fixtureVersion"] = packet.Identity.FixtureVersion,
            ["packDigest"] = packet.Identity.PackDigest,
            ["sourceDigests"] = new JsonObject(sourceIds.ToDictionary(
                sourceId => sourceId,
                sourceId => (JsonNode?)JsonValue.Create(packet.Sources[sourceId].Digest),
                StringComparer.Ordinal)),
            ["documentDigest"] = workload == "records-digitisation" ? DocumentDigest : null,
        };
    }

    internal static bool VerifySourceBytes(string sourceId, byte[] bytes)
    {
        if (!SourceDigests.TryGetValue(sourceId, out var expectedDigest)
            || !VerifyBytes(bytes, expectedDigest))
            return false;

        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (!root.TryGetProperty("sourceId", out var source)
                || source.GetString() != sourceId
                || !root.TryGetProperty("records", out var records)
                || records.ValueKind != JsonValueKind.Array)
                return false;

            var foundCase = false;
            foreach (var record in records.EnumerateArray())
            {
                if (!record.TryGetProperty("synthetic", out var synthetic)
                    || synthetic.ValueKind != JsonValueKind.True
                    || !record.TryGetProperty("caseId", out var caseElement)
                    || caseElement.ValueKind != JsonValueKind.String)
                    return false;
                if (caseElement.GetString() == AllowedCaseId)
                    foundCase = true;
            }
            return foundCase;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool VerifyAgentFixture(byte[] bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1
            || root.GetProperty("synthetic").GetBoolean() != true
            || !root.TryGetProperty("cases", out var cases)
            || cases.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var profile in cases.EnumerateArray())
        {
            if (profile.GetProperty("caseId").GetString() == AllowedCaseId)
                return profile.GetProperty("sourceCaseId").GetString() == AllowedCaseId;
        }
        return false;
    }

    private static string PackDigest(byte[] agentFixtureBytes)
    {
        var lines = new List<string>
        {
            $"journey {JourneyId}",
            $"fixtureVersion {FixtureVersion}",
            $"agentFixture {Convert.ToHexString(SHA256.HashData(agentFixtureBytes)).ToLowerInvariant()}",
            $"document {DocumentName} {DocumentDigest}",
            $"nativeAssessmentDocument {NativeAssessmentDocumentName} {NativeAssessmentDocumentDigest}",
            $"responseDocument llp-history-response.txt {ResponseDigest}",
        };
        foreach (var source in SourceDigests.OrderBy(item => item.Key, StringComparer.Ordinal))
            lines.Add($"source {source.Key} {source.Value}");
        foreach (var role in ManagedAgentDefinitionCatalog.Roles)
        {
            var roleBytes = Encoding.UTF8.GetBytes(
                $"{role.Workload}\n{role.InputContract.ToJsonString()}\n{role.OutputContract.ToJsonString()}");
            lines.Add($"role {role.Workload} {Convert.ToHexString(SHA256.HashData(roleBytes)).ToLowerInvariant()}");
        }
        var packBytes = Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n");
        return Convert.ToHexString(SHA256.HashData(packBytes)).ToLowerInvariant();
    }

    private static bool VerifyBytes(byte[] bytes, string expectedDigest)
    {
        var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return string.Equals(actual, expectedDigest, StringComparison.Ordinal);
    }
}
