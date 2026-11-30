using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Evidence;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.Persistence;
using AirlineDemo.Api.Projection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Tests;

public sealed class DemoCaseSeederTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "demo-case-seeder-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private string PathFor(string name = "cases.json") => Path.Combine(_dir, name);

    private static IConfiguration Configuration(string? value)
    {
        var values = new Dictionary<string, string?>();
        if (value is not null) values["Demo:SeedCases"] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public async Task Seeded_hangar_cases_have_distinct_truthful_histories_and_preserve_existing_work()
    {
        var config = new Dictionary<string, string?>
        {
            ["Demo:SeedCases"] = "true", ["Demo:SeedJourney"] = "true",
            ["Persistence:CaseStateProvider"] = "File", ["CaseState:Path"] = PathFor("hangar-demo.json"),
        };
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(config)));
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<ICaseStateStore>();
        var packages = factory.Services.GetRequiredService<EvidencePackageStore>();
        var session = factory.Services.GetRequiredService<DemoSessionStore>()
            .Create(new DemoUser("reader", "Reader", "technical-reviewer", ["cp-case-a", "cp-case-b", "cp-case-c"]));
        client.DefaultRequestHeaders.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");

        foreach (var (caseId, expected, finance, acceptance) in new[]
        {
            ("cp-case-a", "signed life-limited-parts history is absent", (string?)null, (string?)null),
            ("cp-case-b", "ENG-CP-B-001 and ENG-CP-B-009", (string?)null, (string?)null),
            ("cp-case-c", "closed landing-gear work card", (string?)null, (string?)null),
        })
        {
            using var response = await client.GetAsync($"/api/v1/cases/{caseId}/scene", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var scene = await response.Content.ReadFromJsonAsync<SceneEnvelope>(TestContext.Current.CancellationToken);
            Assert.NotNull(scene);
            Assert.True(CasePackSceneProjection.Validate(scene));
            Assert.Equal(finance, scene.Case.Status.Finance);
            Assert.Equal(acceptance, scene.Case.Status.Acceptance);
            Assert.All(scene.History, item => Assert.Equal("Rules-based", item.CapabilityLabel));
            Assert.Contains(scene.History, item => item.Summary.Contains(expected, StringComparison.Ordinal));
            if (caseId == "cp-case-a")
            {
                Assert.Contains(scene.History, item => item.EventType == "technical-review-decided");
                Assert.Contains(scene.History, item => item.EventType == "reserve-decided");
            }
            if (caseId == "cp-case-c")
            {
                Assert.Empty(scene.Evidence);
                Assert.All(scene.DocumentRefs, reference => Assert.False(reference.UsableAsEvidence));
                Assert.Contains(scene.History, item => item.EventType == "processing-blocked");
            }
            else
            {
                Assert.NotEmpty(scene.Evidence);
                Assert.All(scene.DocumentRefs, reference => Assert.True(reference.UsableAsEvidence));
            }
        }

        var scope = store.AuthorizeCase("cp-case-a", "presenter");
        var before = store.Read(scope);
        store.Commit(scope, before.Revision, new CaseCommit(null, null, "presenter", "rehearsal-note", "Keep this user work."));
        var expectedState = JsonSerializer.Serialize(store.Read(scope));
        DemoJourneySeeder.Seed(new ConfigurationBuilder().AddInMemoryCollection(config).Build(), store, packages);
        Assert.Equal(expectedState, JsonSerializer.Serialize(store.Read(scope)));
    }

    [Fact]
    public async Task Seeded_blocked_scenario_allows_only_presenter_reset_and_retains_prior_history()
    {
        var config = new Dictionary<string, string?>
        {
            ["Demo:SeedCases"] = "true", ["Demo:SeedJourney"] = "true",
            ["Persistence:CaseStateProvider"] = "File", ["CaseState:Path"] = PathFor("blocked-demo.json"),
        };
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(config)));
        using var client = factory.CreateClient();
        var sessions = factory.Services.GetRequiredService<DemoSessionStore>();
        var presenter = sessions.Create(new DemoUser("presenter", "Presenter", "presenter", ["cp-case-c"]));
        client.DefaultRequestHeaders.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={presenter.Id}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", presenter.CsrfToken);
        var before = await client.GetFromJsonAsync<SceneEnvelope>("/api/v1/cases/cp-case-c/scene", TestContext.Current.CancellationToken);
        Assert.NotNull(before);
        Assert.True(before.CanResetBlockedVariant);
        Assert.Contains("resetBlockedVariant", before.AllowedActions);
        using var reset = await client.PostAsJsonAsync("/api/v1/cases/cp-case-c/reset-blocked-variant",
            new { contractVersion = 1, commandId = "demo-reset-1", expectedRevision = before.Case.CaseRevision, variant = "blocked" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        var after = await client.GetFromJsonAsync<SceneEnvelope>("/api/v1/cases/cp-case-c/scene", TestContext.Current.CancellationToken);
        Assert.NotNull(after);
        Assert.NotEqual(before.Case.CurrentRunId, after.Case.CurrentRunId);
        Assert.All(after.History, item => Assert.Equal("basis-v1", item.BasisId));
        Assert.True(after.CanResetBlockedVariant);
        Assert.True(after.OlderHistoryAvailable);
        Assert.Empty(after.Evidence);
        Assert.All(after.DocumentRefs, reference => Assert.False(reference.UsableAsEvidence));

        var reviewer = sessions.Create(new DemoUser("reviewer", "Reviewer", "technical-reviewer", ["cp-case-c"]));
        client.DefaultRequestHeaders.Remove("Cookie");
        client.DefaultRequestHeaders.Remove("X-CSRF-Token");
        client.DefaultRequestHeaders.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={reviewer.Id}");
        client.DefaultRequestHeaders.Add("X-CSRF-Token", reviewer.CsrfToken);
        var reviewerScene = await client.GetFromJsonAsync<SceneEnvelope>("/api/v1/cases/cp-case-c/scene", TestContext.Current.CancellationToken);
        Assert.NotNull(reviewerScene);
        Assert.False(reviewerScene.CanResetBlockedVariant);
        using var denied = await client.PostAsJsonAsync("/api/v1/cases/cp-case-c/reset-blocked-variant",
            new { contractVersion = 1, commandId = "demo-reset-denied", expectedRevision = after.Case.CaseRevision, variant = "blocked" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Demo_host_pins_the_separate_source_case_without_inventing_decisions_or_rewriting_history()
    {
        var config = new Dictionary<string, string?>
        {
            ["Demo:SeedCases"] = "true", ["Demo:SeedJourney"] = "true",
            ["Persistence:CaseStateProvider"] = "File", ["CaseState:Path"] = PathFor("source-demo.json"),
        };
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(config)));
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<ICaseStateStore>();
        var scope = store.AuthorizeCase("case-001", "presenter");
        var state = store.Read(scope);
        Assert.Equal(1, state.Revision);
        Assert.Equal("source-basis.gathered", Assert.Single(state.Audit).Action);
        Assert.Equal("demo-source-seeder", state.Audit[0].Actor);
        Assert.Empty(state.Assessments ?? []);
        var session = factory.Services.GetRequiredService<DemoSessionStore>()
            .Create(new DemoUser("reader", "Reader", "presenter", ["case-001"]));
        client.DefaultRequestHeaders.Add("Cookie", $"{DemoAuthEndpoints.CookieName}={session.Id}");
        using var response = await client.GetAsync("/api/v1/cases/case-001/compliance-evidence", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["Cape Town", "EASA", "EU sanctions", "GDPR", "IFRS 16", "UK sanctions", "US sanctions"],
            body.RootElement.GetProperty("regimes").EnumerateArray().Select(r => r.GetProperty("regime").GetString()).ToArray());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("basisDecision").ValueKind);
        Assert.All(body.RootElement.GetProperty("regimes").EnumerateArray().SelectMany(r => r.GetProperty("requirements").EnumerateArray()),
            r => Assert.Equal("needs_review", r.GetProperty("status").GetString()));
        var before = JsonSerializer.Serialize(state);
        var calls = 0;
        await DemoJourneySeeder.SeedSourceEvidenceAsync(new ConfigurationBuilder().AddInMemoryCollection(config).Build(),
            store, _ => { calls++; throw new InvalidOperationException(); });
        Assert.Equal(0, calls);
        Assert.Equal(before, JsonSerializer.Serialize(store.Read(scope)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Source_demo_disabled_or_unowned_case_never_gathers_records(bool enabled, bool owned)
    {
        var store = new CaseStateStore(PathFor());
        if (owned) store.CreateCase("case-001", "presenter");
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Demo:SeedJourney"] = enabled.ToString() }).Build();
        var calls = 0;
        await DemoJourneySeeder.SeedSourceEvidenceAsync(config, store,
            _ => { calls++; throw new InvalidOperationException(); });
        Assert.Equal(0, calls);
        if (owned) Assert.Equal(0, store.Read(store.AuthorizeCase("case-001", "presenter")).Revision);
    }

    [Fact]
    public async Task Source_demo_concurrent_commit_wins_without_rewriting_pins_or_audit()
    {
        var store = new CaseStateStore(PathFor());
        var scope = store.CreateCase("case-001", "presenter");
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Demo:SeedJourney"] = "true" }).Build();
        CaseState? winner = null;
        await DemoJourneySeeder.SeedSourceEvidenceAsync(config, store, _ =>
        {
            winner = store.Commit(scope, 0, new CaseCommit(CaseStateStore.CreateBasisVersion(1, "intervening evidence", ""),
                null, "presenter", "submit-evidence", "Intervening submission")).State;
            return Task.FromResult(new GatheredSourceBasis([], "source snapshot that must not be stored"));
        });
        Assert.Equal(JsonSerializer.Serialize(winner), JsonSerializer.Serialize(store.Read(scope)));
    }

    [Fact]
    public void Seeds_the_five_demo_cases_owned_by_presenter_when_enabled()
    {
        var inner = new CaseStateStore(PathFor());
        var store = new RecordingStore(inner);
        DemoCaseSeeder.Seed(Configuration("true"), store);

        Assert.Equal(["case-001", "case-002", "cp-case-a", "cp-case-b", "cp-case-c"], store.CreatedCaseIds);
        Assert.Equal("presenter", store.OwnerOf("case-001"));
        Assert.Equal("presenter", store.OwnerOf("case-002"));
        Assert.Equal("presenter", store.OwnerOf("cp-case-a"));
        Assert.Equal("presenter", store.OwnerOf("cp-case-b"));
        Assert.Equal("presenter", store.OwnerOf("cp-case-c"));
        Assert.Null(store.OwnerOf("case-003"));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("yes", false)]
    [InlineData("1", false)]
    [InlineData("", false)]
    public void Seeding_runs_only_when_the_setting_parses_as_true(string? value, bool created)
    {
        var store = new CaseStateStore(PathFor());
        DemoCaseSeeder.Seed(Configuration(value), store);
        Assert.Equal(created ? "presenter" : null, store.OwnerOf("case-001"));
        if (!created) Assert.Null(store.OwnerOf("cp-case-a"));
    }

    [Fact]
    public void Seeding_leaves_existing_and_race_created_cases_unchanged()
    {
        var path = PathFor();
        var inner = new CaseStateStore(path);
        var existingScope = inner.CreateCase("case-001", "original-owner");
        var basis = CaseStateStore.CreateBasisVersion(1, "existing basis", string.Empty);
        inner.Commit(existingScope, 0, new CaseCommit(basis, "existing-receipt", "reviewer", "submit", "existing audit"));

        var existingBefore = inner.Read(existingScope);
        var race = new RaceCreatingStore(inner, "cp-case-a", "race-owner", "race basis");
        DemoCaseSeeder.Seed(Configuration("true"), race);

        var raceScope = inner.AuthorizeCase("cp-case-a", "race-owner");
        var raceBefore = race.RaceStateBeforeDuplicate ?? throw new InvalidOperationException("Race case state was not captured.");
        DemoCaseSeeder.Seed(Configuration("true"), race);

        var existingAfter = inner.Read(inner.AuthorizeCase("case-001", "original-owner"));
        Assert.Equal(existingBefore.Owner, existingAfter.Owner);
        Assert.Equal(existingBefore.Revision, existingAfter.Revision);
        Assert.Equal(existingBefore.Basis, existingAfter.Basis);
        Assert.Equal(existingBefore.ReceiptIds, existingAfter.ReceiptIds);
        Assert.Equal(existingBefore.Audit, existingAfter.Audit);
        Assert.Equal(existingBefore.ReceiptFingerprints, existingAfter.ReceiptFingerprints);
        var raceAfter = inner.Read(raceScope);
        Assert.Equal(raceBefore.Owner, raceAfter.Owner);
        Assert.Equal(raceBefore.Revision, raceAfter.Revision);
        Assert.Equal(raceBefore.Basis, raceAfter.Basis);
        Assert.Equal(raceBefore.ReceiptIds, raceAfter.ReceiptIds);
        Assert.Equal(raceBefore.Audit, raceAfter.Audit);
        Assert.Equal(raceBefore.ReceiptFingerprints, raceAfter.ReceiptFingerprints);
        Assert.Equal("race-owner", raceAfter.Owner);
        Assert.Equal(1, raceAfter.Revision);
        Assert.Single(raceAfter.Basis);
        Assert.Equal(["race-receipt"], raceAfter.ReceiptIds);
        Assert.Single(raceAfter.Audit);
        Assert.Equal("presenter", inner.OwnerOf("case-002"));
        Assert.Equal("presenter", inner.OwnerOf("cp-case-b"));
        Assert.Equal("presenter", inner.OwnerOf("cp-case-c"));
    }

    [Fact]
    public void Seeding_creates_empty_cases_without_basis_evidence_or_audit()
    {
        var store = new CaseStateStore(PathFor());
        DemoCaseSeeder.Seed(Configuration("true"), store);

        foreach (var caseId in new[] { "case-001", "case-002", "cp-case-a", "cp-case-b", "cp-case-c" })
        {
            var state = store.Read(store.AuthorizeCase(caseId, "presenter"));
            Assert.Equal(0, state.Revision);
            Assert.Empty(state.Basis);
            Assert.Empty(state.ReceiptIds);
            Assert.Empty(state.Audit);
        }

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Demo:SeedCases"] = "true",
                ["Demo:Passcode"] = "test-passcode",
                ["Persistence:CaseStateProvider"] = "File",
                ["CaseState:Path"] = PathFor("host-cases.json"),
            })));
        var hostStore = factory.Services.GetRequiredService<ICaseStateStore>();
        var packages = factory.Services.GetRequiredService<EvidencePackageStore>();
        foreach (var caseId in new[] { "case-001", "case-002", "cp-case-a", "cp-case-b", "cp-case-c" })
        {
            var state = hostStore.Read(hostStore.AuthorizeCase(caseId, "presenter"));
            Assert.Equal(caseId, state.CaseId);
            Assert.Equal("presenter", state.Owner);
            Assert.Equal(0, state.Revision);
            Assert.Empty(state.Basis);
            Assert.Empty(state.ReceiptIds);
            Assert.Empty(state.Audit);
            Assert.Empty(packages.ListForCase(caseId));
        }
    }

    [Fact]
    public async Task Executive_reads_case_a_through_the_host_when_seeding_is_enabled()
    {
        var passcode = "test-passcode";
        var path = PathFor("executive-cases.json");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Demo:Passcode"] = passcode,
                ["Persistence:CaseStateProvider"] = "File",
                ["CaseState:Path"] = path,
                ["Demo:SeedCases"] = "true",
            })));
        using var client = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;

        using var passcodeResponse = await client.PostAsJsonAsync("/api/auth/passcode", new { passcode }, ct);
        Assert.Equal(HttpStatusCode.NoContent, passcodeResponse.StatusCode);
        using var signIn = await client.PostAsJsonAsync("/api/auth/sign-in", new { userId = "exec-1", passcode }, ct);
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        var sessionCookie = signIn.Headers.GetValues("Set-Cookie")
            .First(cookie => cookie.StartsWith(DemoAuthEndpoints.CookieName + "=", StringComparison.Ordinal))
            .Split(';')[0];

        using var allowedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/cases/cp-case-a");
        allowedRequest.Headers.Add("Cookie", sessionCookie);
        using var allowed = await client.SendAsync(allowedRequest, ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var deniedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/cases/case-001");
        deniedRequest.Headers.Add("Cookie", sessionCookie);
        using var denied = await client.SendAsync(deniedRequest, ct);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    private sealed class RecordingStore(ICaseStateStore inner) : ICaseStateStore
    {
        public List<string> CreatedCaseIds { get; } = [];

        public string? OwnerOf(string caseId) => inner.OwnerOf(caseId);
        public CaseScope AuthorizeCase(string caseId, string owner) => inner.AuthorizeCase(caseId, owner);
        public CaseScope CreateCase(string caseId, string owner)
        {
            CreatedCaseIds.Add(caseId);
            return inner.CreateCase(caseId, owner);
        }
        public CaseState Read(CaseScope scope) => inner.Read(scope);
        public BasisVersion GetBasisVersion(CaseScope scope, int version) => inner.GetBasisVersion(scope, version);
        public IReadOnlyList<AuditEvent> ReadAudit(CaseScope scope) => inner.ReadAudit(scope);
        public CommitResult Commit(CaseScope scope, long expectedRevision, CaseCommit commit) => inner.Commit(scope, expectedRevision, commit);
        public IReadOnlyList<WorkItem> ListWorkItems(CaseScope scope) => inner.ListWorkItems(scope);
        public CommitResult CreateWorkItem(CaseScope scope, long expectedRevision, WorkItemDraft draft, string actor) => inner.CreateWorkItem(scope, expectedRevision, draft, actor);
        public CommitResult ChangeWorkItemState(CaseScope scope, long expectedRevision, string itemId, string state, string actor) => inner.ChangeWorkItemState(scope, expectedRevision, itemId, state, actor);
        public void AppendTrace(CaseScope scope, InvestigationTrace trace) => inner.AppendTrace(scope, trace);
        public InvestigationTrace? FindTrace(CaseScope scope, string caseId, string runId, string investigationId) => inner.FindTrace(scope, caseId, runId, investigationId);
    }

    private sealed class RaceCreatingStore(ICaseStateStore inner, string raceCaseId, string raceOwner, string basisContent) : ICaseStateStore
    {
        public CaseState? RaceStateBeforeDuplicate { get; private set; }

        public string? OwnerOf(string caseId)
        {
            var owner = inner.OwnerOf(caseId);
            if (caseId == raceCaseId && owner is null)
            {
                var scope = inner.CreateCase(raceCaseId, raceOwner);
                var basis = CaseStateStore.CreateBasisVersion(1, basisContent, string.Empty);
                inner.Commit(scope, 0, new CaseCommit(basis, "race-receipt", "race-creator", "seed-race", "race audit"));
                RaceStateBeforeDuplicate = inner.Read(scope);
                return null;
            }
            return owner;
        }

        public CaseScope AuthorizeCase(string caseId, string owner) => inner.AuthorizeCase(caseId, owner);
        public CaseScope CreateCase(string caseId, string owner) => inner.CreateCase(caseId, owner);
        public CaseState Read(CaseScope scope) => inner.Read(scope);
        public BasisVersion GetBasisVersion(CaseScope scope, int version) => inner.GetBasisVersion(scope, version);
        public IReadOnlyList<AuditEvent> ReadAudit(CaseScope scope) => inner.ReadAudit(scope);
        public CommitResult Commit(CaseScope scope, long expectedRevision, CaseCommit commit) => inner.Commit(scope, expectedRevision, commit);
        public IReadOnlyList<WorkItem> ListWorkItems(CaseScope scope) => inner.ListWorkItems(scope);
        public CommitResult CreateWorkItem(CaseScope scope, long expectedRevision, WorkItemDraft draft, string actor) => inner.CreateWorkItem(scope, expectedRevision, draft, actor);
        public CommitResult ChangeWorkItemState(CaseScope scope, long expectedRevision, string itemId, string state, string actor) => inner.ChangeWorkItemState(scope, expectedRevision, itemId, state, actor);
        public void AppendTrace(CaseScope scope, InvestigationTrace trace) => inner.AppendTrace(scope, trace);
        public InvestigationTrace? FindTrace(CaseScope scope, string caseId, string runId, string investigationId) => inner.FindTrace(scope, caseId, runId, investigationId);
    }
}
