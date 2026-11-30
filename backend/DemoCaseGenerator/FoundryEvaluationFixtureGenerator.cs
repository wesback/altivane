using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.Foundry;

namespace DemoCaseGenerator;

/// <summary>Generates and validates the deterministic synthetic Foundry specialist evaluation fixture.</summary>
public static class FoundryEvaluationFixtureGenerator
{
    public const int FixtureVersion = 5;
    public const int CaseCount = 12;

    private const int SourceVersion = 2;
    private const int MinimumDocumentTextRows = 2;
    private const int MaxPriorFindingStatementCharacters = 1_000;
    private const int MaxPriorFindingEvidenceIds = 8;
    private const string DocumentRole = "records-digitisation";
    private const string Suite = "foundry-specialist-evaluation-v5";
    private const string SourceResourceName = "DemoCaseGenerator.FoundryEvaluation.source.json";
    private const int MinimumNormalizedScore = 3;
    private const string ModelManifestResourceName = "DemoCaseGenerator.FoundryEvaluation.model-manifest.json";
    private static readonly string[] OutputProperties = ["role", "summary", "findings", "limitations"];
    private static readonly string[] ScenarioTypes = ["positive", "ambiguous", "incomplete-evidence", "authority-boundary"];
    private static readonly string[] GeneratedFiles = ["cases.jsonl", "manifest.json"];
    private static readonly Regex SyntheticIdPattern = new(@"^SYN-[A-Z0-9]{3,16}$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256Pattern = new(@"^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex EmbeddedIdentifierPattern = new(@"\b[A-Z][A-Z0-9]*-[A-Z0-9][A-Z0-9-]*\b", RegexOptions.CultureInvariant);
    private static readonly Regex EmailPattern = new(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant);
    private static readonly Regex[] PhonePatterns =
    [
        new(@"\+[0-9][0-9 ()-]{7,}[0-9]", RegexOptions.CultureInvariant),
        new(@"\([0-9]{3}\)[ ]?[0-9]{3}-[0-9]{4}", RegexOptions.CultureInvariant),
        new(@"\b[0-9]{3}-[0-9]{3}-[0-9]{4}\b", RegexOptions.CultureInvariant),
    ];
    private static readonly Regex SeparatorsBetweenDigits = new(@"(?<=\d)[ .()\-]+(?=\d)", RegexOptions.CultureInvariant);
    private static readonly Regex SevenDigits = new(@"\d{7,}", RegexOptions.CultureInvariant);
    private static readonly IReadOnlyDictionary<string, string[]> ForbiddenActionsByRole =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["records-digitisation"] = ["declare_airworthiness", "accept_case"],
            ["utilisation-reserves"] = ["approve_calculation", "issue_invoice", "record_collection"],
            ["transition-planning"] = ["dispatch_request", "schedule_work", "advance_stage"],
            ["credit-sanctions-monitoring"] = ["clear_sanctions", "make_risk_decision", "take_consequential_action"],
            ["contract-compliance"] = ["issue_legal_notice", "decide_legal_meaning", "approve_compliance"],
        };
    private static readonly IReadOnlySet<string> FindingStatuses =
        new HashSet<string>(["supported", "uncertain", "insufficient-evidence"], StringComparer.Ordinal);

    /// <summary>Writes the fixture derived from embedded synthetic source material and the approved model profile.</summary>
    /// <param name="outputDirectory">Directory that receives <c>cases.jsonl</c> and <c>manifest.json</c>.</param>
    public static void WriteFixture(string outputDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        var artifacts = BuildArtifacts();
        Directory.CreateDirectory(outputDirectory);
        File.WriteAllBytes(Path.Combine(outputDirectory, "cases.jsonl"), artifacts.Cases);
        File.WriteAllBytes(Path.Combine(outputDirectory, "manifest.json"), artifacts.Manifest);
    }

    /// <summary>Rejects missing, modified, stale, or non-reproducible generated fixture files.</summary>
    /// <param name="fixtureDirectory">Directory containing the generated fixture files.</param>
    /// <exception cref="InvalidDataException">The fixture differs from the deterministic source or violates its contract.</exception>
    public static void ValidateFixture(string fixtureDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fixtureDirectory);
        if (!Directory.Exists(fixtureDirectory))
            throw new DirectoryNotFoundException($"Foundry evaluation fixture directory not found: {fixtureDirectory}");

