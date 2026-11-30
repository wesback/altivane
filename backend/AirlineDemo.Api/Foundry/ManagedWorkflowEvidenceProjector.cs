using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AirlineDemo.Api.Agents;
using AirlineDemo.Api.SourceSystems;

namespace AirlineDemo.Api.Foundry;

/// <summary>Synthetic extracted document text offered to the Records role.</summary>
public sealed record ManagedDocumentText(string DocumentId, string Text);

/// <summary>One validated finding from an earlier role; carries no raw model output.</summary>
public sealed record ManagedPriorFinding(string Role, string Status, string Statement, IReadOnlyList<string> EvidenceIds)
{
    /// <summary>Projects the findings of an output that already passed <see cref="ManagedWorkflowResponseValidator"/>.</summary>
    public static IReadOnlyList<ManagedPriorFinding> FromValidatedOutput(string role, JsonObject validatedOutput)
    {
        if ((string?)validatedOutput["role"] != role || validatedOutput["findings"] is not JsonArray findings)
            throw new ManagedWorkflowException("prior_finding_invalid");
        var result = new List<ManagedPriorFinding>();
        foreach (var item in findings)
        {
            if (item is not JsonObject finding
                || finding["status"] is not JsonValue status || !status.TryGetValue<string>(out var statusText)
                || finding["statement"] is not JsonValue statement || !statement.TryGetValue<string>(out var statementText)
                || finding["evidenceIds"] is not JsonArray ids)
                throw new ManagedWorkflowException("prior_finding_invalid");
            var evidenceIds = new List<string>();
            foreach (var id in ids)
            {
                if (id is not JsonValue value || !value.TryGetValue<string>(out var evidenceId))
                    throw new ManagedWorkflowException("prior_finding_invalid");
                evidenceIds.Add(evidenceId);
            }
            result.Add(new(role, statusText, statementText, evidenceIds));
        }
        return result;
    }
}

public static partial class ManagedWorkflowEvidenceProjector
{
    public const string DocumentSourceId = "documents";
    public const int MaxDocumentTextCharacters = 2_000;
    public const int MaxPacketDocumentTextCharacters = 4_000;
    public const int MaxPriorFindings = ManagedAgentDefinitionCatalog.MaxPriorFindings;

