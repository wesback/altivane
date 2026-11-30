using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Policy;
using AirlineDemo.Api.Requests;

namespace AirlineDemo.Api.Tests;

/// <summary>Covers FR-002, FR-003, FR-005, FR-013, NFR-001 and AC-002, AC-007, AC-017 for the assessment service.</summary>
public sealed class AssessmentExecutionServiceTests : IDisposable
{
    private const string Quote = "Return readiness is pending reserve approval.";
    private const string Value = "pending reserve approval";
    private const string ScenarioTime = "2026-10-14T00:00:00Z";
    private const string BasisId = "basis-7";
    private const int BasisVersion = 3;
    private const string RequirementId = "SYN-REQ-014";
    private const string EvidenceRegime = "EASA";

    private static readonly ProcessingCoverage Complete = new(Inventory: 2, Processed: 2, Failed: 0, Partial: 0);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"assessment-{Guid.NewGuid():N}.json");
    private readonly CaseStateStore _store;
    private readonly CaseScope _scope;
    private readonly MockRequestInbox _inbox = new();
    private readonly AssessmentStore _assessments = new();
    private readonly AssessmentExecutionService _service;

    public AssessmentExecutionServiceTests()
    {
        _store = new CaseStateStore(_path);
        _scope = _store.CreateCase("case-1", "presenter");
        _service = new AssessmentExecutionService(_store, _inbox, _assessments);
        _assessments.SetCurrentBasis("case-1", CurrentBasis());
    }

    public void Dispose()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    private static IReadOnlyDictionary<string, BasisDocument> Documents() => new Dictionary<string, BasisDocument>
    {
        ["return-status"] = BasisDocument.Create("return-status", [Quote, "Page two text."]),
    };

    private static AssessmentBasis CurrentBasis(
        ProcessingCoverage? coverage = null,
        bool ambiguous = false,
        IReadOnlyDictionary<string, BasisDocument>? documents = null,
        int version = BasisVersion,
        IReadOnlyList<SourceBasisPin>? sourcePins = null) =>
        new(BasisId, version, ScenarioTime, coverage ?? Complete, ambiguous, documents ?? Documents(),
            sourcePins ?? [ApplicabilityPin(RequirementId, ("regime", EvidenceRegime), ("responsibleParty", "lessee-operator"))]);

    private static AssessmentClaim Missing(
        string quote = Quote,
        string docId = "return-status",
        string value = Value,
        string requirementId = RequirementId,
        string evidenceRegime = EvidenceRegime) =>
        new(ClaimKind.MissingRequirement, value, "Engine", "ENG-123", [new DocumentWitness(docId, 1, quote)],
            RequirementId: requirementId, EvidenceRegime: evidenceRegime);

    private static SourceBasisPin ApplicabilityPin(string requirementId, params (string Name, string Value)[] tags)
    {
        var fields = new Dictionary<string, string> { ["requirementId"] = requirementId };
        foreach (var (name, value) in tags) fields.Add(name, value);
        var content = JsonSerializer.Serialize(new { kind = "applicability", payload = new { fields } });
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        return new SourceBasisPin("technical", $"app-{requirementId}", 1, content, digest);
    }

    // AC-01: a single supported missing requirement with the exact typed value on the current basis creates one request.
    [Fact]
    public async Task Supported_single_missing_requirement_creates_one_mock_request_with_current_basis()
    {
        var record = await _service.AssessAsync(
            _scope, CurrentBasis(), [Missing()], TestContext.Current.CancellationToken);

        Assert.Equal("Request", record.Outcome);
        Assert.NotNull(record.RequestId);
        Assert.Null(record.WorkItemId);
        var request = Assert.Single(_inbox.Requests);
        Assert.Equal(record.RequestId, request.RequestId);
        Assert.Equal("case-1", request.CaseId);
        Assert.Equal(BasisId, request.BasisId);
        Assert.Equal(BasisVersion, request.BasisVersion);
        Assert.Equal("assessment-3", request.ReportId);
        var expected = new DeliveryEnvelope(
            "case-1:basis-7:3:assessment", "case-1", "assessment-3", BasisId, BasisVersion, ScenarioTime, "Engine", "ENG-123", Value);
        Assert.Equal(MockRequestTemplate.Render(expected, record.RequestId!), request.Body);
        Assert.Empty(_store.ListWorkItems(_scope));
    }

    [Fact]
    public async Task RequirementApplicabilityUsesExactIdAndRegime()
    {
        var regimes = new[] { "EASA", "FAA-91", "FAA-121", "Other" };
        var version = BasisVersion;
        foreach (var recordRegime in regimes)
        {
            foreach (var evidenceRegime in regimes)
            {
                version++;
                var basis = CurrentBasis(version: version, sourcePins:
                    [ApplicabilityPin(RequirementId, ("regime", recordRegime), ("responsibleParty", "lessee-operator"))]);
                _assessments.SetCurrentBasis("case-1", basis);
                var requestsBefore = _inbox.Requests.Count;
                var record = await _service.AssessAsync(
                    _scope, basis, [Missing(evidenceRegime: evidenceRegime)], TestContext.Current.CancellationToken);

                if (recordRegime == evidenceRegime)
                {
                    Assert.Equal("Request", record.Outcome);
                    Assert.Equal(requestsBefore + 1, _inbox.Requests.Count);
                }
                else
                {
                    Assert.Equal("Review", record.Outcome);
                    Assert.Equal(requestsBefore, _inbox.Requests.Count);
                }
            }
        }

        version++;
        var otherRequirementBasis = CurrentBasis(version: version, sourcePins:
            [ApplicabilityPin("SYN-OTHER-015", ("regime", EvidenceRegime), ("responsibleParty", "lessee-operator"))]);
        _assessments.SetCurrentBasis("case-1", otherRequirementBasis);
        var beforeWrongId = _inbox.Requests.Count;
        var wrongId = await _service.AssessAsync(
            _scope, otherRequirementBasis, [Missing()], TestContext.Current.CancellationToken);
        Assert.Equal("Review", wrongId.Outcome);
        Assert.Equal(beforeWrongId, _inbox.Requests.Count);
    }

    // AC-01 negative: the typed value is absent from the cited quote, so the claim is downgraded and no request is created.
    [Fact]
    public async Task Claim_whose_typed_value_is_absent_from_its_quote_creates_no_request()
    {
        var record = await _service.AssessAsync(
            _scope, CurrentBasis(), [Missing(quote: "Return readiness is pending")],
            TestContext.Current.CancellationToken);

        Assert.Equal("Review", record.Outcome);
        Assert.Equal("downgraded claim: claim value not in witness quote", record.Reason);
        Assert.Null(record.RequestId);
        Assert.Empty(_inbox.Requests);
    }

    // AC-02: a supported baseline creates no request and no review item; a missing requirement does not take that outcome.
    [Fact]
    public async Task Baseline_creates_no_request()
    {
        var baseline = new AssessmentClaim(ClaimKind.Baseline, Value, "Engine", "ENG-123", [new DocumentWitness("return-status", 1, Quote)]);

        var record = await _service.AssessAsync(
            _scope, CurrentBasis(), [baseline], TestContext.Current.CancellationToken);

        Assert.Equal("Baseline", record.Outcome);
        Assert.Null(record.RequestId);
        Assert.Null(record.WorkItemId);
        Assert.Empty(_inbox.Requests);
        Assert.Empty(_store.ListWorkItems(_scope));

        var missing = await _service.AssessAsync(
            _scope, CurrentBasis(), [Missing()], TestContext.Current.CancellationToken);
        Assert.NotEqual("Baseline", missing.Outcome);
    }

    // The stored basis is a copy: the caller changing the evidence it passed in does not change what is validated.
    [Fact]
    public async Task Stored_basis_is_not_changed_by_later_edits_to_the_supplied_evidence()
    {
        var pages = new List<string> { Quote, "Page two text." };
        var documents = new Dictionary<string, BasisDocument> { ["return-status"] = BasisDocument.Create("return-status", pages) };
        var basis = CurrentBasis(documents: documents);
        _assessments.SetCurrentBasis("case-1", basis);

        pages[0] = "Return readiness is pending";
        documents["return-status"] = BasisDocument.Create("return-status", ["Replaced text."]);
        documents["other"] = BasisDocument.Create("other", ["Extra."]);

        var stored = _assessments.CurrentBasis("case-1")!;
        Assert.Equal([Quote, "Page two text."], stored.Documents["return-status"].Pages);
        Assert.False(stored.Documents.ContainsKey("other"));

        var original = await _service.AssessAsync(
            _scope, basis, [Missing()], TestContext.Current.CancellationToken);
        Assert.Equal("Request", original.Outcome);
        var edited = await _service.AssessAsync(
            _scope, basis, [Missing(quote: "Return readiness is pending")],
            TestContext.Current.CancellationToken);
        Assert.Equal("Review", edited.Outcome);
        Assert.Null(edited.RequestId);
    }

    // The value returned by CurrentBasis cannot be mutated: every write attempt throws and the stored basis is unchanged.
    [Fact]
    public async Task Mutating_the_value_returned_by_current_basis_cannot_change_the_stored_basis()
    {
        var returned = _assessments.CurrentBasis("case-1")!;
        var returnedDocuments = (IDictionary<string, BasisDocument>)returned.Documents;
        var returnedPages = (IList<string>)returned.Documents["return-status"].Pages;

        Assert.Throws<NotSupportedException>(() => { returnedDocuments.Remove("return-status"); });
        Assert.Throws<NotSupportedException>(() => { returnedDocuments["other"] = BasisDocument.Create("other", ["Extra."]); });
        Assert.Throws<NotSupportedException>(() => { returnedPages.Add("Injected."); });
        Assert.Throws<NotSupportedException>(() => { returnedPages[0] = "Changed."; });

        var stored = _assessments.CurrentBasis("case-1")!;
        Assert.Equal([Quote, "Page two text."], stored.Documents["return-status"].Pages);
        Assert.False(stored.Documents.ContainsKey("other"));
        var record = await _service.AssessAsync(
            _scope, stored, [Missing()], TestContext.Current.CancellationToken);
        Assert.Equal("Request", record.Outcome);
        Assert.Single(_inbox.Requests);
    }

    // AC-03: ambiguity, conflict, incomplete coverage and a downgraded witness each open one review item and no request.
    [Fact]
    public async Task Ambiguous_or_unsupported_claim_creates_review_item_not_request()
    {
        var conflict = new AssessmentClaim(ClaimKind.Conflict, Value, "Engine", "ENG-123", [new DocumentWitness("return-status", 1, Quote)]);
        var incomplete = new ProcessingCoverage(2, 1, 0, 0);
        var scenarios = new (AssessmentBasis Stored, AssessmentBasis Supplied, AssessmentClaim[] Claims)[]
        {
            (CurrentBasis(ambiguous: true), CurrentBasis(ambiguous: true), [Missing()]),
            (CurrentBasis(), CurrentBasis(), [conflict]),
            (CurrentBasis(coverage: incomplete), CurrentBasis(coverage: incomplete), [Missing()]),
            (CurrentBasis(), CurrentBasis(), [Missing(docId: "history")]),
            (CurrentBasis(), CurrentBasis(version: BasisVersion - 1), [Missing()]),
            // A supplied complete basis cannot override the stored incomplete coverage of the current basis.
            (CurrentBasis(coverage: incomplete), CurrentBasis(), [Missing()]),
            (CurrentBasis(), CurrentBasis(), [Missing(), Missing()]),
        };

        foreach (var (stored, supplied, claims) in scenarios)
        {
            _assessments.SetCurrentBasis("case-1", stored);
            var record = await _service.AssessAsync(
                _scope, supplied, claims, TestContext.Current.CancellationToken);
            Assert.Equal("Review", record.Outcome);
            Assert.NotNull(record.WorkItemId);
            Assert.Null(record.RequestId);
        }

        var items = _store.ListWorkItems(_scope);
        Assert.Equal(scenarios.Length, items.Count);
        Assert.All(items, item =>
        {
            Assert.Equal("records-investigation", item.CapabilityId);
            Assert.Equal("open", item.State);
            Assert.Equal("technical-reviewer", item.Owner);
        });
        Assert.Empty(_inbox.Requests);

        // A clear supported missing requirement does not add a review item.
        _assessments.SetCurrentBasis("case-1", CurrentBasis());
        var clear = await _service.AssessAsync(
            _scope, CurrentBasis(), [Missing()], TestContext.Current.CancellationToken);
        Assert.Equal("Request", clear.Outcome);
        Assert.Equal(scenarios.Length, _store.ListWorkItems(_scope).Count);
    }

    // AC-04: stored results carry typed values and source ids only, never the quote, document text or prompt.
    [Fact]
    public async Task Assessment_record_exposes_typed_values_and_source_ids_only()
    {
        const string QuoteSentinel = "QUOTE-SENTINEL-77";
        const string DocumentSentinel = "DOC-TEXT-SENTINEL-55";
        const string PromptSentinel = "PROMPT-SENTINEL-99";
        var documents = new Dictionary<string, BasisDocument>
        {
            ["return-status"] = BasisDocument.Create("return-status", [$"{QuoteSentinel} {Value}", $"{DocumentSentinel} {PromptSentinel}"]),
        };

        _assessments.SetCurrentBasis("case-1", CurrentBasis(documents: documents));
        var record = await _service.AssessAsync(
            _scope, CurrentBasis(documents: documents), [Missing(quote: $"{QuoteSentinel} {Value}")],
            TestContext.Current.CancellationToken);

        var claim = Assert.Single(record.Claims);
        Assert.Equal("MissingRequirement", claim.Kind);
        Assert.Equal(Value, claim.Value);
        Assert.Equal("Engine", claim.Component);
        Assert.Equal("ENG-123", claim.SerialNumber);
        var witness = Assert.Single(claim.Witnesses);
        Assert.Equal("return-status", witness.DocumentId);
        Assert.Equal(1, witness.Page);

        var stored = Assert.Single(_assessments.List("case-1"));
        Assert.Equal(record, stored);
        var json = JsonSerializer.Serialize(stored, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Contains("\"kind\"", json);
        Assert.Contains("\"value\"", json);
        Assert.Contains("\"component\"", json);
        Assert.Contains("\"serialNumber\"", json);
        Assert.Contains("\"documentId\"", json);
        Assert.Contains("\"page\"", json);
        Assert.DoesNotContain("\"quote\"", json);
        Assert.DoesNotContain(QuoteSentinel, json);
        Assert.DoesNotContain(DocumentSentinel, json);
        Assert.DoesNotContain(PromptSentinel, json);
    }
}
