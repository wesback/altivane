using System.Net;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Net.Sockets;
using System.Text;
using System.Reflection;
using System.Net.Http.Json;
using System.Text.Json;
using AirlineDemo.Api.Auth;
using AirlineDemo.Api.Dashboard;
using AirlineDemo.Api.Investigation;
using AirlineDemo.Api.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Tests;

[Collection("IsolatedPdfParser")]
public sealed class EvidenceInvestigationTests : IDisposable
{
    private const string Passcode = "test-passcode";
    private const string Case = "case-001";

    private readonly string _statePath = Path.Combine(Path.GetTempPath(), $"case-state-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        if (File.Exists(_statePath))
        {
            File.Delete(_statePath);
        }
    }

    // Fails AppendTrace on demand and forwards every other call to the real file-backed store.
    public class AppendFailingStore : DispatchProxy
    {
        public ICaseStateStore Inner { get; set; } = null!;

        public bool FailAppends { get; set; } = true;

        public string? AttemptedRunId { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(ICaseStateStore.AppendTrace))
            {
                AttemptedRunId = ((InvestigationTrace)args![1]!).RunId;
                if (FailAppends) throw new IOException("trace append failed");
            }

            try
            {
                return method!.Invoke(Inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    private WebApplicationFactory<Program> CreateFactory(ICaseStateStore? store = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Demo:Passcode"] = Passcode,
                    ["CaseState:Path"] = _statePath,
                }));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<AirlineDemo.Api.Foundry.IManagedProjectClient>(
                    new ManagedFoundryTestDoubles.RejectingProjectClient());
                services.AddSingleton(FakeApprovedManifest.Approved());
                if (store is not null) services.AddSingleton(store);
                // The test host runs as root on Linux, so the default parser cannot isolate its worker; point it at this test assembly.
                services.AddSingleton(new AirlineDemo.Api.Evidence.IsolatedPdfParserOptions
                {
                    WorkerFileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
                    WorkerArguments = new[] { typeof(AirlineDemo.Api.Evidence.IsolatedPdfParser).Assembly.Location, AirlineDemo.Api.Evidence.PdfWorker.PdfWorkerEntry.Switch },
                });
            });
        });

    private static byte[] ReadFixture(string name)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "Fixtures", "PdfCorpus")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return File.ReadAllBytes(Path.Combine(dir!, "Fixtures", "PdfCorpus", name));
    }

    private static async Task<(string Cookie, string Csrf)> SignInAsync(HttpClient client, string userId)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/sign-in", new { userId, passcode = Passcode });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (cookie, body.GetProperty("csrfToken").GetString()!);
    }

    private static async Task<HttpResponseMessage> PostPackageAsync(HttpClient client, (string Cookie, string Csrf) session, string fileName, byte[] bytes)
    {
        var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(part, "files", fileName);

        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/cases/{Case}/packages") { Content = form };
        request.Headers.Add("Cookie", session.Cookie);
        request.Headers.Add("X-CSRF-Token", session.Csrf);
        return await client.SendAsync(request);
    }

    private CaseScope ScopeFor(ICaseStateStore store) =>
        store.OwnerOf(Case) is { } owner ? store.AuthorizeCase(Case, owner) : store.CreateCase(Case, "presenter");

    [Fact]
    public async Task PackageWithoutAcceptedDocumentsDoesNotWriteTrace()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");

        // A PDF header with no body is not an accepted document.
        var notAPdf = new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D };
        using var response = await PostPackageAsync(client, presenter, "broken.pdf", notAPdf);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var package = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain("accepted", package.GetProperty("documents").EnumerateArray()
            .Select(d => d.GetProperty("status").GetString()));

        var packageId = package.GetProperty("packageId").GetString()!;
        var store = new CaseStateStore(_statePath);
        Assert.Null(store.FindTrace(ScopeFor(store), Case, packageId, "inv-" + packageId));
    }

    // AC: TRACE-PRODUCER-01
    [Fact]
    public async Task AcceptedEvidenceOpensHumanReview()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");

        using var response = await PostPackageAsync(client, presenter, "synthetic-evidence-a.pdf", ReadFixture("synthetic-evidence-a.pdf"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var packageId = (await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken)).GetProperty("packageId").GetString()!;

        var store = new CaseStateStore(_statePath);
        var state = store.Read(ScopeFor(store));
        Assert.Equal(["package-received"], state.JourneyEvents!.Select(item => item.EventType));
        Assert.Equal("intake", state.JourneyEvents![0].ActorRole);
        Assert.Equal(CapabilityLabels.RulesBased, state.JourneyEvents[0].CapabilityLabel);
        Assert.Equal("review-case-001", Assert.Single(state.WorkItems!).ItemId);
        Assert.Null(store.FindTrace(ScopeFor(store), Case, packageId, "inv-" + packageId));
    }

    // Package intake remains successful and idempotent without producing an investigation trace.
    [Fact]
    public async Task PackageIntakeDoesNotAppendInvestigationTrace()
    {
        var proxy = DispatchProxy.Create<ICaseStateStore, AppendFailingStore>();
        var failing = (AppendFailingStore)(object)proxy;
        failing.Inner = new CaseStateStore(_statePath);
        using var factory = CreateFactory(proxy);
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");
        var pdf = ReadFixture("synthetic-evidence-a.pdf");

        // The trace path is not part of package intake.
        using var first = await PostPackageAsync(client, presenter, "synthetic-evidence-a.pdf", pdf);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var packageId = (await first.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken)).GetProperty("packageId").GetString()!;
        Assert.Null(failing.AttemptedRunId);
        var store = new CaseStateStore(_statePath);

        // A repeated package returns the same receipt.
        using var retry = await PostPackageAsync(client, presenter, "synthetic-evidence-a.pdf", pdf);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(packageId, (await retry.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken)).GetProperty("packageId").GetString());
        Assert.Null(store.FindTrace(ScopeFor(store), Case, packageId, "inv-" + packageId));
    }

    // AC: TRACE-PRODUCER-07
    [Fact]
    public async Task NonOwnerSubmissionIsRefusedBeforeAnythingIsSaved()
    {
        // The seeded fixture has one presenter, so the case is owned by another user before the presenter submits.
        new CaseStateStore(_statePath).CreateCase(Case, "fin-1");
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");

        using var response = await PostPackageAsync(client, presenter, "valid-text.pdf", ReadFixture("valid-text.pdf"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        var basis = factory.Services.GetRequiredService<AirlineDemo.Api.Evidence.EvidenceBasisStore>();
        Assert.Empty(basis.History($"{Case}/valid-text.pdf"));
        var packageId = AirlineDemo.Api.Evidence.EvidenceEndpoints.PackageIdFor(Case,
            [new AirlineDemo.Api.Evidence.EvidenceDocument("valid-text.pdf", ReadFixture("valid-text.pdf"))]);
        var store = new CaseStateStore(_statePath);
        Assert.Null(store.FindTrace(ScopeFor(store), Case, packageId, "inv-" + packageId));
        Assert.Null(factory.Services.GetRequiredService<AirlineDemo.Api.Evidence.EvidencePackageStore>().Find(Case, packageId));
    }

    // AC: TRACE-PRODUCER-08
    [Fact]
    public async Task DuplicateAcceptedFilenamesArePinned()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");

        var form = new MultipartFormDataContent();
        var first = new ByteArrayContent(ReadFixture("synthetic-evidence-a.pdf"));
        first.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(first, "files", "same.pdf");
        var second = new ByteArrayContent(ReadFixture("synthetic-evidence-b.pdf"));
        second.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(second, "files", "same.pdf");
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/cases/{Case}/packages") { Content = form };
        request.Headers.Add("Cookie", presenter.Cookie);
        request.Headers.Add("X-CSRF-Token", presenter.Csrf);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var packageId = (await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken)).GetProperty("packageId").GetString()!;

        var basis = factory.Services.GetRequiredService<AirlineDemo.Api.Evidence.EvidenceBasisStore>();
        Assert.Equal(2, basis.History($"{Case}/same.pdf").Count);
        var store = new CaseStateStore(_statePath);
        Assert.Equal(["package-received"], store.Read(ScopeFor(store)).JourneyEvents!.Select(item => item.EventType));
        Assert.Null(store.FindTrace(ScopeFor(store), Case, packageId, "inv-" + packageId));
    }

    // Intake never creates an investigation trace.
    [Fact]
    public async Task PackageAcceptanceDoesNotCreateInvestigationTrace()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");

        // Rejected by the parser: no trace.
        using var rejected = await PostPackageAsync(client, presenter, "broken.pdf", new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D });
        Assert.Equal(HttpStatusCode.Created, rejected.StatusCode);
        var rejectedId = (await rejected.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken)).GetProperty("packageId").GetString()!;
        var store = new CaseStateStore(_statePath);
        Assert.Null(store.FindTrace(ScopeFor(store), Case, rejectedId, "inv-" + rejectedId));

        // Accepted intake pins the package and opens human review.
        using var accepted = await PostPackageAsync(client, presenter, "synthetic-evidence-a.pdf", ReadFixture("synthetic-evidence-a.pdf"));
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        var acceptedId = (await accepted.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken)).GetProperty("packageId").GetString()!;
        var started = new CaseStateStore(_statePath);
        Assert.Null(started.FindTrace(ScopeFor(started), Case, acceptedId, "inv-" + acceptedId));
        Assert.Equal(["package-received"], started.Read(ScopeFor(started)).JourneyEvents!.Select(item => item.EventType));
        Assert.Equal("review-case-001", Assert.Single(started.Read(ScopeFor(started)).WorkItems!).ItemId);
    }

    // AC: TRACE-PRODUCER-11
    [Fact]
    public void ResolvingManagedClientRequestsNoCredentialsOrNetwork()
    {
        // The fake transport counts every request that reaches the wire; resolving the client must send none.
        var credentialsCreated = 0;
        var requestsSent = 0;
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Demo:Passcode"] = Passcode,
                    ["CaseState:Path"] = _statePath,
                    ["ModelGateway:Endpoint"] = "https://gateway-demo.private.invalid/",
                }));
            // Counts every credential the host creates through its only production factory.
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(FakeApprovedManifest.Approved());
                services.AddSingleton<Func<Azure.Core.TokenCredential>>(_ => () =>
                {
                    Interlocked.Increment(ref credentialsCreated);
                    return new StaticTokenCredential(new Azure.Core.AccessToken("fake-token", DateTimeOffset.UtcNow.AddHours(1)));
                });
                services.AddSingleton<HttpMessageHandler>(new FakeOpenAiHandler(() => Interlocked.Increment(ref requestsSent)));
            });
        });

        var services = factory.Services;
        using var azureEvents = new AzureIdentityEventRecorder();
        var eventsBefore = azureEvents.Events.Count;

        Assert.NotNull(services.GetRequiredService<AirlineDemo.Api.Foundry.IManagedProjectClient>());
        Assert.Equal(0, Volatile.Read(ref credentialsCreated));
        Assert.Equal(0, Volatile.Read(ref requestsSent));
        Assert.Empty(azureEvents.Events.Skip(eventsBefore));
    }

    private sealed class FakeOpenAiHandler(Action onRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("{\"error\":{\"code\":\"fake\",\"message\":\"fake transport\"}}", Encoding.UTF8, "application/json"),
            });
        }
    }

    // Returns one fixed token, so credential creation can be counted without Azure.
    private sealed class StaticTokenCredential(Azure.Core.AccessToken token) : Azure.Core.TokenCredential
    {
        public override Azure.Core.AccessToken GetToken(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) => token;

        public override ValueTask<Azure.Core.AccessToken> GetTokenAsync(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(token);
    }

    // Records Azure.Identity diagnostics; a token request or credential use made while resolving the client shows up here.
    private sealed class AzureIdentityEventRecorder : EventListener
    {
        public ConcurrentQueue<string> Events { get; } = new();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Azure-Identity")
            {
                EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) =>
            Events.Enqueue(eventData.EventSource.Name + "/" + eventData.EventName);
    }

    private static readonly string[] DemoRecordFiles = ["engine-identity-record.pdf", "llp-status-sheet.pdf", "maintenance-log-extract.pdf"];

    // The demo records package the presenter sends from the intake step, served by the client from frontend/public.
    private static byte[] DemoRecord(string package, string file, [CallerFilePath] string testFile = "") =>
        File.ReadAllBytes(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "..", "frontend", "public", "demo-records", package, file)));

    private static async Task<HttpResponseMessage> PostDemoPackageAsync(HttpClient client, (string Cookie, string Csrf) session, string package)
    {
        var form = new MultipartFormDataContent();
        foreach (var file in DemoRecordFiles)
        {
            var part = new ByteArrayContent(DemoRecord(package, file));
            part.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(part, "files", file);
        }

        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/cases/{Case}/packages") { Content = form };
        request.Headers.Add("Cookie", session.Cookie);
        request.Headers.Add("X-CSRF-Token", session.Csrf);
        return await client.SendAsync(request);
    }

    // Every arrival PDF extracts to clearly labelled fictional evidence.
    [Theory]
    [InlineData("case-001", "engine-identity-record.pdf")]
    [InlineData("case-001", "llp-status-sheet.pdf")]
    [InlineData("case-001", "maintenance-log-extract.pdf")]
    [InlineData("case-002", "engine-identity-record.pdf")]
    [InlineData("case-002", "llp-status-sheet.pdf")]
    [InlineData("case-002", "maintenance-log-extract.pdf")]
    public void DemoRecordExtractsToFictionalContent(string package, string file)
    {
        var extracted = AirlineDemo.Api.Evidence.EvidenceIntake.ExtractText(DemoRecord(package, file));
        Assert.Equal(AirlineDemo.Api.Evidence.EvidenceProcessingState.Complete, extracted.State);
        Assert.Contains("ALTIVANE / SAMPLE", extracted.Text, StringComparison.Ordinal);
        Assert.Contains("Fictional sample document", extracted.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DemoPackagePinsEvidenceAndOpensTechnicalReview()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");

        using var response = await PostDemoPackageAsync(client, presenter, "case-001");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var packageId = (await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken)).GetProperty("packageId").GetString()!;
        var managedProject = Assert.IsType<ManagedFoundryTestDoubles.RejectingProjectClient>(
            factory.Services.GetRequiredService<AirlineDemo.Api.Foundry.IManagedProjectClient>());
        Assert.Empty(managedProject.ResponseWorkloads);
        Assert.Empty(managedProject.AgentTargets);

        var store = new CaseStateStore(_statePath);
        var state = store.Read(ScopeFor(store));
        Assert.Single(state.Basis);
        var events = state.JourneyEvents!;
        Assert.Equal(["package-received"], events.Select(e => e.EventType));
        Assert.Equal(["intake"], events.Select(e => e.ActorRole));
        Assert.Equal(["Rules-based"], events.Select(e => e.CapabilityLabel));
        Assert.Equal(DemoRecordFiles, events[0].Witnesses.Select(w => w.DocumentId).Order(StringComparer.Ordinal));
        var item = Assert.Single(state.WorkItems!);
        Assert.Equal(("review-case-001", "open", "technical-reviewer"), (item.ItemId, item.State, item.Owner));
        Assert.Null(store.FindTrace(ScopeFor(store), Case, packageId, "inv-" + packageId));

        // A repeated submission replays the receipt without adding another basis or work item.
        using var repeat = await PostDemoPackageAsync(client, presenter, "case-001");
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        var after = new CaseStateStore(_statePath);
        var replayed = after.Read(ScopeFor(after));
        Assert.Equal(state.Revision, replayed.Revision);
    }

    [Fact]
    public async Task ArbitraryDocumentIsPinnedAndOpensReview()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var presenter = await SignInAsync(client, "presenter");

        using var response = await PostPackageAsync(client, presenter, "valid-text.pdf", ReadFixture("valid-text.pdf"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var store = new CaseStateStore(_statePath);
        var state = store.Read(ScopeFor(store));
        Assert.Single(state.Basis);
        Assert.Equal(["package-received"], state.JourneyEvents!.Select(e => e.EventType));
        var packageId = (await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken)).GetProperty("packageId").GetString()!;
        Assert.Null(store.FindTrace(ScopeFor(store), Case, packageId, "inv-" + packageId));
        Assert.Single(state.WorkItems!);
    }

    [Fact]
    public void CitationToALaterPageIsSupportedNotDowngraded()
    {
        var extracted = AirlineDemo.Api.Evidence.EvidenceIntake.ExtractText(ReadFixture("two-pages.pdf"));
        var basis = new Dictionary<string, BasisDocument>
        {
            ["two.pdf"] = BasisDocument.Create("two.pdf",
                extracted.Text.Split(AirlineDemo.Api.Evidence.EvidenceIntake.PageSeparator)),
        };

        var onPageTwo = ClaimValidator.Validate(
            new InvestigationClaim("Beta only on page two.", [new DocumentWitness("two.pdf", 2, "Beta only on page two.")]), ClaimKind.Baseline, basis, "Beta");
        var onWrongPage = ClaimValidator.Validate(
            new InvestigationClaim("Beta only on page two.", [new DocumentWitness("two.pdf", 1, "Beta only on page two.")]), ClaimKind.Baseline, basis, "Beta");

        Assert.Equal(ClaimStatus.Supported, onPageTwo.Status);
        Assert.Equal(ClaimStatus.Downgraded, onWrongPage.Status);
    }
}
