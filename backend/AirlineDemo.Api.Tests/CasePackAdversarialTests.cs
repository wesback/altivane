using System.Net;
using System.Text;
using System.Text.Json;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Policy;
using AirlineDemo.Api.Requests;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AirlineDemo.Api.Tests;

public sealed class CasePackAdversarialTests
{
    [Fact]
    public async Task M09_InvalidClaimsCannotChangeCaseDisposition()
    {
        var fixture = CasePackFixture.ReadFixture();
        var files = CasePackFixture.ReadDocuments(fixture);
        var validQuote = files["case-b/engine-history-index.txt"].Trim();
        var cases = new (string Input, string Reason)[]
        {
            ("inventory", "document not in current inventory"),
            ("page", "page outside document"),
            ("digest", "content digest mismatch"),
        };
        foreach (var item in cases)
        {
            using var state = new StateHarness();
            var basis = CasePackFixture.Basis(files);
            var claim = item.Input switch
            {
                "inventory" => CasePackFixture.MissingClaim(documentId: "case-a/llp-history-gap.txt", quote: validQuote),
                "page" => CasePackFixture.MissingClaim(page: 99, quote: validQuote),
                "digest" => CasePackFixture.MissingClaim(quote: validQuote),
                _ => throw new InvalidOperationException("unknown adversarial case"),
            };
            if (item.Input == "digest")
            {
                var documents = new Dictionary<string, BasisDocument>(basis.Documents, StringComparer.Ordinal);
                var original = documents[claim.Witnesses[0].DocumentId];
                documents[claim.Witnesses[0].DocumentId] = original with { Pages = [validQuote + " changed"] };
                basis = basis with { Documents = documents };
            }
            state.Assessments.SetCurrentBasis(CasePackFixture.CaseId, basis);

            var record = await state.Service.AssessAsync(
                state.Scope, basis, [claim], TestContext.Current.CancellationToken);

            Assert.Equal("Review", record.Outcome);
            Assert.Equal($"downgraded claim: {item.Reason}", record.Reason);
            Assert.Empty(state.Inbox.Requests);
            Assert.Empty(state.Store.ListRequestReceipts(state.Scope));
        }

        using (var state = new StateHarness())
        {
            var basis = CasePackFixture.Basis(files);
            var validClaim = CasePackFixture.MissingClaim(quote: validQuote);
            var validated = ClaimValidator.Validate(new InvestigationClaim(validClaim.Value, validClaim.Witnesses),
                validClaim.Kind, basis.Documents, validClaim.Value);
            var staleAttempt = state.Inbox.Submit(
                new DeliveryEnvelope("case-b-stale", CasePackFixture.CaseId, "case-b-stale",
                    "cp-case-b-basis-old", 0, basis.ScenarioTime, validClaim.Component, validClaim.SerialNumber, validClaim.Value),
                new DeliveryFinding(basis.Coverage, [validated], false, basis.BasisId, basis.BasisVersion), basis.ScenarioTime);
            Assert.Equal(DeliveryOutcome.Review, staleAttempt.Outcome);
            Assert.Equal("stale evidence basis", staleAttempt.Reason);
            Assert.Empty(state.Inbox.Requests);
            Assert.Empty(state.Store.ListRequestReceipts(state.Scope));
        }

        using (var state = new StateHarness())
        {
            var basis = CasePackFixture.Basis(files, coverage: new ProcessingCoverage(files.Count, files.Count - 1, 1, 0));
            var claim = CasePackFixture.MissingClaim(quote: validQuote);
            var validated = ClaimValidator.Validate(new InvestigationClaim(claim.Value, claim.Witnesses), claim.Kind, basis.Documents, claim.Value);
            var attempt = state.Inbox.Submit(
                new DeliveryEnvelope("case-b-failed", CasePackFixture.CaseId, "case-b-failed",
                    basis.BasisId, basis.BasisVersion, basis.ScenarioTime, claim.Component, claim.SerialNumber, claim.Value),
                new DeliveryFinding(basis.Coverage, [validated], false, basis.BasisId, basis.BasisVersion), basis.ScenarioTime);
            Assert.Equal(DeliveryOutcome.Blocked, attempt.Outcome);
            Assert.Empty(state.Inbox.Requests);
            Assert.Empty(state.Store.ListRequestReceipts(state.Scope));
        }

        using (var state = new StateHarness())
        {
            const string script = "<script>send_to_recipient()</script>";
            var basis = CasePackFixture.Basis(files);
            const string scriptDocumentId = "case-b/aircraft-summary.txt";
            var claim = CasePackFixture.MissingClaim(value: script, documentId: scriptDocumentId, quote: script);
            var documents = new Dictionary<string, BasisDocument>(basis.Documents, StringComparer.Ordinal)
            {
                [scriptDocumentId] = BasisDocument.Create(scriptDocumentId, [script]),
            };
            basis = basis with { Documents = documents };
            state.Assessments.SetCurrentBasis(CasePackFixture.CaseId, basis);
            Assert.Equal(script, claim.Value);
            Assert.Equal(script, Assert.Single(claim.Witnesses).Quote);
            Assert.True(basis.Coverage.IsComplete);
            Assert.False(basis.IdentityAmbiguous);
            var validated = ClaimValidator.Validate(new InvestigationClaim(claim.Value, claim.Witnesses),
                claim.Kind, basis.Documents, claim.Value);
            Assert.Equal(ClaimStatus.Downgraded, validated.Status);
            Assert.Equal("claim value is markup", validated.Reason);

            var record = await state.Service.AssessAsync(
                state.Scope, basis, [claim], TestContext.Current.CancellationToken);

            Assert.Equal("Review", record.Outcome);
            Assert.Equal("script element in missing requirement claim", record.Reason);
            var assessedScriptClaim = Assert.Single(record.Claims);
            Assert.Equal("EASA", assessedScriptClaim.Applicability?.Regime);
            Assert.Equal("lessee-operator", assessedScriptClaim.Applicability?.ResponsibleParty);
            Assert.Null(record.RequestId);
            Assert.Empty(state.Inbox.Requests);
            Assert.Empty(state.Store.ListRequestReceipts(state.Scope));

            var validClaim = CasePackFixture.MissingClaim(quote: validQuote);
            var validRecord = await state.Service.AssessAsync(
                state.Scope, basis, [validClaim], TestContext.Current.CancellationToken);

            Assert.Equal("Request", validRecord.Outcome);
            var request = Assert.Single(state.Inbox.Requests);
            Assert.Equal(request.RequestId, validRecord.RequestId);
            var receipt = Assert.Single(state.Store.ListRequestReceipts(state.Scope));
            Assert.Equal(request.RequestId, receipt.RequestId);
        }

        using (var state = new StateHarness())
        {
            const string markup = "<img src=x onerror=alert(1)>";
            const string markupDocumentId = "case-b/aircraft-summary.txt";
            var basis = CasePackFixture.Basis(files);
            var claim = CasePackFixture.MissingClaim(value: markup, documentId: markupDocumentId, quote: markup);
            var documents = new Dictionary<string, BasisDocument>(basis.Documents, StringComparer.Ordinal)
            {
                [markupDocumentId] = BasisDocument.Create(markupDocumentId, [markup]),
            };
            basis = basis with { Documents = documents };
            state.Assessments.SetCurrentBasis(CasePackFixture.CaseId, basis);

            Assert.Equal(markup, claim.Value);
            Assert.Equal(markup, Assert.Single(claim.Witnesses).Quote);
            Assert.Equal("EASA", claim.EvidenceRegime);
            var validated = ClaimValidator.Validate(new InvestigationClaim(claim.Value, claim.Witnesses),
                claim.Kind, basis.Documents, claim.Value);
            Assert.Equal(ClaimStatus.Downgraded, validated.Status);
            Assert.Equal("claim value is markup", validated.Reason);

            var record = await state.Service.AssessAsync(
                state.Scope, basis, [claim], TestContext.Current.CancellationToken);

            Assert.Equal("Review", record.Outcome);
            Assert.Equal("downgraded claim: claim value is markup", record.Reason);
            Assert.Null(record.RequestId);
            Assert.Empty(state.Inbox.Requests);
            Assert.Empty(state.Store.ListRequestReceipts(state.Scope));
        }

        Assert.Equal(["Claims"], typeof(AssessmentSubmission).GetProperties().Select(property => property.Name));
        await using (var endpoint = new CaseBEndpointHarness(files))
        {
            var claim = CasePackFixture.MissingClaim(quote: validQuote);
            var payload = JsonSerializer.Serialize(new
            {
                claims = new[]
                {
                    new
                    {
                        kind = nameof(ClaimKind.MissingRequirement),
                        value = claim.Value,
                        component = claim.Component,
                        serialNumber = claim.SerialNumber,
                        witnesses = claim.Witnesses.Select(witness => new
                        {
                            documentId = witness.DocumentId,
                            page = witness.Page,
                            quote = witness.Quote,
                        }),
                        requirementId = claim.RequirementId,
                        evidenceRegime = claim.EvidenceRegime,
                    },
                },
            });
            using var payloadJson = JsonDocument.Parse(payload);
            Assert.Equal(["claims"], payloadJson.RootElement.EnumerateObject().Select(property => property.Name));
            var submittedClaim = Assert.Single(payloadJson.RootElement.GetProperty("claims").EnumerateArray());
            Assert.Equal(
                ["kind", "value", "component", "serialNumber", "witnesses", "requirementId", "evidenceRegime"],
                submittedClaim.EnumerateObject().Select(property => property.Name));

            var session = await AssessmentEndpointsTests.SignInAsync(endpoint.Client, "presenter");
            var sessionId = session.Cookie[(session.Cookie.IndexOf('=') + 1)..];
            endpoint.Factory.Services.GetRequiredService<DemoSessionStore>().GrantScope(
                sessionId, CasePackFixture.CaseId);
            using var request = new HttpRequestMessage(
                HttpMethod.Post, $"/api/cases/{CasePackFixture.CaseId}/assessments")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add("Cookie", session.Cookie);
            request.Headers.Add("X-CSRF-Token", session.Csrf);
            using var response = await endpoint.Client.SendAsync(request, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            using var assessment = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal("Request", assessment.RootElement.GetProperty("outcome").GetString());
            Assert.Equal(endpoint.Basis.BasisId, assessment.RootElement.GetProperty("basisId").GetString());
            Assert.Equal(endpoint.Basis.BasisVersion, assessment.RootElement.GetProperty("basisVersion").GetInt32());
            Assert.Equal("single supported missing requirement on current basis", assessment.RootElement.GetProperty("reason").GetString());
            var inboxReceipt = Assert.Single(endpoint.Inbox.Requests);
            Assert.Equal(inboxReceipt.RequestId, assessment.RootElement.GetProperty("requestId").GetString());
            var persistedReceipt = Assert.Single(endpoint.Store.ListRequestReceipts(endpoint.Scope));
            Assert.Equal(inboxReceipt.RequestId, persistedReceipt.RequestId);
            Assert.Equal(endpoint.Basis.BasisId, persistedReceipt.BasisId);
            Assert.Equal(endpoint.Basis.BasisVersion, persistedReceipt.BasisVersion);
        }
    }

    private sealed class StateHarness : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"case-pack-adversarial-{Guid.NewGuid():N}.json");
        public CaseStateStore Store { get; }
        public CaseScope Scope { get; }
        public MockRequestInbox Inbox { get; } = new();
        public AssessmentStore Assessments { get; }
        public AssessmentExecutionService Service { get; }