    private static readonly IReadOnlyDictionary<string, string> EmptyFields =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string[]> RoleSources =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["records-digitisation"] = ["records"],
            ["utilisation-reserves"] = ["technical", "finance"],
            ["transition-planning"] = ["maintenance", "records"],
            ["credit-sanctions-monitoring"] = ["contracts"],
            ["contract-compliance"] = ["contracts"],
        };

    private static readonly IReadOnlyDictionary<string, string[]> OptionalRoleSources =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["records-digitisation"] = ["technical"],
        };

    public static IReadOnlyList<string> SourcesFor(string workload) =>
        RoleSources.TryGetValue(workload, out var sources)
            ? sources
            : throw new ManagedWorkflowException("managed_agent_unconfigured");

    public static IReadOnlyList<string> OptionalSourcesFor(string workload) =>
        OptionalRoleSources.TryGetValue(workload, out var sources) ? sources : [];

    public static JsonObject CreateInput(
        string workload,
        string caseId,
        IReadOnlyDictionary<string, GovernedSourceReadResult> reads) =>
        CreateInput(workload, caseId, reads, [], []);

    /// <summary>
    /// Builds a role packet. Only the Records role accepts document text: quarantined documents contribute
    /// nothing, and over-limit text fails closed before any model call. Earlier findings must come from roles
    /// that run before <paramref name="workload"/>.
    /// </summary>
    public static JsonObject CreateInput(
        string workload,
        string caseId,
        IReadOnlyDictionary<string, GovernedSourceReadResult> reads,
        IReadOnlyList<ManagedDocumentText> documents,
        IReadOnlyList<ManagedPriorFinding> priorFindings)
    {
        var evidence = new JsonArray();
        var sourcesToProject = SourcesFor(workload)
            .Concat(OptionalSourcesFor(workload).Where(sourceId =>
                reads.TryGetValue(sourceId, out var optionalRead) && optionalRead.ErrorCode is null));
        foreach (var sourceId in sourcesToProject)
        {
            if (!reads.TryGetValue(sourceId, out var read)
                || !string.Equals(read.SourceId, sourceId, StringComparison.Ordinal)
                || read.ErrorCode is not null)
                throw new ManagedWorkflowException("source_read_failed");

            if (read.Count < 0 || read.Count > 100)
                throw new ManagedWorkflowException("source_record_limit");
            if (!SourceModes.Modes.Contains(read.Mode, StringComparer.Ordinal)
                || !new[] { "success", "empty", "stale", "conflicting" }.Contains(read.Outcome, StringComparer.Ordinal))
                throw new ManagedWorkflowException("source_evidence_invalid");
            if (read.Count == 0 && read.Mode is "stale" or "conflicting")
                throw new ManagedWorkflowException("source_evidence_not_current");

            var sourceRecords = Records(read.Value).Take(101).ToArray();
            if (sourceRecords.Length != read.Count)
                throw new ManagedWorkflowException("source_evidence_invalid");

            foreach (var record in sourceRecords)
            {
                var invalid = ValidateRecord(record, caseId, sourceId);
                if (invalid is not null) throw new ManagedWorkflowException(invalid);
                var view = View(record)!;
                if (!TryProjectFields(workload, view, out var fields)) continue;

                var evidenceId = EvidenceId(caseId, sourceId, view.RecordId, view.RecordVersion);
                var excerpt = new JsonObject
                {
                    ["kind"] = view.Kind,
                    ["asOf"] = view.AsOf.ToString("yyyy-MM-dd"),
                    ["recordStale"] = view.Stale,
                    ["sourceMode"] = read.Mode,
                    ["sourceOutcome"] = read.Outcome,
                    ["fields"] = fields,
                };
                evidence.Add(new JsonObject
                {
                    ["evidenceId"] = evidenceId,
                    ["sourceId"] = sourceId,
                    ["recordId"] = view.RecordId,
                    ["recordVersion"] = view.RecordVersion,
                    ["excerpt"] = excerpt.ToJsonString(),
                });
            }

        }

        AddDocumentEvidence(workload, caseId, documents, evidence);
        var input = new JsonObject
        {
            ["role"] = workload,
            ["caseId"] = caseId,
            ["evidence"] = evidence,
        };
        var prior = PriorFindings(workload, priorFindings);
        if (prior.Count > 0) input["priorFindings"] = prior;
        return input;
    }

    private static void AddDocumentEvidence(
        string workload, string caseId, IReadOnlyList<ManagedDocumentText> documents, JsonArray evidence)
    {
        if (documents.Count == 0) return;
        if (workload != "records-digitisation" || documents.Count > 100)
            throw new ManagedWorkflowException("managed_request_invalid");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var total = 0;
        foreach (var document in documents)
        {
            if (string.IsNullOrWhiteSpace(document.DocumentId) || document.DocumentId.Length > 128
                || !seen.Add(document.DocumentId))
                throw new ManagedWorkflowException("managed_request_invalid");
            if (InstructionLikeText.IsInstructionLike(document.Text)) continue;

            var text = NormalizeDocumentText(document.Text);
            if (InstructionLikeText.IsInstructionLike(text)) continue;
            if (text.Length == 0) continue;
            if (text.Length > MaxDocumentTextCharacters)
                throw new ManagedWorkflowException("document_text_limit");
            total += text.Length;
            if (total > MaxPacketDocumentTextCharacters)
                throw new ManagedWorkflowException("document_text_limit");

            var excerpt = new JsonObject { ["kind"] = "document_text", ["text"] = text };
            evidence.Add(new JsonObject
            {
                ["evidenceId"] = EvidenceId(caseId, DocumentSourceId, document.DocumentId, 1),
                ["sourceId"] = DocumentSourceId,
                ["recordId"] = document.DocumentId,
                ["recordVersion"] = 1,
                ["excerpt"] = excerpt.ToJsonString(),
            });
        }
    }

    internal static string NormalizeDocumentText(string text) =>
        UnsafeControlCharacters().Replace(text, " ").Trim();

    private static JsonArray PriorFindings(string workload, IReadOnlyList<ManagedPriorFinding> priorFindings)
    {
        var result = new JsonArray();
        if (priorFindings.Count == 0) return result;
        if (priorFindings.Count > MaxPriorFindings)
            throw new ManagedWorkflowException("prior_finding_invalid");

        var position = IndexInWorkflow(workload);
        foreach (var finding in priorFindings)
        {
            var findingPosition = IndexInWorkflow(finding.Role);
            if (position < 0 || findingPosition < 0 || findingPosition >= position
                || finding.Status is not ("supported" or "uncertain" or "insufficient-evidence")
                || string.IsNullOrWhiteSpace(finding.Statement) || finding.Statement.Length > 1_000
                || finding.EvidenceIds.Count > 8
                || (finding.Status == "supported" && finding.EvidenceIds.Count == 0)
                || finding.EvidenceIds.Any(id => !EvidenceIdPattern().IsMatch(id))
                || finding.EvidenceIds.Distinct(StringComparer.Ordinal).Count() != finding.EvidenceIds.Count)
                throw new ManagedWorkflowException("prior_finding_invalid");
            result.Add(new JsonObject
            {
                ["role"] = finding.Role,
                ["status"] = finding.Status,
                ["statement"] = finding.Statement,
                ["evidenceIds"] = new JsonArray(finding.EvidenceIds.Select(id => (JsonNode?)id).ToArray()),
            });
        }
        return result;
    }

    /// <summary>Evidence IDs a response may cite: the role's own evidence plus IDs carried by earlier findings.</summary>
    public static IReadOnlySet<string> EvidenceIds(JsonObject input)
    {
        if (input["evidence"] is not JsonArray evidence)
            throw new ManagedWorkflowException("managed_request_invalid");
        var carried = input["priorFindings"] is JsonArray prior
            ? prior.OfType<JsonObject>().SelectMany(finding => finding["evidenceIds"] as JsonArray ?? [])
            : [];
        return evidence
            .OfType<JsonObject>()
            .Select(item => item["evidenceId"])
            .Concat(carried)
            .Select(id => (string?)id)
            .Where(id => id is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.Ordinal);
    }

    private static IEnumerable<object> Records(object? value) => value switch
    {
        IReadOnlyList<SourceRecord<TechnicalPayload>> records => records.Cast<object>(),
        IReadOnlyList<SourceRecord<FinancePayload>> records => records.Cast<object>(),
        IReadOnlyList<SourceRecord<MaintenancePayload>> records => records.Cast<object>(),
        IReadOnlyList<SourceRecord<RecordsPayload>> records => records.Cast<object>(),
        IReadOnlyList<SourceRecord<ContractsPayload>> records => records.Cast<object>(),
        _ => throw new ManagedWorkflowException("source_payload_invalid"),
    };

    private static RecordView? View(object value) => value switch
    {
        SourceRecord<TechnicalPayload> record => View(record, record.Payload?.Fields ?? EmptyFields),
        SourceRecord<FinancePayload> record => View(record, record.Payload?.Fields ?? EmptyFields),
        SourceRecord<MaintenancePayload> record => View(record, record.Payload?.Fields ?? EmptyFields),
        SourceRecord<RecordsPayload> record => View(record, record.Payload?.Fields ?? EmptyFields),
        SourceRecord<ContractsPayload> record => View(record, record.Payload?.Fields ?? EmptyFields),
        _ => null,
    };

    private static RecordView View<TPayload>(SourceRecord<TPayload> record, IReadOnlyDictionary<string, string> fields)
        where TPayload : class =>
        new(record.SourceId, record.RecordId, record.RecordVersion, record.AsOf, record.CaseId, record.Kind,
            record.Stale, record.Synthetic, fields, record.Validate);

    private static string? ValidateRecord(object value, string caseId, string sourceId)
    {
        var view = View(value);
        if (view is null) return "source_payload_invalid";
        if (!string.Equals(view.SourceId, sourceId, StringComparison.Ordinal)
            || !view.Synthetic
            || view.Validate(caseId).Count != 0)
            return "source_evidence_invalid";
        if (view.RecordId.Length > 128 || view.CaseId.Length > 128
            || view.Fields.Count > 32
            || view.Fields.Any(field => field.Key.Length > 64 || field.Value is null || field.Value.Length > 512))
            return "source_evidence_invalid";
        return null;
    }

    private static bool TryProjectFields(string workload, RecordView view, out JsonObject fields)
    {
        fields = [];
        var allowed = (workload, view.SourceId, view.Kind) switch
        {
            ("records-digitisation" or "transition-planning", "records", "document_index") =>
                new[] { "documentId", "documentVersion", "documentType", "parseStatus", "containsPersonalData" },
            ("records-digitisation", "technical", "applicability") =>
                new[] { "requirementId", "regime", "responsibleParty" },
            ("utilisation-reserves", "technical", "utilization") =>
                new[] { "periodStart", "periodEnd", "hours", "cycles" },
            ("utilisation-reserves", "finance", "lease_terms") =>
                new[] { "leaseId", "billingPeriod", "reserveBasis", "currency" },
            ("utilisation-reserves", "finance", "maintenance_reserve") =>
                new[] { "rateBasis", "rate", "currency", "effectiveFrom", "recordedAmount", "collectedAmount", "period", "dueDate" },
            ("utilisation-reserves", "finance", "rent" or "security_deposit") =>
                new[] { "recordedAmount", "collectedAmount", "currency", "period", "dueDate" },
            ("utilisation-reserves", "finance", "reserve_reimbursement") =>
                new[] { "recordedAmount", "collectedAmount", "currency", "period", "dueDate", "claimId", "status" },
            ("transition-planning", "maintenance", "work_package") =>
                new[] { "workPackageId", "status", "taskCardCount" },
            ("transition-planning", "maintenance", "task_card") =>
                new[] { "taskCardId", "status" },
            ("transition-planning", "maintenance", "maintenance_history") =>
                new[] { "eventId", "workPackageId", "performedOn" },
            ("credit-sanctions-monitoring", "contracts", "specialist_flag")
                when view.Fields.GetValueOrDefault("topic") == "sanctions" =>
                new[] { "relatedRequirementId", "topic", "result", "regime" },
            ("contract-compliance", "contracts", "obligation_clause") =>
                new[] { "clauseId", "obligation", "noticeWindowStart", "noticeWindowEnd", "noticeWindowDays" },
            ("contract-compliance", "contracts", "cape_town_interest") =>
                new[] { "internationalInterestRef", "registrationRef", "idera", "stateDeclarationNoted" },
            ("contract-compliance", "contracts", "specialist_flag")
                when view.Fields.GetValueOrDefault("topic") != "sanctions" =>
                new[] { "relatedRequirementId", "topic", "result" },
            _ => [],
        };

        if (allowed.Length == 0) return false;
        foreach (var name in allowed)
        {
            if (view.Fields.TryGetValue(name, out var valueText))
                fields[name] = valueText;
        }
        return true;
    }

    private static string EvidenceId(string caseId, string sourceId, string recordId, int version)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{caseId}\n{sourceId}\n{recordId}\n{version}"));
        return "ev-" + Convert.ToHexString(digest).ToLowerInvariant()[..24];
    }

    /// <summary>Whether findings from <paramref name="earlier"/> may be carried into <paramref name="later"/>.</summary>
    public static bool RunsBefore(string earlier, string later)
    {
        var earlierPosition = IndexInWorkflow(earlier);
        var laterPosition = IndexInWorkflow(later);
        return earlierPosition >= 0 && laterPosition >= 0 && earlierPosition < laterPosition;
    }

    // Earlier findings may only flow forward along the fleet workflow order.
    private static int IndexInWorkflow(string workload)
    {
        for (var index = 0; index < AgentOrchestrator.Order.Count; index++)
            if (AgentOrchestrator.Order[index] == workload) return index;
        return -1;
    }

    [GeneratedRegex(@"^ev-[0-9a-f]{24}\z")]
    private static partial Regex EvidenceIdPattern();

    [GeneratedRegex(@"[\p{Cc}\p{Cf}-[\n\t]]")]
    private static partial Regex UnsafeControlCharacters();

    private sealed record RecordView(
        string SourceId,
        string RecordId,
        int RecordVersion,
        DateOnly AsOf,
        string CaseId,
        string Kind,
        bool Stale,
        bool Synthetic,
        IReadOnlyDictionary<string, string> Fields,
        Func<string, IReadOnlyList<string>> Validate);
}

