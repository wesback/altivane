using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Finance;
using AirlineDemo.Api.Obligations;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.SourceSystems;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Tests;

/// <summary>
/// Criterion-to-test map (issue #245):
/// AC1 session actors and one audit event per decision: Valid_decisions_append_audit_events_with_session_actors.
/// AC2 role, CSRF and case scope: Decisions_require_session_role_csrf_and_case_scope.
/// AC3 invalid and stale input leaves state unchanged: Invalid_and_stale_decisions_do_not_change_case_state.
/// AC4 simulated flags and no delivery: Decisions_are_simulated_and_cannot_deliver.
/// </summary>
public sealed class FinanceDecisionEndpointsTests
{
    private const string Passcode = "test-passcode";
    private const string Owner = "demo-owner";
    private const string ReservePath = "/api/cases/case-001/reserve/decisions";
    private const string LegalPath = "/api/cases/case-001/obligations/OBL-1/decisions";
    private static readonly DateTimeOffset Now = new(2026, 10, 13, 1, 0, 0, TimeSpan.Zero);

    private sealed class RecordingNoticeSender : INoticeSender
    {
        public int Calls { get; private set; }

        public void Send(NoticeDraft draft) => Calls++;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Harness : IAsyncDisposable
    {
        public readonly string FilePath = Path.Combine(Path.GetTempPath(), $"finance-decisions-{Guid.NewGuid():N}.json");
        public readonly RecordingNoticeSender Sender = new();
        public readonly WebApplicationFactory<Program> Factory;
        public readonly HttpClient Client;

        public Harness()
        {
            var seed = new CaseStateStore(FilePath);
            var scope = seed.CreateCase("case-001", Owner);
            seed.CreateCase("case-002", Owner);
            seed.Commit(scope, 0, new CaseCommit(CaseStateStore.CreateBasisVersion(1, BasisContent(), ""),
                null, "presenter", "source-basis.gathered", "Synthetic test basis."));

            var path = FilePath;
            var sender = Sender;
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Demo:Passcode"] = Passcode,
                        ["CaseState:Path"] = path,
                    }));
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<TimeProvider>(new FixedTimeProvider(Now));
                    services.AddSingleton<INoticeSender>(sender);
                });
            });
            Client = Factory.CreateClient();
        }

        public Harness Seed(string caseId, params NoticeDraft[] drafts)
        {
            Factory.Services.GetRequiredService<FinanceInputStore>().Set(caseId,
                new FinanceInputs(null, null, Obligation(), drafts));
            return this;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Factory.DisposeAsync();
            File.Delete(FilePath);
        }
    }

    private static Obligation Obligation() => new(
        "OBL-1",
        1,
        new DateOnly(2026, 10, 10),
        new DateOnly(2026, 10, 14),
        new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero),
        [new LinkedRequirement("REQ-1", RequirementEvidence.Missing, null)],
        null);

    private static NoticeDraft Draft(string id, NoticeDraftStatus status) =>
        new(id, "OBL-1", 1, ["REQ-1"], Now, status, "Synthetic notice body.");

    private static string BasisContent(string rate = "12.345", bool includeFinance = true)
    {
        var date = new DateOnly(2026, 10, 13);
        var clause = new SourceRecord<ContractsPayload>
        {
            SourceId = "contracts", RecordId = "clause-1", RecordVersion = 1, CaseId = "case-001", AsOf = date,
            Kind = "obligation_clause", Payload = new(new Dictionary<string, string>
            {
                ["clauseId"] = "SYN-1", ["obligation"] = "return_condition_report",
                ["noticeWindowStart"] = "2026-10-10", ["noticeWindowEnd"] = "2026-10-14", ["noticeWindowDays"] = "5",
            }),
        };
        var technical = new SourceRecord<TechnicalPayload>
        {
            SourceId = "technical", RecordId = "usage-1", RecordVersion = 1, CaseId = "case-001", AsOf = date,
            Kind = "utilization", Payload = new(new Dictionary<string, string>
            { ["periodStart"] = "2026-09-01", ["periodEnd"] = "2026-09-30", ["hours"] = "4" }),
        };
        var finance = new SourceRecord<FinancePayload>
        {
            SourceId = "finance", RecordId = "rate-1", RecordVersion = 1, CaseId = "case-001", AsOf = date,
            Kind = "maintenance_reserve", Payload = new(new Dictionary<string, string>
            { ["period"] = "2026-09", ["rateBasis"] = "per_flight_hour", ["rate"] = rate }),
        };
        var pins = EvidenceIntake.CreateSourcePins("contracts", "case-001", [clause]).ToList();
        pins.AddRange(EvidenceIntake.CreateSourcePins("technical", "case-001", [technical]));
        if (includeFinance) pins.AddRange(EvidenceIntake.CreateSourcePins("finance", "case-001", [finance]));
        return EvidenceIntake.CreateSourceBasis(pins).Content;
    }

    private static async Task<string> ReserveFingerprintAsync(HttpClient client, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/cases/case-001/reserve");
        request.Headers.Add("Cookie", cookie);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("reviewBasisFingerprint").GetString()!;
    }

    private static async Task<(string DraftId, string Fingerprint)> CurrentDraftAsync(HttpClient client, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/cases/case-001/obligations");
        request.Headers.Add("Cookie", cookie);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        var draft = root.GetProperty("drafts").EnumerateArray().Single(d => d.GetProperty("status").GetInt32() == 0);
        return (draft.GetProperty("id").GetString()!, root.GetProperty("reviewBasisFingerprint").GetString()!);
    }

    private static async Task<(string Cookie, string Csrf)> SignInAsync(HttpClient client, string userId)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/sign-in", new { userId, passcode = Passcode });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (cookie, json.RootElement.GetProperty("csrfToken").GetString()!);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body, string? cookie = null, string? csrf = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (csrf is not null) request.Headers.Add("X-CSRF-Token", csrf);
        return await client.SendAsync(request);
    }

    private static CaseState State(Harness h, string caseId)
    {
        var store = h.Factory.Services.GetRequiredService<ICaseStateStore>();
        return store.Read(store.AuthorizeCase(caseId, Owner));
    }

    private static (long Revision, string Audit) Snapshot(Harness h, string caseId)
    {
        var state = State(h, caseId);
        return (state.Revision, JsonSerializer.Serialize(state.Audit));
    }

    [Fact]
    public async Task Valid_decisions_append_audit_events_with_session_actors()
    {
        await using var h = new Harness().Seed("case-001", Draft("DRAFT-1", NoticeDraftStatus.Current));
        var fin = await SignInAsync(h.Client, "fin-1");
        var legal = await SignInAsync(h.Client, "legal-1");
        var draft = await CurrentDraftAsync(h.Client, legal.Cookie);
        var reserveFingerprint = await ReserveFingerprintAsync(h.Client, fin.Cookie);

        var responses = new[]
        {
            await PostAsync(h.Client, ReservePath, new { expectedRevision = 1, decision = "approve", reason = "Reserve ok.", actorId = "someone-else", expectedReviewBasisFingerprint = reserveFingerprint }, fin.Cookie, fin.Csrf),
            await PostAsync(h.Client, ReservePath, new { expectedRevision = 2, decision = "return", reason = "Recheck usage." }, fin.Cookie, fin.Csrf),
            await PostAsync(h.Client, LegalPath, new { expectedRevision = 3, decision = "signed-off", reason = "Notice approved.", expectedDraftId = draft.DraftId, expectedReviewBasisFingerprint = draft.Fingerprint }, legal.Cookie, legal.Csrf),
            await PostAsync(h.Client, LegalPath, new { expectedRevision = 4, decision = "rejected", reason = "Notice rejected.", actorId = "fin-1", expectedDraftId = draft.DraftId, expectedReviewBasisFingerprint = draft.Fingerprint }, legal.Cookie, legal.Csrf),
        };
        foreach (var response in responses) Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var audit = State(h, "case-001").Audit.Where(item => item.Action != "source-basis.gathered").ToArray();
        Assert.Equal(4, audit.Length);
        Assert.Equal(["fin-1", "fin-1", "legal-1", "legal-1"], audit.Select(a => a.Actor).ToArray());
        Assert.Equal(["reserve.decided", "reserve.decided", "obligation.legal-decided", "obligation.legal-decided"],
            audit.Select(a => a.Action).ToArray());
        Assert.Equal(5, State(h, "case-001").Revision);
    }

    [Fact]
    public async Task Decisions_require_session_role_csrf_and_case_scope()
    {
        await using var h = new Harness().Seed("case-001", Draft("DRAFT-1", NoticeDraftStatus.Current));
        var presenter = await SignInAsync(h.Client, "presenter");
        var fin = await SignInAsync(h.Client, "fin-1");
        var legal = await SignInAsync(h.Client, "legal-1");
        var before = Snapshot(h, "case-001");

        var reserveBody = new { expectedRevision = 0, decision = "approve", reason = "Reserve ok." };
        var legalBody = new { expectedRevision = 0, decision = "signed-off", reason = "Notice approved." };

        // No session.
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(h.Client, ReservePath, reserveBody)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(h.Client, LegalPath, legalBody)).StatusCode);

        // Wrong role.
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(h.Client, ReservePath, reserveBody, presenter.Cookie, presenter.Csrf)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(h.Client, LegalPath, legalBody, presenter.Cookie, presenter.Csrf)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(h.Client, ReservePath, reserveBody, legal.Cookie, legal.Csrf)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(h.Client, LegalPath, legalBody, fin.Cookie, fin.Csrf)).StatusCode);

        // Missing or invalid CSRF token.
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(h.Client, ReservePath, reserveBody, fin.Cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(h.Client, ReservePath, reserveBody, fin.Cookie, "bad-token")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(h.Client, LegalPath, legalBody, legal.Cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(h.Client, LegalPath, legalBody, legal.Cookie, "bad-token")).StatusCode);

        // Out-of-scope case: fin-1 and legal-1 are scoped to case-001 only.
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(h.Client, "/api/cases/case-002/reserve/decisions", reserveBody, fin.Cookie, fin.Csrf)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(h.Client, "/api/cases/case-002/obligations/OBL-1/decisions", legalBody, legal.Cookie, legal.Csrf)).StatusCode);

        Assert.Equal(before, Snapshot(h, "case-001"));
    }

    [Fact]
    public async Task Invalid_and_stale_decisions_do_not_change_case_state()
    {
        await using var h = new Harness().Seed("case-001", Draft("DRAFT-1", NoticeDraftStatus.Current));
        var fin = await SignInAsync(h.Client, "fin-1");
        var legal = await SignInAsync(h.Client, "legal-1");
        var before = Snapshot(h, "case-001");
        var longReason = new string('x', 2001);

        var invalidReserve = new object[]
        {
            new { expectedRevision = 0, decision = "approved", reason = "Reason." },
            new { expectedRevision = 0, decision = (string?)null, reason = "Reason." },
            new { expectedRevision = 0, decision = "approve", reason = (string?)null },
            new { expectedRevision = 0, decision = "approve", reason = "   " },
            new { expectedRevision = 0, decision = "approve", reason = longReason },
        };
        foreach (var body in invalidReserve)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(h.Client, ReservePath, body, fin.Cookie, fin.Csrf)).StatusCode);
            Assert.Equal(before, Snapshot(h, "case-001"));
        }

        var invalidLegal = new object[]
        {
            new { expectedRevision = 0, decision = "approve", reason = "Reason." },
            new { expectedRevision = 0, decision = (string?)null, reason = "Reason." },
            new { expectedRevision = 0, decision = "signed-off", reason = (string?)null },
            new { expectedRevision = 0, decision = "signed-off", reason = "   " },
            new { expectedRevision = 0, decision = "signed-off", reason = longReason },
        };
        foreach (var body in invalidLegal)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(h.Client, LegalPath, body, legal.Cookie, legal.Csrf)).StatusCode);
            Assert.Equal(before, Snapshot(h, "case-001"));
        }

        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, ReservePath, new { expectedRevision = 5, decision = "approve", reason = "Reason." }, fin.Cookie, fin.Csrf)).StatusCode);
        Assert.Equal(before, Snapshot(h, "case-001"));
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, LegalPath, new { expectedRevision = 5, decision = "signed-off", reason = "Reason." }, legal.Cookie, legal.Csrf)).StatusCode);
        Assert.Equal(before, Snapshot(h, "case-001"));
    }

    [Fact]
    public async Task Decisions_are_simulated_and_cannot_deliver()
    {
        await using var h = new Harness().Seed("case-001", Draft("DRAFT-1", NoticeDraftStatus.Current));
        var fin = await SignInAsync(h.Client, "fin-1");
        var legal = await SignInAsync(h.Client, "legal-1");
        var draft = await CurrentDraftAsync(h.Client, legal.Cookie);
        var reserveFingerprint = await ReserveFingerprintAsync(h.Client, fin.Cookie);

        var legalResponse = await PostAsync(h.Client, LegalPath, new { expectedRevision = 1, decision = "signed-off", reason = "Notice approved.", expectedDraftId = draft.DraftId, expectedReviewBasisFingerprint = draft.Fingerprint }, legal.Cookie, legal.Csrf);
        Assert.Equal(HttpStatusCode.OK, legalResponse.StatusCode);
        using (var json = JsonDocument.Parse(await legalResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)))
        {
            Assert.True(json.RootElement.GetProperty("simulated").GetBoolean());
            Assert.False(json.RootElement.GetProperty("noticeSent").GetBoolean());
        }

        var reserveResponse = await PostAsync(h.Client, ReservePath, new { expectedRevision = 2, decision = "approve", reason = "Reserve ok.", expectedReviewBasisFingerprint = reserveFingerprint }, fin.Cookie, fin.Csrf);
        Assert.Equal(HttpStatusCode.OK, reserveResponse.StatusCode);
        using (var json = JsonDocument.Parse(await reserveResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)))
        {
            Assert.True(json.RootElement.GetProperty("simulated").GetBoolean());
            Assert.False(json.RootElement.GetProperty("invoiceIssued").GetBoolean());
        }

        // A resolved obligation does not produce a current notice, even with old draft history.
        var resolved = Obligation() with
        {
            Requirements = [new LinkedRequirement("REQ-1", RequirementEvidence.Satisfied, 1)],
            Review = new TechnicalReview("reviewer-1", true, 1),
        };
        var inputs = h.Factory.Services.GetRequiredService<FinanceInputStore>();
        inputs.Set("case-001", new FinanceInputs(null, null, resolved, [Draft("DRAFT-OLD", NoticeDraftStatus.Superseded)]));
        var before = Snapshot(h, "case-001");
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, LegalPath, new { expectedRevision = 3, decision = "signed-off", reason = "Notice approved." }, legal.Cookie, legal.Csrf)).StatusCode);
        Assert.Equal(before, Snapshot(h, "case-001"));

        inputs.Set("case-001", new FinanceInputs(null, null, resolved, []));
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, LegalPath, new { expectedRevision = 3, decision = "signed-off", reason = "Notice approved." }, legal.Cookie, legal.Csrf)).StatusCode);
        Assert.Equal(before, Snapshot(h, "case-001"));

        Assert.Equal(0, h.Sender.Calls);
    }

    [Fact]
    public async Task Legal_review_refuses_blocked_stale_and_changed_drafts_without_mutation()
    {
        await using var h = new Harness().Seed("case-001", Draft("DRAFT-1", NoticeDraftStatus.Current));
        var legal = await SignInAsync(h.Client, "legal-1");
        var draft = await CurrentDraftAsync(h.Client, legal.Cookie);
        var store = h.Factory.Services.GetRequiredService<ICaseStateStore>();
        var scope = store.AuthorizeCase("case-001", Owner);
        var modes = h.Factory.Services.GetRequiredService<SourceModeStore>();
        Assert.Equal(SourceModeOutcome.Recorded, modes.Set(scope, "presenter", "unavailable", 1, "contracts", "unavailable").Outcome);
        var before = Snapshot(h, "case-001");

        var stale = new { expectedRevision = 1, decision = "signed-off", reason = "Reviewed.", expectedDraftId = draft.DraftId, expectedReviewBasisFingerprint = draft.Fingerprint };
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, LegalPath, stale, legal.Cookie, legal.Csrf)).StatusCode);
        var blocked = new { expectedRevision = 2, decision = "signed-off", reason = "Reviewed.", expectedDraftId = draft.DraftId, expectedReviewBasisFingerprint = draft.Fingerprint };
        using (var response = await PostAsync(h.Client, LegalPath, blocked, legal.Cookie, legal.Csrf))
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("source_unavailable", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
        Assert.Equal(before, Snapshot(h, "case-001"));

        Assert.Equal(SourceModeOutcome.Recorded, modes.Set(scope, "presenter", "available", 2, "contracts", "available").Outcome);
        h.Seed("case-001", Draft("DRAFT-1", NoticeDraftStatus.Current) with { Body = "Updated synthetic notice body." });
        before = Snapshot(h, "case-001");
        var changed = new { expectedRevision = 3, decision = "signed-off", reason = "Reviewed.", expectedDraftId = draft.DraftId, expectedReviewBasisFingerprint = draft.Fingerprint };
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, LegalPath, changed, legal.Cookie, legal.Csrf)).StatusCode);
        Assert.Equal(before, Snapshot(h, "case-001"));

        var current = await CurrentDraftAsync(h.Client, legal.Cookie);
        var accepted = new { expectedRevision = 3, decision = "signed-off", reason = "Reviewed.", expectedDraftId = current.DraftId, expectedReviewBasisFingerprint = current.Fingerprint };
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(h.Client, LegalPath, accepted, legal.Cookie, legal.Csrf)).StatusCode);
        using (var detail = JsonDocument.Parse(State(h, "case-001").Audit[^1].Detail))
        {
            Assert.Equal(store.Read(scope).Basis[^1].BasisDigest, detail.RootElement.GetProperty("BasisDigest").GetString());
            Assert.Equal(current.Fingerprint, detail.RootElement.GetProperty("ReviewBasisFingerprint").GetString());
        }
        var rejected = new { expectedRevision = 4, decision = "rejected", reason = "Review again.", expectedDraftId = current.DraftId, expectedReviewBasisFingerprint = current.Fingerprint };
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(h.Client, LegalPath, rejected, legal.Cookie, legal.Csrf)).StatusCode);
        Assert.Equal(0, h.Sender.Calls);
    }

    [Fact]
    public async Task Reserve_approval_requires_current_ready_calculation_and_preserves_return()
    {
        await using var h = new Harness().Seed("case-001", Draft("DRAFT-1", NoticeDraftStatus.Current));
        var fin = await SignInAsync(h.Client, "fin-1");
        var fingerprint = await ReserveFingerprintAsync(h.Client, fin.Cookie);
        var store = h.Factory.Services.GetRequiredService<ICaseStateStore>();
        var scope = store.AuthorizeCase("case-001", Owner);
        var modes = h.Factory.Services.GetRequiredService<SourceModeStore>();
        Assert.Equal(SourceModeOutcome.Recorded, modes.Set(scope, "presenter", "finance-offline", 1, "finance", "unavailable").Outcome);
        var before = Snapshot(h, "case-001");
        var blocked = new { expectedRevision = 2, decision = "approve", reason = "Reviewed.", expectedReviewBasisFingerprint = fingerprint };
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, ReservePath, blocked, fin.Cookie, fin.Csrf)).StatusCode);
        Assert.Equal(before, Snapshot(h, "case-001"));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(h.Client, ReservePath,
            new { expectedRevision = 2, decision = "return", reason = "Source unavailable." }, fin.Cookie, fin.Csrf)).StatusCode);
        Assert.Equal(SourceModeOutcome.Recorded, modes.Set(scope, "presenter", "finance-online", 3, "finance", "available").Outcome);

        var state = store.Read(scope);
        store.Commit(scope, state.Revision, new CaseCommit(CaseStateStore.CreateBasisVersion(2, BasisContent("99.5"), state.Basis[^1].BasisDigest),
            null, "presenter", "source-basis.gathered", "Updated synthetic rate."));
        before = Snapshot(h, "case-001");
        var changed = new { expectedRevision = before.Revision, decision = "approve", reason = "Reviewed.", expectedReviewBasisFingerprint = fingerprint };
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, ReservePath, changed, fin.Cookie, fin.Csrf)).StatusCode);
        Assert.Equal(before, Snapshot(h, "case-001"));
        var current = await ReserveFingerprintAsync(h.Client, fin.Cookie);
        Assert.NotEqual(fingerprint, current);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(h.Client, ReservePath,
            new { expectedRevision = before.Revision, decision = "approve", reason = "Reviewed.", expectedReviewBasisFingerprint = current }, fin.Cookie, fin.Csrf)).StatusCode);
        using (var detail = JsonDocument.Parse(store.Read(scope).Audit[^1].Detail))
        {
            Assert.Equal(store.Read(scope).Basis[^1].BasisDigest, detail.RootElement.GetProperty("basisDigest").GetString());
            Assert.Equal(current, detail.RootElement.GetProperty("reviewBasisFingerprint").GetString());
        }

        state = store.Read(scope);
        store.Commit(scope, state.Revision, new CaseCommit(CaseStateStore.CreateBasisVersion(3, BasisContent(includeFinance: false), state.Basis[^1].BasisDigest),
            null, "presenter", "source-basis.gathered", "Missing rate."));
        before = Snapshot(h, "case-001");
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, ReservePath,
            new { expectedRevision = before.Revision, decision = "approve", reason = "Reviewed.", expectedReviewBasisFingerprint = current }, fin.Cookie, fin.Csrf)).StatusCode);
        Assert.Equal(before, Snapshot(h, "case-001"));
    }

    [Fact]
    public async Task Reserve_approval_refuses_changed_fixture_inputs_without_a_revision_change()
    {
        await using var h = new Harness();
        var fin = await SignInAsync(h.Client, "fin-1");
        var store = h.Factory.Services.GetRequiredService<ICaseStateStore>();
        var scope = store.AuthorizeCase("case-001", Owner);
        var state = store.Read(scope);
        store.Commit(scope, state.Revision, new CaseCommit(CaseStateStore.CreateBasisVersion(2, "Synthetic fixture basis.", state.Basis[^1].BasisDigest),
            null, "presenter", "basis.updated", "Fixture basis."));
        var inputs = h.Factory.Services.GetRequiredService<FinanceInputStore>();
        var usage = new UsageReport("USE", "2026-09", [new UsageEntry("FH", 4m)]);
        var rates = new RateReport("RATE", "2026-09", [new RateEntry("FH", "2026-09", 12.345m)]);
        inputs.Set("case-001", new FinanceInputs(usage, rates, null, []));
        var fingerprint = await ReserveFingerprintAsync(h.Client, fin.Cookie);
        var before = Snapshot(h, "case-001");

        inputs.Set("case-001", new FinanceInputs(usage, rates with { Entries = [new RateEntry("FH", "2026-09", 99m)] }, null, []));
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, ReservePath,
            new { expectedRevision = before.Revision, decision = "approve", reason = "Reviewed.", expectedReviewBasisFingerprint = fingerprint }, fin.Cookie, fin.Csrf)).StatusCode);
        Assert.Equal(before, Snapshot(h, "case-001"));

        inputs.Set("case-001", new FinanceInputs(usage with { ReportedTotal = 1m }, rates, null, []));
        var discrepant = await ReserveFingerprintAsync(h.Client, fin.Cookie);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(h.Client, ReservePath,
            new { expectedRevision = before.Revision, decision = "approve", reason = "Reviewed.", expectedReviewBasisFingerprint = discrepant }, fin.Cookie, fin.Csrf)).StatusCode);
        Assert.Equal(before, Snapshot(h, "case-001"));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(h.Client, ReservePath,
            new { expectedRevision = before.Revision, decision = "return", reason = "Resolve discrepancy." }, fin.Cookie, fin.Csrf)).StatusCode);
    }
}
