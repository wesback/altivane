using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Finance;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Reviews;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Tests;

/// <summary>
/// The production-host release gate requires current reviewer decisions and never treats seeded examples as approvals.
/// </summary>
public sealed class ReleaseEndpointsTests : IAsyncDisposable
{
    private const string Passcode = "test-passcode";
    private const string ReleasePath = "/api/cases/cp-case-a/release";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"release-{Guid.NewGuid():N}.json");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ReleaseEndpointsTests()
    {
        var path = _path;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Demo:Passcode"] = Passcode,
                ["CaseState:Path"] = path,
                ["Demo:SeedCases"] = "true",
                ["Demo:SeedJourney"] = "true",
            })));
        _client = _factory.CreateClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        File.Delete(_path);
    }

    private async Task<(string Cookie, string Csrf)> SignInAsync(string userId)
    {
        using var response = await _client.PostAsJsonAsync("/api/auth/sign-in", new { userId, passcode = Passcode });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (cookie, json.RootElement.GetProperty("csrfToken").GetString()!);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, (string Cookie, string Csrf)? session, bool csrf = true)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (session is { } s)
        {
            request.Headers.Add("Cookie", s.Cookie);
            if (csrf) request.Headers.Add("X-CSRF-Token", s.Csrf);
        }
        return await _client.SendAsync(request);
    }

    private CaseState State(string caseId)
    {
        var store = _factory.Services.GetRequiredService<ICaseStateStore>();
        return store.Read(store.AuthorizeCase(caseId, "presenter"));
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task Shipped_source_basis_requires_distinct_reviewers_before_simulated_release(string agentDecision)
    {
        const string caseId = "cp-case-a";
        var presenter = await SignInAsync("presenter");
        var reviewer = await SignInAsync("reviewer");
        var finance = await SignInAsync("fin-1");
        var legal = await SignInAsync("legal-1");
        var seeded = State(caseId);
        var pins = EvidenceIntake.ReadSourceBasisPins(seeded.Basis[^1].Content);
        Assert.Contains(pins, pin => pin.RecordId == "tech-cp-a-utilization-reference-month");
        Assert.Contains(pins, pin => pin.RecordId == "fin-cp-a-reserve-hour-reference");
        Assert.Contains(pins, pin => pin.RecordId == "fin-cp-a-reserve-cycle-reference");
        Assert.Contains(pins, pin => pin.RecordId == "con-cp-a-return-notice-001");

        using var runStarted = await SendAsync(HttpMethod.Post, $"/api/cases/{caseId}/agent-runs", new { }, presenter);
        Assert.Equal(HttpStatusCode.OK, runStarted.StatusCode);
        using var latestRun = await SendAsync(HttpMethod.Get, $"/api/cases/{caseId}/agent-runs/latest", null, presenter);
        var agentRun = await JsonAsync(latestRun);
        var pendingDrafts = agentRun.GetProperty("actions").EnumerateArray()
            .Where(action => action.GetProperty("status").GetString() == "pending-approval").ToArray();
        Assert.NotEmpty(pendingDrafts);
        foreach (var agentDraft in pendingDrafts)
        {
            Assert.Equal("legal-reviewer", agentDraft.GetProperty("approvalRole").GetString());
            using var draftDecision = await SendAsync(HttpMethod.Post,
                $"/api/cases/{caseId}/agent-actions/{agentDraft.GetProperty("id").GetString()}/decisions",
                new { decision = agentDecision, reason = "Reviewed the agent draft.",
                    evidenceHash = agentDraft.GetProperty("evidenceHash").GetString(), runId = agentRun.GetProperty("runId").GetString() }, legal);
            Assert.Equal(HttpStatusCode.OK, draftDecision.StatusCode);
        }
        using var completedRun = await SendAsync(HttpMethod.Get, $"/api/cases/{caseId}/agent-runs/latest", null, presenter);
        var completion = (await JsonAsync(completedRun)).GetProperty("steps").EnumerateArray()
            .Single(step => step.GetProperty("kind").GetString() == "approval-complete");
        Assert.Contains("aircraft release remain separate", completion.GetProperty("summary").GetString());
        Assert.Equal(seeded, State(caseId));

        using var blockedRelease = await SendAsync(HttpMethod.Post, ReleasePath,
            new { expectedRevision = seeded.Revision, note = "Synthetic handover." }, presenter);
        Assert.Equal(HttpStatusCode.Conflict, blockedRelease.StatusCode);
        Assert.Equal(3, (await JsonAsync(blockedRelease)).GetProperty("blockers").GetArrayLength());
        Assert.Equal(seeded, State(caseId));

        var historical = State("case-001");
        using var staleReserve = await SendAsync(HttpMethod.Get, "/api/cases/case-001/reserve", null, finance);
        var staleDraft = await JsonAsync(staleReserve);
        Assert.Equal((int)ReserveDraftStatus.Blocked, staleDraft.GetProperty("status").GetInt32());
        Assert.Contains(staleDraft.GetProperty("blockers").EnumerateArray(),
            blocker => blocker.GetProperty("code").GetString() == "source_stale");
        using var staleApproval = await SendAsync(HttpMethod.Post, "/api/cases/case-001/reserve/decisions",
            new { expectedRevision = historical.Revision, decision = "approve", reason = "Review stale data.",
                expectedReviewBasisFingerprint = staleDraft.GetProperty("reviewBasisFingerprint").GetString() }, finance);
        Assert.Equal(HttpStatusCode.Conflict, staleApproval.StatusCode);
        Assert.Equal(historical, State("case-001"));

        using var technical = await SendAsync(HttpMethod.Post, $"/api/cases/{caseId}/technical-reviews",
            new { expectedRevision = seeded.Revision, expectedBasisVersion = seeded.Basis[^1].Version,
                decision = "accept", reason = "Reviewed the synthetic source basis." }, reviewer);
        Assert.Equal(HttpStatusCode.OK, technical.StatusCode);
        var revision = State(caseId).Revision;

        using var reserve = await SendAsync(HttpMethod.Get, $"/api/cases/{caseId}/reserve", null, finance);
        var worksheet = await JsonAsync(reserve);
        Assert.Equal((int)ReserveDraftStatus.ReadyForReview, worksheet.GetProperty("status").GetInt32());
        Assert.Equal(55699.34m, worksheet.GetProperty("payableTotal").GetDecimal());
        Assert.Equal(6699.34m, worksheet.GetProperty("financeTotal").GetDecimal());
        var cycleLine = worksheet.GetProperty("lines").EnumerateArray().Single(line => line.GetProperty("unit").GetString() == "cycle");
        Assert.Equal("13.245", cycleLine.GetProperty("unitRateExact").GetString());
        Assert.Equal("USD", cycleLine.GetProperty("currency").GetString());
        Assert.Equal(1099.34m, cycleLine.GetProperty("amount").GetDecimal());
        using var approval = await SendAsync(HttpMethod.Post, $"/api/cases/{caseId}/reserve/decisions",
            new { expectedRevision = revision, decision = "approve", reason = "Reviewed the reserve calculation.",
                expectedReviewBasisFingerprint = worksheet.GetProperty("reviewBasisFingerprint").GetString() }, finance);
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        Assert.False((await JsonAsync(approval)).GetProperty("invoiceIssued").GetBoolean());
        revision = State(caseId).Revision;

        using var obligations = await SendAsync(HttpMethod.Get, $"/api/cases/{caseId}/obligations", null, legal);
        var evaluation = await JsonAsync(obligations);
        Assert.Equal(2, evaluation.GetProperty("state").GetInt32());
        var draft = evaluation.GetProperty("drafts").EnumerateArray().Single();
        Assert.Contains("missing REQ-1", draft.GetProperty("body").GetString());
        Assert.Equal("con-cp-a-return-notice-001", draft.GetProperty("citation").GetProperty("recordId").GetString());
        using var signOff = await SendAsync(HttpMethod.Post, $"/api/cases/{caseId}/obligations/OBL-1/decisions",
            new { expectedRevision = revision, decision = "signed-off", reason = "Reviewed the missing-item draft.",
                expectedDraftId = draft.GetProperty("id").GetString(),
                expectedReviewBasisFingerprint = evaluation.GetProperty("reviewBasisFingerprint").GetString() }, legal);
        Assert.Equal(HttpStatusCode.OK, signOff.StatusCode);
        Assert.False((await JsonAsync(signOff)).GetProperty("noticeSent").GetBoolean());
        revision = State(caseId).Revision;

        using var released = await SendAsync(HttpMethod.Post, ReleasePath,
            new { expectedRevision = revision, note = "Handover recorded." }, presenter);
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        Assert.False((await JsonAsync(released)).TryGetProperty("simulated", out _));
        var audit = State(caseId).Audit;
        Assert.Equal("reviewer", audit.Last(item => item.Action == TechnicalReviewPolicy.DecisionAction).Actor);
        Assert.Equal("fin-1", audit.Last(item => item.Action == FinanceEndpoints.ReserveDecisionAction).Actor);
        Assert.Equal("legal-1", audit.Last(item => item.Action == FinanceEndpoints.LegalDecisionAction).Actor);
        Assert.Equal("presenter", audit.Last(item => item.Action == "aircraft.released").Actor);
    }

    [Fact]
    public async Task Presenter_releases_the_aircraft_only_after_legal_sign_off()
    {
        var presenter = await SignInAsync("presenter");
        var reviewer = await SignInAsync("reviewer");
        var finance = await SignInAsync("fin-1");
        var legal = await SignInAsync("legal-1");
        var seededRevision = State("cp-case-a").Revision;

        using var blocked = await SendAsync(HttpMethod.Post, ReleasePath, new { expectedRevision = seededRevision, note = "Ready." }, presenter);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal<string?>(["technical_review_not_accepted", "reserve_not_approved", "obligations_not_signed_off"],
            (await JsonAsync(blocked)).GetProperty("blockers").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(seededRevision, State("cp-case-a").Revision);

        const string caseId = "cp-case-a";
        const string releasePath = ReleasePath;
        CurrentReleaseFixture.Prepare(_factory.Services, caseId, decideTechnical: false);
        var state = State(caseId);
        var revision = state.Revision;
        using var technical = await SendAsync(HttpMethod.Post, $"/api/cases/{caseId}/technical-reviews",
            new { expectedRevision = revision, expectedBasisVersion = state.Basis[^1].Version, decision = "accept", reason = "Reviewed source basis." }, reviewer);
        Assert.Equal(HttpStatusCode.OK, technical.StatusCode);
        revision++;

        using var reserve = await SendAsync(HttpMethod.Get, $"/api/cases/{caseId}/reserve", null, finance);
        Assert.Equal(HttpStatusCode.OK, reserve.StatusCode);
        var worksheet = await JsonAsync(reserve);
        Assert.True(worksheet.GetProperty("status").GetInt32() == 2, worksheet.ToString());
        using var approved = await SendAsync(HttpMethod.Post, $"/api/cases/{caseId}/reserve/decisions",
            new { expectedRevision = revision, decision = "approve", reason = "Reviewed reserve.",
                expectedReviewBasisFingerprint = worksheet.GetProperty("reviewBasisFingerprint").GetString() }, finance);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        revision++;

        using var obligations = await SendAsync(HttpMethod.Get, $"/api/cases/{caseId}/obligations", null, legal);
        Assert.Equal(HttpStatusCode.OK, obligations.StatusCode);
        var evaluation = await JsonAsync(obligations);
        var draft = evaluation.GetProperty("drafts").EnumerateArray().Single();
        Assert.Equal(0, draft.GetProperty("status").GetInt32());
        Assert.Equal("OBL-1", draft.GetProperty("obligationId").GetString());
        using var signOff = await SendAsync(HttpMethod.Post, $"/api/cases/{caseId}/obligations/OBL-1/decisions",
            new { expectedRevision = revision, decision = "signed-off", reason = "Reviewed the missing-item notice.",
                expectedDraftId = draft.GetProperty("id").GetString(),
                expectedReviewBasisFingerprint = evaluation.GetProperty("reviewBasisFingerprint").GetString() }, legal);
        Assert.Equal(HttpStatusCode.OK, signOff.StatusCode);
        revision++;

        using var released = await SendAsync(HttpMethod.Post, releasePath, new { expectedRevision = revision, note = "  Handed over to the next lessee.  " }, presenter);
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        var body = await JsonAsync(released);
        Assert.Equal("released", body.GetProperty("decision").GetString());
        Assert.False(body.TryGetProperty("simulated", out _));
        Assert.Equal(revision + 1, body.GetProperty("revision").GetInt64());

        var last = State(caseId).Audit[^1];
        Assert.Equal("aircraft.released", last.Action);
        Assert.Equal("presenter", last.Actor);
        Assert.Equal("""{"decision":"released","note":"Handed over to the next lessee."}""", last.Detail);

        // A second release is refused and leaves the case unchanged.
        using var again = await SendAsync(HttpMethod.Post, releasePath, new { expectedRevision = revision + 1, note = "Again." }, presenter);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("Aircraft is already released.", (await JsonAsync(again)).GetProperty("error").GetString());
        Assert.Equal(revision + 1, State(caseId).Revision);
    }

    [Fact]
    public async Task Release_rejects_missing_session_role_csrf_note_scope_and_stale_revision()
    {
        var presenter = await SignInAsync("presenter");
        var legal = await SignInAsync("legal-1");
        var revision = State("cp-case-a").Revision;
        var valid = new { expectedRevision = revision, note = "Ready." };

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(HttpMethod.Post, ReleasePath, valid, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, ReleasePath, valid, presenter, csrf: false)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, ReleasePath, valid, legal)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Post, "/api/cases/case-003/release", valid, presenter)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, ReleasePath, new { expectedRevision = revision, note = "   " }, presenter)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, ReleasePath, new { expectedRevision = revision, note = new string('x', 2001) }, presenter)).StatusCode);
        using var stale = await SendAsync(HttpMethod.Post, ReleasePath, new { expectedRevision = revision - 1, note = "Ready." }, presenter);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("Case revision is stale.", (await JsonAsync(stale)).GetProperty("error").GetString());

        // Case B's earlier technical decision was seeded, so all three gates remain blocked.
        using var caseB = await SendAsync(HttpMethod.Post, "/api/cases/cp-case-b/release",
            new { expectedRevision = State("cp-case-b").Revision, note = "Ready." }, presenter);
        Assert.Equal(HttpStatusCode.Conflict, caseB.StatusCode);
        Assert.Equal<string?>(["technical_review_not_accepted", "reserve_not_approved", "obligations_not_signed_off"],
            (await JsonAsync(caseB)).GetProperty("blockers").EnumerateArray().Select(e => e.GetString()));

        Assert.Equal(revision, State("cp-case-a").Revision);
        Assert.DoesNotContain(State("cp-case-a").Audit, item => item.Action == "aircraft.released");
    }

    [Fact]
    public async Task Release_rechecks_changed_inputs_and_superseded_basis_without_mutation()
    {
        CurrentReleaseFixture.Prepare(_factory.Services, "cp-case-a");
        CurrentReleaseFixture.Approve(_factory.Services, "cp-case-a");
        var presenter = await SignInAsync("presenter");
        var inputs = _factory.Services.GetRequiredService<FinanceInputStore>();
        var original = inputs.Find("cp-case-a")!;
        var before = State("cp-case-a");
        inputs.Set("cp-case-a", original with { Obligation = original.Obligation! with { DueUtc = original.Obligation.DueUtc.AddDays(1) } });
        using var changed = await SendAsync(HttpMethod.Post, ReleasePath, new { expectedRevision = before.Revision, note = "Ready." }, presenter);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal<string?>(["obligations_not_signed_off"], (await JsonAsync(changed)).GetProperty("blockers").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(before, State("cp-case-a"));

        inputs.Set("cp-case-a", original);
        var store = _factory.Services.GetRequiredService<ICaseStateStore>();
        var scope = store.AuthorizeCase("cp-case-a", "presenter");
        var basis = before.Basis[^1];
        store.Commit(scope, before.Revision, new CaseCommit(
            CaseStateStore.CreateBasisVersion(basis.Version + 1, basis.Content, basis.BasisDigest), null,
            "presenter", "source-basis.gathered", "Superseded synthetic basis."));
        before = State("cp-case-a");
        using var stale = await SendAsync(HttpMethod.Post, ReleasePath, new { expectedRevision = before.Revision, note = "Ready." }, presenter);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal<string?>(["technical_review_not_accepted", "reserve_not_approved", "obligations_not_signed_off"],
            (await JsonAsync(stale)).GetProperty("blockers").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(before, State("cp-case-a"));
    }

    [Fact]
    public async Task Release_readiness_is_scoped_read_only_and_matches_current_decisions()
    {
        using var unauthenticated = await SendAsync(HttpMethod.Get, "/api/cases/cp-case-a/release-readiness", null, null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        var presenter = await SignInAsync("presenter");
        var reviewer = await SignInAsync("reviewer");
        using var outsideScope = await SendAsync(HttpMethod.Get, "/api/cases/case-002/release-readiness", null, reviewer);
        Assert.Equal(HttpStatusCode.NotFound, outsideScope.StatusCode);
        var before = State("cp-case-a");
        using var seeded = await SendAsync(HttpMethod.Get, "/api/cases/cp-case-a/release-readiness", null, presenter);
        var blocked = await JsonAsync(seeded);
        Assert.Equal(before.Revision, blocked.GetProperty("caseRevision").GetInt64());
        Assert.Equal(3, blocked.GetProperty("blockers").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, blocked.GetProperty("decisions").GetProperty("technical").ValueKind);
        Assert.Equal(before, State("cp-case-a"));

        CurrentReleaseFixture.Prepare(_factory.Services, "cp-case-a");
        CurrentReleaseFixture.Approve(_factory.Services, "cp-case-a");
        before = State("cp-case-a");
        using var current = await SendAsync(HttpMethod.Get, "/api/cases/cp-case-a/release-readiness", null, presenter);
        var ready = await JsonAsync(current);
        Assert.Equal(before.Revision, ready.GetProperty("caseRevision").GetInt64());
        Assert.Equal(("accept", "approve", "signed-off"),
            (ready.GetProperty("decisions").GetProperty("technical").GetString(),
             ready.GetProperty("decisions").GetProperty("finance").GetString(),
             ready.GetProperty("decisions").GetProperty("legal").GetString()));
        Assert.Empty(ready.GetProperty("blockers").EnumerateArray());
        Assert.Equal(before, State("cp-case-a"));
    }
}