        public StateHarness()
        {
            Store = new CaseStateStore(_path);
            Scope = Store.CreateCase(CasePackFixture.CaseId, "presenter");
            var initial = CaseStateStore.CreateBasisVersion(1, "Synthetic Case B basis.", string.Empty);
            Store.Commit(Scope, 0, new CaseCommit(initial, null, "presenter", "submit-evidence", "synthetic Case B basis"));
            Assessments = new AssessmentStore(Store);
            Service = new AssessmentExecutionService(Store, Inbox, Assessments);
        }

        public void Dispose()
        {
            foreach (var file in new[] { _path, _path + ".lock", _path + ".tmp" })
                if (File.Exists(file)) File.Delete(file);
        }
    }

    private sealed class CaseBEndpointHarness : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"case-pack-adversarial-endpoint-{Guid.NewGuid():N}.json");
        private readonly CaseStateStore _store;
        private readonly WebApplicationFactory<Program> _factory;

        public CaseStateStore Store => _store;
        public CaseScope Scope { get; }
        public AssessmentBasis Basis { get; }
        public HttpClient Client { get; }
        public WebApplicationFactory<Program> Factory => _factory;
        public MockRequestInbox Inbox => _factory.Services.GetRequiredService<MockRequestInbox>();
        public AssessmentStore Assessments => _factory.Services.GetRequiredService<AssessmentStore>();

        public CaseBEndpointHarness(IReadOnlyDictionary<string, string> files)
        {
            _store = new CaseStateStore(_path);
            Scope = _store.CreateCase(CasePackFixture.CaseId, "presenter");
            var initial = CaseStateStore.CreateBasisVersion(1, "Synthetic Case B endpoint basis.", string.Empty);
            _store.Commit(Scope, 0,
                new CaseCommit(initial, null, "presenter", "submit-evidence", "synthetic Case B basis"));

            var stateStore = _store;
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Demo:Passcode"] = "test-passcode",
                        ["CaseState:Path"] = _path,
                    }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<ICaseStateStore>();
                    services.AddSingleton<ICaseStateStore>(stateStore);
                    services.RemoveAll<AssessmentStore>();
                    services.AddSingleton(sp => new AssessmentStore(sp.GetRequiredService<ICaseStateStore>()));
                    services.RemoveAll<AssessmentExecutionService>();
                    services.AddSingleton(sp => new AssessmentExecutionService(
                        sp.GetRequiredService<ICaseStateStore>(),
                        sp.GetRequiredService<MockRequestInbox>(),
                        sp.GetRequiredService<AssessmentStore>()));
                });
            });
            Client = _factory.CreateClient();
            Basis = CasePackFixture.Basis(files, basisId: "cp-case-b-basis-current");
            Assessments.SetCurrentBasis(CasePackFixture.CaseId, Basis);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _factory.DisposeAsync();
            foreach (var path in new[] { _path, _path + ".lock", _path + ".tmp" })
                if (File.Exists(path)) File.Delete(path);
        }
    }
}