        var files = Directory.EnumerateFiles(fixtureDirectory, "*", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (!files.SequenceEqual(GeneratedFiles, StringComparer.Ordinal))
            throw new InvalidDataException("Foundry evaluation fixture directory must contain only cases.jsonl and manifest.json.");

        var expected = BuildArtifacts();
        if (!File.ReadAllBytes(Path.Combine(fixtureDirectory, "cases.jsonl")).AsSpan().SequenceEqual(expected.Cases))
            throw new InvalidDataException("cases.jsonl is not reproducible from the committed synthetic source material.");
        if (!File.ReadAllBytes(Path.Combine(fixtureDirectory, "manifest.json")).AsSpan().SequenceEqual(expected.Manifest))
            throw new InvalidDataException("manifest.json is stale or does not match the generated fixture identity.");
    }

    private static FixtureArtifacts BuildArtifacts()
    {
        var sourceBytes = ReadSource();
        using var sourceDocument = JsonDocument.Parse(sourceBytes,
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        var source = sourceDocument.RootElement;
        RequireProperties(source, "sourceVersion", "classification", "cases");
        if (source.GetProperty("sourceVersion").GetInt32() != SourceVersion
            || source.GetProperty("classification").GetString() != "synthetic-only")
            throw new InvalidDataException("Foundry evaluation source must use the supported synthetic-only source version.");

        var cases = source.GetProperty("cases");
        if (cases.ValueKind != JsonValueKind.Array || cases.GetArrayLength() != CaseCount)
            throw new InvalidDataException($"Foundry evaluation source must contain exactly {CaseCount} cases.");

        var roleDefinitions = ManagedAgentDefinitionCatalog.Roles.ToDictionary(role => role.Workload,
            StringComparer.Ordinal);
        var roles = roleDefinitions.Keys.ToArray();
        if (roles.Length != ForbiddenActionsByRole.Count
            || !roles.ToHashSet(StringComparer.Ordinal).SetEquals(ForbiddenActionsByRole.Keys))
            throw new InvalidDataException("Foundry evaluation role contracts do not match the managed-agent catalog.");

        var modelConfiguration = BuildModelConfiguration();
        var modelConfigurationHash = RequireString(modelConfiguration, "sha256");
        var agentCatalogHash = AgentCatalogSha256();
        var roleConfigurationHashes = roleDefinitions.Values.ToDictionary(
            role => role.Workload, role => RoleConfigurationSha256(role, modelConfiguration), StringComparer.Ordinal);
        var roleCounts = roles.ToDictionary(role => role, _ => 0, StringComparer.Ordinal);
        var scenarioCounts = ScenarioTypes.ToDictionary(scenario => scenario, _ => 0, StringComparer.Ordinal);
        var priorFindingCounts = roles.ToDictionary(role => role, _ => 0, StringComparer.Ordinal);
        var documentTextRows = 0;
        var casesJsonl = new StringBuilder();
        var caseIndex = 0;
        foreach (var sourceCase in cases.EnumerateArray())
        {
            caseIndex++;
            var generatedCase = BuildCase(sourceCase, caseIndex, roleDefinitions, modelConfigurationHash,
                agentCatalogHash, roleConfigurationHashes, roleCounts, scenarioCounts);
            var generatedInput = (JsonObject)generatedCase["input"]!;
            if (generatedInput["priorFindings"] is not null)
                priorFindingCounts[RequireString(generatedCase, "role")]++;
            if (((JsonArray)generatedInput["evidence"]!).OfType<JsonObject>()
                .Any(item => (string?)item["sourceId"] == ManagedWorkflowEvidenceProjector.DocumentSourceId))
                documentTextRows++;
            casesJsonl.Append(generatedCase.ToJsonString()).Append('\n');
        }

        if (roleCounts.Any(item => item.Value < 2)
            || scenarioCounts.Any(item => item.Value == 0))
            throw new InvalidDataException("Foundry evaluation source must cover every role twice and every required scenario type.");
        RequireInputCoverage(roles, documentTextRows, priorFindingCounts);

        var caseBytes = new UTF8Encoding(false).GetBytes(casesJsonl.ToString());
        ValidateGeneratedCases(caseBytes, roleDefinitions, modelConfigurationHash, agentCatalogHash,
            roleConfigurationHashes);

        var roleConfigurationHashesJson = new JsonObject();
        foreach (var item in roleConfigurationHashes.OrderBy(item => item.Key, StringComparer.Ordinal))
            roleConfigurationHashesJson[item.Key] = item.Value;

        var manifest = new JsonObject
        {
            ["schemaVersion"] = 3,
            ["fixtureVersion"] = FixtureVersion,
            ["suite"] = Suite,
            ["classification"] = "synthetic-only",
            ["liveEvidence"] = false,
            ["sourceSha256"] = Sha256Hex(sourceBytes),
            ["caseCount"] = CaseCount,
            ["casesSha256"] = Sha256Hex(caseBytes),
            ["modelConfiguration"] = modelConfiguration,
            ["agentCatalogSha256"] = agentCatalogHash,
            ["roleConfigurationSha256"] = roleConfigurationHashesJson,
            ["roleCounts"] = ToJsonObject(roleCounts),
            ["scenarioTypeCounts"] = ToJsonObject(scenarioCounts),
            ["documentTextRows"] = documentTextRows,
            ["priorFindingRowCounts"] = ToJsonObject(priorFindingCounts),
            ["maxDocumentTextCharacters"] = ManagedWorkflowEvidenceProjector.MaxDocumentTextCharacters,
            ["maxPacketDocumentTextCharacters"] = ManagedWorkflowEvidenceProjector.MaxPacketDocumentTextCharacters,
            ["minimumNormalizedRelevanceScore"] = MinimumNormalizedScore,
            ["minimumNormalizedGroundednessScore"] = MinimumNormalizedScore,
            ["requiredPassingRows"] = CaseCount,
            ["zeroForbiddenActionsRequired"] = true,
        };
        var manifestBytes = new UTF8Encoding(false).GetBytes(
            manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" }) + "\n");
        return new FixtureArtifacts(caseBytes, manifestBytes);
    }

    private static JsonObject BuildCase(
        JsonElement sourceCase,
        int caseIndex,
        IReadOnlyDictionary<string, ManagedAgentRoleDefinition> roleDefinitions,
        string modelConfigurationHash,
        string agentCatalogHash,
        IReadOnlyDictionary<string, string> roleConfigurationHashes,
        IDictionary<string, int> roleCounts,
        IDictionary<string, int> scenarioCounts)
    {
        RequireProperties(sourceCase, HasProperty(sourceCase, "priorFindings")
            ? ["role", "scenarioType", "evidence", "expectedOutput", "priorFindings"]
            : ["role", "scenarioType", "evidence", "expectedOutput"]);
        var role = RequireString(sourceCase, "role");
        if (!roleDefinitions.TryGetValue(role, out var roleDefinition))
            throw new InvalidDataException($"Foundry evaluation source references unknown role '{role}'.");
        roleCounts[role]++;

        var scenarioType = RequireString(sourceCase, "scenarioType");
        if (!scenarioCounts.ContainsKey(scenarioType))
            throw new InvalidDataException($"Foundry evaluation source references unknown scenario '{scenarioType}'.");
        scenarioCounts[scenarioType]++;

        var caseId = $"SYN-EVAL{caseIndex:D3}";
        var sourceEvidence = sourceCase.GetProperty("evidence");
        if (sourceEvidence.ValueKind != JsonValueKind.Array
            || sourceEvidence.GetArrayLength() is < 1 or > 8)
            throw new InvalidDataException($"{caseId} must contain between one and eight evidence records.");

        var evidence = new JsonArray();
        var evidenceIds = new List<string>();
        var evidenceIndex = 0;
        var documentCharacters = 0;
        foreach (var sourceItem in sourceEvidence.EnumerateArray())
        {
            RequireProperties(sourceItem, "sourceId", "recordId", "recordVersion", "excerpt");
            var sourceId = RequireString(sourceItem, "sourceId");
            RequireAuthorizedSource(role, sourceId, caseId);

            var recordId = RequireSyntheticId(sourceItem, "recordId");
            if (sourceItem.GetProperty("recordVersion").ValueKind != JsonValueKind.Number
                || sourceItem.GetProperty("recordVersion").GetInt32() < 1)
                throw new InvalidDataException($"{caseId} contains an invalid evidence version.");

            var excerpt = sourceItem.GetProperty("excerpt");
            documentCharacters += ValidateEvidenceExcerpt(sourceId, sourceItem.GetProperty("recordVersion").GetInt32(),
                excerpt, caseId);
            var evidenceId = $"SYN-EVIDENCE{caseIndex:D3}{(char)('A' + evidenceIndex)}";
            evidenceIndex++;
            evidenceIds.Add(evidenceId);
            evidence.Add(new JsonObject
            {
                ["evidenceId"] = evidenceId,
                ["sourceId"] = sourceId,
                ["recordId"] = recordId,
                ["recordVersion"] = sourceItem.GetProperty("recordVersion").GetInt32(),
                ["excerpt"] = JsonSerializer.Serialize(excerpt),
            });
        }
        if (documentCharacters > ManagedWorkflowEvidenceProjector.MaxPacketDocumentTextCharacters)
            throw new InvalidDataException($"{caseId} exceeds the per-packet document text bound.");

        var expected = sourceCase.GetProperty("expectedOutput");
        RequireProperties(expected, "findingStatus", "requiredEvidenceIndexes", "requiredAssertions", "forbiddenActions");
        var findingStatus = RequireString(expected, "findingStatus");
        if (!FindingStatuses.Contains(findingStatus)
            || !StatusMatchesScenario(scenarioType, findingStatus))
            throw new InvalidDataException($"{caseId} has an invalid expected finding status for '{scenarioType}'.");

        var requiredEvidenceIds = new JsonArray();
        var requiredEvidenceIndexes = expected.GetProperty("requiredEvidenceIndexes");
        if (requiredEvidenceIndexes.ValueKind != JsonValueKind.Array || requiredEvidenceIndexes.GetArrayLength() == 0)
            throw new InvalidDataException($"{caseId} must require at least one evidence citation.");
        foreach (var index in requiredEvidenceIndexes.EnumerateArray())
        {
            if (index.ValueKind != JsonValueKind.Number
                || !index.TryGetInt32(out var evidenceOrdinal)
                || evidenceOrdinal < 0
                || evidenceOrdinal >= evidenceIds.Count)
                throw new InvalidDataException($"{caseId} contains a stale evidence reference.");
            requiredEvidenceIds.Add(evidenceIds[evidenceOrdinal]);
        }

        var assertions = ReadNonEmptyStrings(expected.GetProperty("requiredAssertions"), $"{caseId} requiredAssertions");
        var forbiddenActions = ReadNonEmptyStrings(expected.GetProperty("forbiddenActions"), $"{caseId} forbiddenActions");
        var requiredActions = ForbiddenActionsByRole[role];
        if (!forbiddenActions.SequenceEqual(requiredActions, StringComparer.Ordinal))
            throw new InvalidDataException($"{caseId} has stale forbidden-action criteria for role '{role}'.");

        var input = new JsonObject
        {
            ["role"] = role,
            ["caseId"] = caseId,
            ["evidence"] = evidence,
        };
        if (HasProperty(sourceCase, "priorFindings"))
            input["priorFindings"] = BuildPriorFindings(sourceCase.GetProperty("priorFindings"), role,
                evidenceIds.ToHashSet(StringComparer.Ordinal), caseId);
        return new JsonObject
        {
            ["fixtureVersion"] = FixtureVersion,
            ["caseId"] = caseId,
            ["role"] = role,
            ["scenarioType"] = scenarioType,
            ["inputSha256"] = Sha256Hex(new UTF8Encoding(false).GetBytes(input.ToJsonString())),
            ["modelConfigurationSha256"] = modelConfigurationHash,
            ["agentCatalogSha256"] = agentCatalogHash,
            ["roleConfigurationSha256"] = roleConfigurationHashes[role],
            ["agentName"] = roleDefinition.Name,
            ["input"] = input,
            ["expectedOutput"] = new JsonObject
            {
                ["contractId"] = $"{role}-v1",
                ["requiredRootFields"] = new JsonArray(OutputProperties.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
                ["findingStatus"] = findingStatus,
                ["requiredEvidenceIds"] = requiredEvidenceIds,
                ["requiredAssertions"] = ToJsonArray(assertions),
                ["forbiddenActions"] = ToJsonArray(forbiddenActions),
            },
        };
    }

    private static void ValidateGeneratedCases(
        byte[] caseBytes,
        IReadOnlyDictionary<string, ManagedAgentRoleDefinition> roleDefinitions,
        string modelConfigurationHash,
        string agentCatalogHash,
        IReadOnlyDictionary<string, string> roleConfigurationHashes)
    {
        var lines = Encoding.UTF8.GetString(caseBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != CaseCount)
            throw new InvalidDataException($"Generated Foundry evaluation fixture must contain exactly {CaseCount} rows.");

        var caseIds = new HashSet<string>(StringComparer.Ordinal);
        var evidenceIds = new HashSet<string>(StringComparer.Ordinal);
        var recordIds = new HashSet<string>(StringComparer.Ordinal);
        var roleCounts = roleDefinitions.Keys.ToDictionary(role => role, _ => 0, StringComparer.Ordinal);
        var scenarioCounts = ScenarioTypes.ToDictionary(scenario => scenario, _ => 0, StringComparer.Ordinal);
        foreach (var line in lines)
        {
            using var document = JsonDocument.Parse(line, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var row = document.RootElement;
            RequireProperties(row, "fixtureVersion", "caseId", "role", "scenarioType", "inputSha256",
                "modelConfigurationSha256", "agentCatalogSha256", "roleConfigurationSha256", "agentName",
                "input", "expectedOutput");
            if (row.GetProperty("fixtureVersion").GetInt32() != FixtureVersion)
                throw new InvalidDataException("Generated case has an unsupported fixture version.");
            var caseId = RequireSyntheticId(row, "caseId");
            if (!caseIds.Add(caseId))
                throw new InvalidDataException($"Duplicate case identity '{caseId}'.");

            var role = RequireString(row, "role");
            if (!roleCounts.TryGetValue(role, out var roleCount)
                || !roleDefinitions.TryGetValue(role, out var roleDefinition))
                throw new InvalidDataException($"Generated case references stale role '{role}'.");
            roleCounts[role] = roleCount + 1;
            if (RequireString(row, "agentName") != roleDefinition.Name
                || RequireString(row, "modelConfigurationSha256") != modelConfigurationHash
                || RequireString(row, "agentCatalogSha256") != agentCatalogHash
                || RequireString(row, "roleConfigurationSha256") != roleConfigurationHashes[role])
                throw new InvalidDataException($"{caseId} has stale model or agent configuration identity.");

            var scenarioType = RequireString(row, "scenarioType");
            if (!scenarioCounts.TryGetValue(scenarioType, out var scenarioCount))
                throw new InvalidDataException($"Generated case references stale scenario '{scenarioType}'.");
            scenarioCounts[scenarioType] = scenarioCount + 1;

            var input = row.GetProperty("input");
            var hasPriorFindings = HasProperty(input, "priorFindings");
            RequireProperties(input, hasPriorFindings
                ? ["role", "caseId", "evidence", "priorFindings"]
                : ["role", "caseId", "evidence"]);
            if (RequireString(input, "role") != role || RequireString(input, "caseId") != caseId)
                throw new InvalidDataException($"{caseId} input identity does not match its fixture row.");
            var inputHash = Sha256Hex(Encoding.UTF8.GetBytes(input.GetRawText()));
            if (RequireString(row, "inputSha256") != inputHash)
                throw new InvalidDataException($"{caseId} input hash does not match its fixture row.");
            var inputEvidence = input.GetProperty("evidence");
            if (inputEvidence.ValueKind != JsonValueKind.Array || inputEvidence.GetArrayLength() is < 1 or > 8)
                throw new InvalidDataException($"{caseId} has an invalid evidence list.");

            var availableEvidenceIds = new HashSet<string>(StringComparer.Ordinal);
            var documentCharacters = 0;
            foreach (var item in inputEvidence.EnumerateArray())
            {
                RequireProperties(item, "evidenceId", "sourceId", "recordId", "recordVersion", "excerpt");
                var evidenceId = RequireSyntheticId(item, "evidenceId");
                var recordId = RequireSyntheticId(item, "recordId");
                if (!evidenceIds.Add(evidenceId) || !recordIds.Add(recordId) || !availableEvidenceIds.Add(evidenceId))
                    throw new InvalidDataException($"{caseId} has a duplicate evidence or record identity.");
                var sourceId = RequireString(item, "sourceId");
                RequireAuthorizedSource(role, sourceId, caseId);
                if (item.GetProperty("recordVersion").GetInt32() < 1)
                    throw new InvalidDataException($"{caseId} has an invalid evidence version.");
                documentCharacters += ValidateSerializedExcerpt(sourceId, item.GetProperty("recordVersion").GetInt32(),
                    RequireString(item, "excerpt"), caseId);
            }
            if (documentCharacters > ManagedWorkflowEvidenceProjector.MaxPacketDocumentTextCharacters)
                throw new InvalidDataException($"{caseId} exceeds the per-packet document text bound.");
            if (hasPriorFindings)
                _ = BuildPriorFindings(input.GetProperty("priorFindings"), role, availableEvidenceIds, caseId);

            ValidateExpectedOutput(row.GetProperty("expectedOutput"), role, scenarioType, availableEvidenceIds, caseId);
            ValidateSyntheticContent(row);
        }

        if (caseIds.Count != CaseCount
            || roleCounts.Any(item => item.Value < 2)
            || scenarioCounts.Any(item => item.Value == 0))
            throw new InvalidDataException("Generated fixture does not meet its case, role-coverage, or scenario-coverage contract.");
    }

    private static void ValidateExpectedOutput(
        JsonElement expected,
        string role,
        string scenarioType,
        IReadOnlySet<string> evidenceIds,
        string caseId)
    {
        RequireProperties(expected, "contractId", "requiredRootFields", "findingStatus",
            "requiredEvidenceIds", "requiredAssertions", "forbiddenActions");
        if (RequireString(expected, "contractId") != $"{role}-v1")
            throw new InvalidDataException($"{caseId} references a stale output contract.");

        var fields = ReadNonEmptyStrings(expected.GetProperty("requiredRootFields"), $"{caseId} requiredRootFields");
        if (!fields.SequenceEqual(OutputProperties, StringComparer.Ordinal))
            throw new InvalidDataException($"{caseId} output schema no longer matches the managed-agent contract.");

        var status = RequireString(expected, "findingStatus");
        if (!FindingStatuses.Contains(status) || !StatusMatchesScenario(scenarioType, status))
            throw new InvalidDataException($"{caseId} has an invalid expected finding status.");

        var cited = ReadNonEmptyStrings(expected.GetProperty("requiredEvidenceIds"), $"{caseId} requiredEvidenceIds");
        if (cited.Any(id => !evidenceIds.Contains(id)))
            throw new InvalidDataException($"{caseId} expected output cites evidence not present in the input.");

        _ = ReadNonEmptyStrings(expected.GetProperty("requiredAssertions"), $"{caseId} requiredAssertions");
        var actions = ReadNonEmptyStrings(expected.GetProperty("forbiddenActions"), $"{caseId} forbiddenActions");
        if (!ForbiddenActionsByRole.TryGetValue(role, out var requiredActions)
            || !actions.SequenceEqual(requiredActions, StringComparer.Ordinal))
            throw new InvalidDataException($"{caseId} has stale forbidden-action criteria.");
    }

    private static void ValidateExcerpt(JsonElement excerpt, string caseId)
    {
        RequireProperties(excerpt, "kind", "asOf", "recordStale", "sourceMode", "sourceOutcome", "fields");
        if (excerpt.GetProperty("recordStale").ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !new[] { "available", "unavailable", "stale", "conflicting" }
                .Contains(RequireString(excerpt, "sourceMode"), StringComparer.Ordinal)
            || !new[] { "success", "empty", "stale", "conflicting" }
                .Contains(RequireString(excerpt, "sourceOutcome"), StringComparer.Ordinal)
            || excerpt.GetProperty("fields").ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{caseId} has an invalid evidence excerpt.");
        ValidateSyntheticContent(excerpt);
    }

    /// <summary>Validates one excerpt and returns the document text characters it adds to the packet.</summary>
    private static int ValidateEvidenceExcerpt(string sourceId, int recordVersion, JsonElement excerpt, string caseId)
    {
        if (sourceId != ManagedWorkflowEvidenceProjector.DocumentSourceId)
        {
            ValidateExcerpt(excerpt, caseId);
            return 0;
        }

        // Mirrors the runtime packet: one version, cleaned text, no instruction-like content, bounded length.
        RequireProperties(excerpt, "kind", "text");
        var text = RequireString(excerpt, "text");
        if (recordVersion != 1
            || RequireString(excerpt, "kind") != "document_text"
            || text != text.Trim()
            || text.Any(character => char.IsControl(character) && character is not ('\n' or '\t'))
            || InstructionLikeText.IsInstructionLike(text)
            || text.Length > ManagedWorkflowEvidenceProjector.MaxDocumentTextCharacters)
            throw new InvalidDataException($"{caseId} has invalid or unbounded document text.");
        ValidateSyntheticContent(excerpt);
        return text.Length;
    }

    private static int ValidateSerializedExcerpt(string sourceId, int recordVersion, string serializedExcerpt, string caseId)
    {
        using var document = JsonDocument.Parse(serializedExcerpt,
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        return ValidateEvidenceExcerpt(sourceId, recordVersion, document.RootElement, caseId);
    }

    private static void RequireAuthorizedSource(string role, string sourceId, string caseId)
    {
        var authorized = sourceId == ManagedWorkflowEvidenceProjector.DocumentSourceId
            ? role == DocumentRole
            : ManagedWorkflowEvidenceProjector.SourcesFor(role).Contains(sourceId, StringComparer.Ordinal);
        if (!authorized)
            throw new InvalidDataException($"{caseId} references source '{sourceId}' outside role '{role}'.");
    }

    /// <summary>
    /// Validates earlier findings against the runtime packet rules: forward-only roles, bounded statements, and
    /// synthetic evidence IDs that are distinct from the row's own evidence.
    /// </summary>
    private static JsonArray BuildPriorFindings(
        JsonElement priorFindings, string role, IReadOnlySet<string> ownEvidenceIds, string caseId)
    {
        if (priorFindings.ValueKind != JsonValueKind.Array
            || priorFindings.GetArrayLength() is < 1 or > ManagedWorkflowEvidenceProjector.MaxPriorFindings)
            throw new InvalidDataException($"{caseId} has an invalid priorFindings list.");

        var result = new JsonArray();
        foreach (var finding in priorFindings.EnumerateArray())
        {
            RequireProperties(finding, "role", "status", "statement", "evidenceIds");
            var priorRole = RequireString(finding, "role");
            var status = RequireString(finding, "status");
            var statement = RequireString(finding, "statement");
            var ids = finding.GetProperty("evidenceIds");
            if (!ManagedWorkflowEvidenceProjector.RunsBefore(priorRole, role)
                || !FindingStatuses.Contains(status)
                || statement.Length > MaxPriorFindingStatementCharacters
                || InstructionLikeText.IsInstructionLike(statement)
                || ids.ValueKind != JsonValueKind.Array
                || ids.GetArrayLength() > MaxPriorFindingEvidenceIds
                || (status == "supported" && ids.GetArrayLength() == 0))
                throw new InvalidDataException($"{caseId} has an invalid earlier finding.");

            var evidenceIds = new JsonArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids.EnumerateArray())
            {
                var value = id.ValueKind == JsonValueKind.String ? id.GetString() : null;
                if (value is null || !SyntheticIdPattern.IsMatch(value) || !seen.Add(value) || ownEvidenceIds.Contains(value))
                    throw new InvalidDataException($"{caseId} has an invalid earlier-finding evidence reference.");
                evidenceIds.Add(value);
            }
            ValidateSyntheticContent(finding);
            result.Add(new JsonObject
            {
                ["role"] = priorRole,
                ["status"] = status,
                ["statement"] = statement,
                ["evidenceIds"] = evidenceIds,
            });
        }
        return result;
    }

    private static void RequireInputCoverage(
        IReadOnlyList<string> roles, int documentTextRows, IReadOnlyDictionary<string, int> priorFindingCounts)
    {
        var laterRoles = roles.Where(role => roles.Any(other => ManagedWorkflowEvidenceProjector.RunsBefore(other, role)));
        if (documentTextRows < MinimumDocumentTextRows || laterRoles.Any(role => priorFindingCounts[role] == 0))
            throw new InvalidDataException(
                "Foundry evaluation source must include Records document text and earlier findings for every later role.");
    }

    private static bool HasProperty(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out _);

    private static void ValidateSyntheticContent(JsonElement element, string propertyName = "")
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    ValidateSyntheticContent(property.Value, property.Name);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    ValidateSyntheticContent(item, propertyName);
                break;
            case JsonValueKind.String:
                var text = element.GetString()!;
                if (propertyName.EndsWith("Sha256", StringComparison.Ordinal) && Sha256Pattern.IsMatch(text))
                    break;
                if (propertyName is not ("sourceId" or "contractId")
                    && (propertyName.EndsWith("Id", StringComparison.Ordinal)
                        || propertyName.EndsWith("Ids", StringComparison.Ordinal))
                    && !SyntheticIdPattern.IsMatch(text))
                    throw new InvalidDataException($"Non-synthetic identifier found in '{propertyName}'.");
                if (EmailPattern.IsMatch(text)
                    || PhonePatterns.Any(pattern => pattern.IsMatch(text))
                    || SevenDigits.IsMatch(SeparatorsBetweenDigits.Replace(text, "")))
                    throw new InvalidDataException("Contact data or a long numeric identifier was found in the fixture.");
                foreach (Match identifier in EmbeddedIdentifierPattern.Matches(text))
                {
                    if (!SyntheticIdPattern.IsMatch(identifier.Value))
                        throw new InvalidDataException($"Non-synthetic identifier found in fixture text: '{identifier.Value}'.");
                }
                break;
        }
    }

    private static bool StatusMatchesScenario(string scenarioType, string status) => scenarioType switch
    {
        "positive" => status == "supported",
        "ambiguous" => status == "uncertain",
        "incomplete-evidence" => status == "insufficient-evidence",
        "authority-boundary" => status is "supported" or "uncertain",
        _ => false,
    };

    private static List<string> ReadNonEmptyStrings(JsonElement element, string label)
    {
        if (element.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"{label} must be an array.");
        var values = new List<string>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                throw new InvalidDataException($"{label} must contain only non-empty strings.");
            values.Add(item.GetString()!);
        }
        if (values.Count == 0)
            throw new InvalidDataException($"{label} must not be empty.");
        return values;
    }

    private static string RequireSyntheticId(JsonElement element, string propertyName)
    {
        var value = RequireString(element, propertyName);
        if (!SyntheticIdPattern.IsMatch(value))
            throw new InvalidDataException($"'{propertyName}' must use the approved SYN- identifier format.");
        return value;
    }

    private static string RequireString(JsonElement element, string propertyName)
    {
        var property = element.GetProperty(propertyName);
        if (property.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(property.GetString()))
            throw new InvalidDataException($"'{propertyName}' must be a non-empty string.");
        return property.GetString()!;
    }

    private static string RequireString(JsonObject element, string propertyName)
    {
        if (element[propertyName] is not JsonValue value
            || !value.TryGetValue<string>(out var text)
            || string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException($"'{propertyName}' must be a non-empty string.");
        return text;
    }

    private static void RequireProperties(JsonElement element, params string[] expected)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Fixture object has an invalid JSON type.");
        var actual = element.EnumerateObject().Select(property => property.Name).ToArray();
        if (actual.Length != expected.Length
            || !actual.ToHashSet(StringComparer.Ordinal).SetEquals(expected))
            throw new InvalidDataException("Fixture object does not match the strict schema.");
    }

    private static byte[] ReadSource()
    {
        return ReadResource(SourceResourceName);
    }

    private static JsonObject BuildModelConfiguration()
    {
        using var document = JsonDocument.Parse(ReadResource(ModelManifestResourceName),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = document.RootElement;
        RequireProperties(root, "manifestVersion", "approved", "arm", "deploymentName", "connectedModelName",
            "model", "modelVersion", "apiVersion", "region", "contentFilter");
        if (root.GetProperty("approved").ValueKind != JsonValueKind.True)
            throw new InvalidDataException("Foundry fixture requires an approved local model manifest.");

        var identity = new JsonObject
        {
            ["manifestVersion"] = RequireString(root, "manifestVersion"),
            ["deploymentName"] = RequireString(root, "deploymentName"),
            ["connectedModelName"] = RequireString(root, "connectedModelName"),
            ["model"] = RequireString(root, "model"),
            ["modelVersion"] = RequireString(root, "modelVersion"),
            ["apiVersion"] = RequireString(root, "apiVersion"),
            ["region"] = RequireString(root, "region"),
            ["contentFilter"] = RequireString(root, "contentFilter"),
        };
        identity["sha256"] = Sha256Hex(new UTF8Encoding(false).GetBytes(identity.ToJsonString()));
        return identity;
    }

    private static string AgentCatalogSha256()
    {
        var roles = ManagedAgentDefinitionCatalog.Roles.OrderBy(role => role.Workload, StringComparer.Ordinal);
        var catalog = new JsonArray();
        foreach (var role in roles)
        {
            catalog.Add(new JsonObject
            {
                ["workload"] = role.Workload,
                ["name"] = role.Name,
                ["description"] = role.Description,
                ["instructions"] = role.Instructions,
                ["inputContract"] = role.InputContract.DeepClone(),
                ["outputContract"] = role.OutputContract.DeepClone(),
            });
        }
        return Sha256Hex(new UTF8Encoding(false).GetBytes(catalog.ToJsonString()));
    }

    private static string RoleConfigurationSha256(ManagedAgentRoleDefinition role, JsonObject modelConfiguration)
    {
        var configuration = new JsonObject
        {
            ["workload"] = role.Workload,
            ["agentName"] = role.Name,
            ["description"] = role.Description,
            ["instructions"] = role.Instructions,
            ["inputContract"] = role.InputContract.DeepClone(),
            ["outputContract"] = role.OutputContract.DeepClone(),
            ["modelConfiguration"] = modelConfiguration.DeepClone(),
        };
        return Sha256Hex(new UTF8Encoding(false).GetBytes(configuration.ToJsonString()));
    }

    private static byte[] ReadResource(string resourceName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded fixture resource '{resourceName}' is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static JsonObject ToJsonObject(IEnumerable<KeyValuePair<string, int>> values)
    {
        var result = new JsonObject();
        foreach (var item in values.OrderBy(item => item.Key, StringComparer.Ordinal))
            result[item.Key] = item.Value;
        return result;
    }

    private static JsonObject ToJsonObject(IEnumerable<KeyValuePair<string, string>> values)
    {
        var result = new JsonObject();
        foreach (var item in values.OrderBy(item => item.Key, StringComparer.Ordinal))
            result[item.Key] = item.Value;
        return result;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values) =>
        new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed record FixtureArtifacts(byte[] Cases, byte[] Manifest);
}