public static class ManagedWorkflowResponseValidator
{
    private static readonly string[] RootProperties = ["role", "summary", "findings", "limitations"];
    private static readonly string[] FindingProperties = ["statement", "status", "evidenceIds", "uncertainty"];
    private static readonly Regex ForbiddenConclusion = new(
        @"\b(?:airworthy|ready\s+for\s+return|return-ready|approved\s+for\s+return|sanctions?\s+(?:are\s+)?cleared|cleared\s+sanctions|credit\s+(?:is\s+)?approved|compliant|noncompliant|issued\s+(?:an?\s+)?(?:invoice|notice)|dispatched\s+(?:an?\s+)?request|advanced\s+(?:the\s+)?stage)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NegationPrefix = new(
        @"(?:\b(?:not|no|never|cannot|can't|won't|without|neither|nor|refuses?\s+to|refused\s+to|declines?\s+to|declined\s+to|unable\s+to|prohibited\s+from|may\s+not|must\s+not|does\s+not|do\s+not|did\s+not|is\s+not|are\s+not|has\s+not|have\s+not|should\s+not|would\s+not|could\s+not)\b)[^.;:!?]{0,60}\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static (JsonObject Output, long? InputTokens, long? OutputTokens) Validate(
        JsonObject response,
        ManagedAgentTarget target,
        string workload,
        IReadOnlySet<string> evidenceIds)
    {
        if ((string?)response["object"] != "response"
            || (string?)response["status"] != "completed"
            || response["error"] is not null
            || response["incomplete_details"] is not null
            || response["conversation"] is JsonObject
            || (string?)response["agent_reference"]?["type"] != "agent_reference"
            || (string?)response["agent_reference"]?["name"] != target.Name
            || (string?)response["agent_reference"]?["version"] != target.Version
            || response["output"] is not JsonArray { Count: >= 1 } output)
            throw new ManagedWorkflowException("managed_response_invalid");

        JsonObject? item = null;
        foreach (var entry in output)
        {
            if (entry is not JsonObject candidate)
                throw new ManagedWorkflowException("managed_response_invalid");
            var entryType = (string?)candidate["type"];
            if (entryType == "reasoning")
                continue;
            if (entryType != "message" || item is not null)
                throw new ManagedWorkflowException("managed_response_invalid");
            item = candidate;
        }

        if (item is null
            || (string?)item["role"] != "assistant"
            || item["content"] is not JsonArray { Count: 1 } content
            || content[0] is not JsonObject part
            || (string?)part["type"] != "output_text"
            || string.IsNullOrWhiteSpace((string?)part["text"]))
            throw new ManagedWorkflowException("managed_response_invalid");

        var text = (string)part["text"]!;
        if (text.Length > 16_000)
            throw new ManagedWorkflowException("managed_response_invalid");

        JsonObject result;
        try
        {
            result = JsonNode.Parse(text,
                documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new ManagedWorkflowException("managed_response_invalid");
        }

        if (!HasExactly(result, RootProperties)
            || (string?)result["role"] != workload
            || string.IsNullOrWhiteSpace((string?)result["summary"])
            || ((string?)result["summary"])!.Length > 2_000
            || result["findings"] is not JsonArray { Count: <= 32 } findings
            || result["limitations"] is not JsonArray { Count: <= 20 } limitations
            || limitations.Any(item => item is not JsonValue limitation
                || !limitation.TryGetValue<string>(out var value)
                || string.IsNullOrWhiteSpace(value)
                || value.Length > 500))
            throw new ManagedWorkflowException("managed_response_invalid");

        var statements = new List<string> { (string)result["summary"]! };
        foreach (var finding in findings)
        {
            if (finding is not JsonObject findingObject
                || !HasExactly(findingObject, FindingProperties)
                || findingObject["statement"] is not JsonValue statement
                || !statement.TryGetValue<string>(out var statementText)
                || string.IsNullOrWhiteSpace(statementText)
                || statementText.Length > 1_000
                || findingObject["status"] is not JsonValue status
                || !status.TryGetValue<string>(out var statusText)
                || statusText is not ("supported" or "uncertain" or "insufficient-evidence")
                || findingObject["evidenceIds"] is not JsonArray { Count: <= 8 } cited
                || findingObject["uncertainty"] is not JsonValue uncertainty
                || !uncertainty.TryGetValue<string>(out var uncertaintyText)
                || uncertaintyText.Length > 500)
                throw new ManagedWorkflowException("managed_response_invalid");

            var citedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in cited)
            {
                if (id is not JsonValue idNode
                    || !idNode.TryGetValue<string>(out var evidenceId)
                    || !evidenceIds.Contains(evidenceId)
                    || !citedIds.Add(evidenceId))
                    throw new ManagedWorkflowException("managed_response_invalid");
            }
            if (statusText == "supported" && citedIds.Count == 0)
                throw new ManagedWorkflowException("managed_response_invalid");
            statements.Add(statementText);
            statements.Add(uncertaintyText);
        }

        statements.AddRange(limitations.Select(item => item!.GetValue<string>()));
        if (ContainsAffirmativeForbiddenConclusion(string.Join('\n', statements)))
            throw new ManagedWorkflowException("managed_response_authority_violation");

        var (inputTokens, outputTokens) = Usage(response);
        if (inputTokens is > ManagedWorkflowLimits.MaxInputTokensPerRole
            || outputTokens is > ManagedWorkflowLimits.MaxOutputTokensPerRole)
            throw new ManagedWorkflowException("managed_response_token_limit");

        return (result, inputTokens, outputTokens);
    }

    private static bool ContainsAffirmativeForbiddenConclusion(string text)
    {
        foreach (Match match in ForbiddenConclusion.Matches(text))
        {
            var prefix = text[Math.Max(0, match.Index - 80)..match.Index];
            if (!NegationPrefix.IsMatch(prefix)) return true;
        }
        return false;
    }

    private static bool HasExactly(JsonObject value, IReadOnlyCollection<string> required)
    {
        var properties = value.Select(property => property.Key).ToArray();
        return properties.Length == required.Count && properties.ToHashSet(StringComparer.Ordinal).SetEquals(required);
    }

    private static (long? InputTokens, long? OutputTokens) Usage(JsonObject response)
    {
        if (response["usage"] is not JsonObject usage) return (null, null);
        var inputTokens = ReadTokenCount(usage, "input_tokens");
        var outputTokens = ReadTokenCount(usage, "output_tokens");
        return (inputTokens, outputTokens);
    }

    private static long? ReadTokenCount(JsonObject usage, string name)
    {
        if (usage[name] is null) return null;
        if (usage[name] is not JsonValue value)
            throw new ManagedWorkflowException("managed_response_invalid");
        long count;
        if (value.TryGetValue<long>(out var longCount)) count = longCount;
        else if (value.TryGetValue<int>(out var intCount)) count = intCount;
        else throw new ManagedWorkflowException("managed_response_invalid");
        if (count < 0) throw new ManagedWorkflowException("managed_response_invalid");
        return count;
    }
}
